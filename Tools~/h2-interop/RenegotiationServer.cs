using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Tests.Integration;
using TurboHTTP.Tools.TlsInterop;

namespace TurboHTTP.Tools.H2Interop
{
    /// <summary>
    /// The server of the renegotiation row (#1474): TLS 1.2 only, ALPN h2 only. It answers the first request of a
    /// connection with 200 and asks for a TLS renegotiation on the second, which an HTTP/2 client must treat as a
    /// connection error (RFC 9113 section 9.2.1). A client that renegotiates gets a 200 on the second request too. Kestrel
    /// cannot do this (it refuses to renegotiate under HTTP/2), so this speaks the few frames the client sends itself.
    /// </summary>
    internal sealed class RenegotiationServer : IAsyncDisposable
    {
        private const int PrefaceBytes = 24;
        private const int FrameHeaderBytes = 9;
        private const int MaxFrameBytes = 16 * 1024;
        private const byte DataFrame = 0, HeadersFrame = 1, SettingsFrame = 4, PingFrame = 6;
        private const byte AckFlag = 1, EndStreamFlag = 1, EndHeadersFlag = 4;

        // HPACK static table index 8, ":status: 200" (RFC 7541 appendix A).
        private static readonly byte[] Status200 = { 0x88 };

        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Task _accepting;

        private RenegotiationServer(TcpListener listener, X509Certificate2 certificate, Action<string> log)
        {
            _listener = listener;
            _certificate = certificate;
            _log = log;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _accepting = AcceptAsync();
        }

        public int Port { get; }

        /// <summary>Serves with the per-run leaf certificate of <paramref name="dir"/> (<see cref="TestPki"/>).</summary>
        /// <param name="dir">The directory <c>generate</c> wrote.</param>
        /// <param name="address">Address to listen on.</param>
        /// <param name="port">Port, 0 for a free one.</param>
        /// <param name="log">Gets one line per step of each connection, possibly from several threads.</param>
        /// <exception cref="PlatformNotSupportedException">macOS, where .NET's SslStream cannot ask for a renegotiation.</exception>
        public static RenegotiationServer Start(string dir, IPAddress address, int port, Action<string> log)
        {
            if (OperatingSystem.IsMacOS())
                throw new PlatformNotSupportedException("SslStream cannot ask for a TLS renegotiation on macOS; run this server on Linux or Windows.");

            using var pem = X509Certificate2.CreateFromPemFile(TestPki.Leaf(dir, "valid"), Path.Combine(dir, TestPki.KeyFile));
            var certificate = new X509Certificate2(pem.Export(X509ContentType.Pkcs12));
            var listener = new TcpListener(address, port);
            listener.Start();
            return new RenegotiationServer(listener, certificate, log);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _accepting.ConfigureAwait(false);
            _certificate.Dispose();
            _stop.Dispose();
        }

        /// <summary>
        /// The interop row: the provider's options refuse the renegotiation, and the same options with
        /// <c>AllowRenegotiation</c> on (the runtime default) complete it, so the refusal comes from the option.
        /// </summary>
        public static async Task RowAsync(string dir, CancellationToken ct)
        {
            await using var server = Start(dir, IPAddress.Loopback, 0, line => Console.WriteLine("  renegotiation-server: " + line));
            await ExpectAsync(server.Port, null, RenegotiationOutcome.Refused, ct).ConfigureAwait(false);
            await ExpectAsync(server.Port, true, RenegotiationOutcome.Renegotiated, ct).ConfigureAwait(false);
        }

        private static async Task ExpectAsync(int port, bool? allow, RenegotiationOutcome expected, CancellationToken ct)
        {
            var result = await RenegotiationScenario.RunAsync("127.0.0.1", port, allow, ct).ConfigureAwait(false);
            Console.WriteLine("  " + (allow == true ? "control " : "") + result);
            if (result.Outcome != expected)
                throw new InvalidOperationException("expected " + expected + ", got " + result);
        }

        private async Task AcceptAsync()
        {
            var connections = new List<Task>();
            try
            {
                for (int id = 1; ; id++)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                    connections.RemoveAll(connection => connection.IsCompleted);
                    connections.Add(ServeAsync(tcp, "connection " + id + " "));
                }
            }
            catch (Exception ex) when (_stop.IsCancellationRequested && (ex is OperationCanceledException || ex is SocketException))
            {
                // Disposed.
            }

            await Task.WhenAll(connections).ConfigureAwait(false);
        }

