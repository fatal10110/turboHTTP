// #1914: what `serve` logs for each connection, so a handshake that timed out in a player shows whether its
// ClientHello arrived: no "accepted" line (the connection never got here: a port forwarder took it), "closed before a
// ClientHello arrived", or "ClientHello received" without "TLS handshake completed".
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace TurboHTTP.Tools.H2Interop
{
    internal static class ConnectionLog
    {
        private const string NumberKey = "h2-interop.connection";
        private const string HandshakeKey = "h2-interop.handshake";

        /// <summary><see cref="ListenOptionsHttpsExtensions.UseHttps(ListenOptions, X509Certificate2)"/>, logging each connection.</summary>
        public static void UseLoggedHttps(ListenOptions listen, X509Certificate2 certificate, Action<string> log)
        {
            int connections = 0;
            listen.Use(next => async connection =>
            {
                var name = "connection " + Interlocked.Increment(ref connections);
                connection.Items[NumberKey] = name;
                log(name + " accepted from " + connection.RemoteEndPoint);

                // Read before the HTTPS middleware, whose handshake timeout therefore starts only at the ClientHello.
                var closing = connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.ConnectionClosedRequested
                    ?? CancellationToken.None;
                var (hello, bytes) = await WaitForClientHelloAsync(connection.Transport.Input, closing).ConfigureAwait(false);
                if (!hello)
                {
                    log(name + " closed before a ClientHello arrived (" + bytes + " bytes received)");
                    return;
                }

                log(name + " ClientHello received");
                await next(connection).ConfigureAwait(false);
                log(name + (connection.Items.ContainsKey(HandshakeKey) ? " closed" : " closed before the TLS handshake completed"));
            });
            listen.UseHttps(certificate);
            listen.Use(next => connection =>
            {
                connection.Items[HandshakeKey] = true;
                log(connection.Items[NumberKey] + " TLS handshake completed");
                return next(connection);
            });
        }

        // True once the first TLS record is complete and holds a ClientHello; false when the connection ends first or
        // its first bytes are no ClientHello. Nothing is consumed: the HTTPS middleware reads the same bytes.
        private static async Task<(bool Hello, long Bytes)> WaitForClientHelloAsync(PipeReader input, CancellationToken ct)
        {
            long bytes = 0;
            try
            {
                while (true)
                {
                    var result = await input.ReadAsync(ct).ConfigureAwait(false);
                    var buffer = result.Buffer;
                    bytes = buffer.Length;
                    bool? hello = IsClientHello(buffer);
                    // Examined to the end waits for more; examined nothing leaves them for the next reader.
                    input.AdvanceTo(buffer.Start, hello == true ? buffer.Start : buffer.End);
                    if (hello.HasValue)
                        return (hello.Value, bytes);
                    if (result.IsCompleted)
                        return (false, bytes);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is OperationCanceledException)
            {
                return (false, bytes);
            }
        }

        // RFC 8446 section 5.1 record header (type 22 handshake, 2-byte version, 2-byte length), then handshake type 1
        // (section 4). Null while more bytes are needed.
        private static bool? IsClientHello(in ReadOnlySequence<byte> buffer)
        {
            if (buffer.Length < 6)
                return null;
            Span<byte> header = stackalloc byte[6];
            buffer.Slice(0, 6).CopyTo(header);
            if (header[0] != 22 || header[5] != 1)
                return false;
            return buffer.Length >= 5 + ((header[3] << 8) | header[4]) ? true : (bool?)null;
        }

        /// <summary>
        /// Interop row for <c>serve</c>'s log: a connection that sends nothing, one that sends half a ClientHello, one
        /// that sends a whole ClientHello and goes, and one that completes the handshake each log their own lines.
        /// Needs the per-run root trusted by SslStream (run.sh sets SSL_CERT_FILE).
        /// </summary>
        public static async Task RowAsync(string dir, CancellationToken ct)
        {
            var lines = new ConcurrentQueue<string>();
            using var logged = new SemaphoreSlim(0);
            void Log(string line)
            {
                lines.Enqueue(line);
                logged.Release();
            }

            async Task Expect(string part)
            {
                while (true)
                {
                    foreach (var line in lines)
                    {
                        if (line.Contains(part, StringComparison.Ordinal))
                            return;
                    }

                    await logged.WaitAsync(ct).ConfigureAwait(false);
                }
            }

            await using var host = await KestrelHost.StartAsync(dir, allowHttp1: true, connectionLog: Log).ConfigureAwait(false);
            var hello = await CaptureClientHelloAsync(ct).ConfigureAwait(false);

            async Task SendAndClose(int length, string expected)
            {
                using (var tcp = new TcpClient())
                {
                    await tcp.ConnectAsync(IPAddress.Loopback, host.Port, ct).ConfigureAwait(false);
                    await tcp.GetStream().WriteAsync(hello, 0, length, ct).ConfigureAwait(false);
                    tcp.Client.Shutdown(SocketShutdown.Send);
                    await Expect(expected).ConfigureAwait(false);
                }
            }

            await SendAndClose(0, "connection 1 closed before a ClientHello arrived (0 bytes received)").ConfigureAwait(false);
            await SendAndClose(hello.Length / 2, "connection 2 closed before a ClientHello arrived (" + hello.Length / 2 + " bytes")
                .ConfigureAwait(false);
            await SendAndClose(hello.Length, "connection 3 closed before the TLS handshake completed").ConfigureAwait(false);
            await Expect("connection 3 ClientHello received").ConfigureAwait(false);

            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, host.Port, ct).ConfigureAwait(false);
                using var tls = new SslStream(tcp.GetStream());
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "127.0.0.1" }, ct)
                    .ConfigureAwait(false);
                await Expect("connection 4 TLS handshake completed").ConfigureAwait(false);
            }

            await Expect("connection 4 closed").ConfigureAwait(false);
            foreach (var line in lines)
            {
                bool wrong = line.StartsWith("connection 1 ClientHello", StringComparison.Ordinal) ||
                    line.StartsWith("connection 2 ClientHello", StringComparison.Ordinal) ||
                    line.StartsWith("connection 3 TLS handshake completed", StringComparison.Ordinal);
                if (wrong)
                    throw new InvalidOperationException("unexpected log line: " + line);
            }
        }

        // The bytes SslStream sends first: the stream it writes to has nothing to read, so the handshake stops there.
        private static async Task<byte[]> CaptureClientHelloAsync(CancellationToken ct)
        {
            var sent = new MemoryStream();
            using var tls = new SslStream(new SendOnlyStream(sent));
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, ct)
                    .ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Expected: the "server" closed without answering.
            }

            return sent.Length > 0 ? sent.ToArray() : throw new InvalidOperationException("SslStream sent no ClientHello");
        }

        private sealed class SendOnlyStream : Stream
        {
            private readonly Stream _sent;

            public SendOnlyStream(Stream sent) => _sent = sent;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override void Write(byte[] buffer, int offset, int count) => _sent.Write(buffer, offset, count);
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