        private async Task ServeAsync(TcpClient tcp, string name)
        {
            using (tcp)
            {
                try
                {
                    tcp.NoDelay = true;
                    using var tls = new SslStream(tcp.GetStream(), false, (sender, certificate, chain, errors) => true);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        EnabledSslProtocols = SslProtocols.Tls12,
                        ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http2 }
                    }, _stop.Token).ConfigureAwait(false);

                    bool h2 = tls.NegotiatedApplicationProtocol == SslApplicationProtocol.Http2;
                    _log(name + "handshake completed: " + tls.SslProtocol + ", ALPN " + (h2 ? "h2" : "none (the client offered no ALPN)"));
                    if (h2)
                        await ServeHttp2Async(tls, name).ConfigureAwait(false);
                    _log(name + "closed");
                }
                catch (Exception ex)
                {
                    if (!_stop.IsCancellationRequested)
                        _log(name + "ended: " + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        private async Task ServeHttp2Async(SslStream tls, string name)
        {
            var ct = _stop.Token;
            var buffer = new byte[MaxFrameBytes];
            await tls.ReadExactlyAsync(buffer.AsMemory(0, PrefaceBytes), ct).ConfigureAwait(false);
            await WriteFrameAsync(tls, SettingsFrame, 0, 0, Array.Empty<byte>()).ConfigureAwait(false);

            int requests = 0, renegotiateOn = 0;
            bool settingsAcknowledged = false;
            while (true)
            {
                if (await tls.ReadAtLeastAsync(buffer.AsMemory(0, FrameHeaderBytes), FrameHeaderBytes, false, ct)
                    .ConfigureAwait(false) < FrameHeaderBytes)
                    return;
                int length = buffer[0] << 16 | buffer[1] << 8 | buffer[2];
                byte type = buffer[3], flags = buffer[4];
                int streamId = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(5)) & int.MaxValue;
                if (length > MaxFrameBytes)
                    throw new InvalidDataException("frame of " + length + " bytes");
                await tls.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);

                bool ack = (flags & AckFlag) != 0;
                if (type == SettingsFrame && ack)
                    settingsAcknowledged = true;
                else if (type == SettingsFrame)
                    await WriteFrameAsync(tls, SettingsFrame, AckFlag, 0, Array.Empty<byte>()).ConfigureAwait(false);
                else if (type == PingFrame && !ack)
                    await WriteFrameAsync(tls, PingFrame, AckFlag, 0, buffer.AsMemory(0, length)).ConfigureAwait(false);
                else if (type == HeadersFrame && ++requests == 2)
                    renegotiateOn = streamId;
                else if (type == HeadersFrame)
                    await RespondAsync(tls, streamId, "first\n").ConfigureAwait(false);

                // SslStream refuses to renegotiate with application data unread or arriving, so wait for the last
                // frame the client owes: after the second request and its SETTINGS ACK it has nothing to send.
                if (renegotiateOn == 0 || !settingsAcknowledged)
                    continue;
                _log(name + "asks for a renegotiation (HelloRequest)");
                try
                {
#pragma warning disable CA1416 // Start refuses macOS.
                    await tls.NegotiateClientCertificateAsync(ct).ConfigureAwait(false);
#pragma warning restore CA1416
                }
                catch (Exception ex) when (ex is IOException || ex is AuthenticationException)
                {
                    _log(name + "the client did NOT renegotiate: " + ex.GetType().Name + ": " + ex.Message);
                    return;
                }

                _log(name + "the client RENEGOTIATED");
                await RespondAsync(tls, renegotiateOn, "renegotiated\n").ConfigureAwait(false);
                renegotiateOn = 0;
            }
        }

        private async Task RespondAsync(SslStream tls, int streamId, string body)
        {
            await WriteFrameAsync(tls, HeadersFrame, EndHeadersFlag, streamId, Status200).ConfigureAwait(false);
            await WriteFrameAsync(tls, DataFrame, EndStreamFlag, streamId, Encoding.ASCII.GetBytes(body)).ConfigureAwait(false);
        }

        private async Task WriteFrameAsync(SslStream tls, byte type, byte flags, int streamId, ReadOnlyMemory<byte> payload)
        {
            var frame = new byte[FrameHeaderBytes + payload.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length << 8 | type);
            frame[4] = flags;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), streamId);
            payload.CopyTo(frame.AsMemory(FrameHeaderBytes));
            await tls.WriteAsync(frame, _stop.Token).ConfigureAwait(false);
        }
    }
}
