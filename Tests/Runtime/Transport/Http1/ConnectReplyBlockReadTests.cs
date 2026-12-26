using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #625: the CONNECT reply is read in blocks, and the bytes that arrive behind it (RFC 9110 section
    /// 9.3.6: tunnel data) reach the TLS handshake or the raw tunnel first, complete and in order, on the
    /// HTTP and the WebSocket stack.
    /// </summary>
    [TestFixture]
    public sealed class ConnectReplyBlockReadTests : PoolLeakCheckedFixture
    {
        private const string Ok = "HTTP/1.1 200 Connection Established\r\nVia: 1.1 proxy\r\n\r\n";
        private const string Challenge =
            "HTTP/1.1 407 Proxy Authentication Required\r\n" +
            "Proxy-Authenticate: Basic realm=\"proxy\"\r\n" +
            "Content-Length: 7\r\n\r\ndenied\n";
        private const string TunnelBytes = "\x16\x03\x03TUNNEL";

        public enum Stack
        {
            Http,
            WebSocket
        }

        [Test]
        public void ReplyOf300BytesAndTunnelBytesInOneSegment_TakesAtMostTwoStreamReadsAndLosesNoByte(
            [Values] Stack stack)
        {
            const string start = "HTTP/1.1 200 Connection Established\r\nX-Fill: ";
            var reply = start + new string('f', 300 - start.Length - 4) + "\r\n\r\n";
            Assert.AreEqual(300, reply.Length);
            using var proxy = new SegmentedStream(reply + TunnelBytes);
            var readsAtHandOff = 0;
            string tunnel = null;

            AssertAsync.Run(async () =>
            {
                tunnel = await ReadTunnelAsync(stack, proxy, null, () => readsAtHandOff = proxy.Reads);
            });

            TestContext.WriteLine(stack + ": stream reads for a 300-byte CONNECT reply: " + readsAtHandOff);
            Assert.LessOrEqual(readsAtHandOff, 2);
            Assert.AreEqual(TunnelBytes, tunnel);
        }

        [Test]
        public void ReplyAndTunnelBytesInOneSegment_TunnelGetsEveryByteInOrder([Values] Stack stack)
        {
            using var proxy = new SegmentedStream(Ok + TunnelBytes, "-second-segment");

            Assert.AreEqual(TunnelBytes + "-second-segment", ReadTunnel(stack, proxy, null));
        }

        [Test]
        public void ReplySplitAtEveryByte_TunnelGetsEveryByteInOrder([Values] Stack stack)
        {
            const string script = Ok + TunnelBytes;
            for (var i = 1; i < script.Length; i++)
            {
                using var proxy = new SegmentedStream(script.Substring(0, i), script.Substring(i));
                Assert.AreEqual(TunnelBytes, ReadTunnel(stack, proxy, null), "split at " + i);
            }
        }

        [Test]
        public void ChallengeThenReplySplitAtEveryByte_RetriesOnceAndKeepsTheTunnelBytes([Values] Stack stack)
        {
            // The 407, its body, the second reply and tunnel bytes: whatever a block read takes of the
            // later parts is still there for the drain, the second CONNECT's reply and the tunnel.
            const string script = Challenge + Ok + TunnelBytes;
            for (var i = 0; i < script.Length; i++)
            {
                using var proxy = i == 0
                    ? new SegmentedStream(script)
                    : new SegmentedStream(script.Substring(0, i), script.Substring(i));
                Assert.AreEqual(TunnelBytes, ReadTunnel(stack, proxy, "user"), "split at " + i);

                var requests = proxy.Written.Split(new[] { "CONNECT " }, StringSplitOptions.RemoveEmptyEntries);
                Assert.AreEqual(2, requests.Length, "split at " + i);
                StringAssert.DoesNotContain("Proxy-Authorization", requests[0]);
                StringAssert.Contains("Proxy-Authorization: Basic ", requests[1]);
            }
        }

        [Test]
        public void ReplyByteByByte_TunnelGetsEveryByteInOrder([Values] Stack stack)
        {
            const string script = Challenge + Ok + TunnelBytes;
            var segments = new string[script.Length];
            for (var i = 0; i < segments.Length; i++)
                segments[i] = script.Substring(i, 1);
            using var proxy = new SegmentedStream(segments);

            Assert.AreEqual(TunnelBytes, ReadTunnel(stack, proxy, "user"));
        }

        [Test]
        public void TunnelBytesLargerThanABlock_AreNotLost([Values] Stack stack)
        {
            var tunnel = new StringBuilder();
            for (var i = 0; tunnel.Length < 20000; i++)
                tunnel.Append(i).Append(';');
            using var proxy = new SegmentedStream(Ok + tunnel);

            Assert.AreEqual(tunnel.ToString(), ReadTunnel(stack, proxy, null));
        }

        [Test]
        public void WebSocketTransport_ReplyAndTunnelBytesInOneWrite_ReachTheTunnelOrItsTlsHandshake(
            [Values("ws", "wss")] string scheme)
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var serve = ServeOnceAsync(listener, Ok + TunnelBytes);
                    var provider = new PassThroughTlsProvider();
                    var options = new WebSocketConnectionOptions
                    {
                        AllowCleartext = true,
                        TlsProvider = provider,
                        ProxySettings = new WebSocketProxySettings(new Uri("http://127.0.0.1:" + port))
                    };
                    using var transport = new RawSocketWebSocketTransport();

                    using var tunnel = await transport.ConnectAsync(
                        new Uri(scheme + "://echo.example.com/"), options, CancellationToken.None);

                    Assert.AreEqual(TunnelBytes, await ReadToEndAsync(tunnel));
                    Assert.AreEqual(scheme == "wss" ? 1 : 0, provider.Handshakes);
                    await serve;
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        // ---- helpers ----

        private static string ReadTunnel(Stack stack, Stream proxy, string user)
        {
            string tunnel = null;
            AssertAsync.Run(async () => { tunnel = await ReadTunnelAsync(stack, proxy, user, null); });
            return tunnel;
        }

        /// <summary>
        /// Opens the tunnel over <paramref name="proxy"/> as the stack does and reads it to its end: on the
        /// HTTP stack from the stream the TLS provider is given, on the WebSocket stack from the raw tunnel.
        /// </summary>
        private static async Task<string> ReadTunnelAsync(Stack stack, Stream proxy, string user, Action onHandOff)
        {
            Stream tunnel;
            if (stack == Stack.Http)
            {
                using var transport = new RawSocketTransport(
                    new TcpConnectionPool(
                        new TcpConnectionPoolSeams(tlsProviderResolver: _ => new PassThroughTlsProvider()),
                        tlsBackend: TlsBackend.SslStream),
                    TlsBackend.SslStream);
                var settings = user == null
                    ? null
                    : new ProxySettings
                    {
                        Address = new Uri("http://127.0.0.1:3128"),
                        Credentials = new NetworkCredential(user, "pass"),
                        AllowPlaintextProxyAuth = true
                    };
                var result = await transport.EstablishConnectTunnelAsync(
                    proxy, "origin.example", 443, settings, includeAuth: false, CancellationToken.None);
                tunnel = result.SecureStream;
            }
            else
            {
                var address = new Uri("http://127.0.0.1:3128");
                var settings = user == null
                    ? new WebSocketProxySettings(address)
                    : new WebSocketProxySettings(address, new ProxyCredentials(user, "pass"));
                tunnel = await ProxyTunnelConnector.EstablishAsync(
                    proxy, new Uri("ws://origin.example/"), settings, true, false, CancellationToken.None);
            }

            onHandOff?.Invoke();
            return await ReadToEndAsync(tunnel);
        }

        private static async Task<string> ReadToEndAsync(Stream stream)
        {
            var text = new StringBuilder();
            var buffer = new byte[1000];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            return text.ToString();
        }

        private static async Task ServeOnceAsync(TcpListener listener, string reply)
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var request = new StringBuilder();
            var buffer = new byte[1024];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                if (read == 0)
                    return;
                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            var bytes = Encoding.ASCII.GetBytes(reply);
            await stream.WriteAsync(bytes, 0, bytes.Length);
        }

        /// <summary>Returns the stream it is given as the "secure" one, so a test reads what a handshake would.</summary>
        private sealed class PassThroughTlsProvider : ITlsProvider
        {
            private int _handshakes;

            public int Handshakes => Volatile.Read(ref _handshakes);

            public string ProviderName => "PassThrough";

            public bool IsAlpnSupported() => true;

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct)
            {
                Interlocked.Increment(ref _handshakes);
                return Task.FromResult(new TlsResult(innerStream, null, "1.3", providerName: ProviderName));
            }
        }

        /// <summary>
        /// Serves the script like a socket: one read never returns bytes of two segments. Counts the reads
        /// and records what was written; reads end the stream after the last segment.
        /// </summary>
        private sealed class SegmentedStream : Stream
        {
            private readonly Queue<byte[]> _segments = new Queue<byte[]>();
            private readonly MemoryStream _written = new MemoryStream();
            private int _offset;

            public SegmentedStream(params string[] segments)
            {
                foreach (var segment in segments)
                    _segments.Enqueue(Encoding.ASCII.GetBytes(segment));
            }

            public int Reads { get; private set; }

            public string Written => Encoding.ASCII.GetString(_written.ToArray());

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                Reads++;
                if (_segments.Count == 0)
                    return 0;

                var segment = _segments.Peek();
                var served = Math.Min(count, segment.Length - _offset);
                Buffer.BlockCopy(segment, _offset, buffer, offset, served);
                _offset += served;
                if (_offset == segment.Length)
                {
                    _segments.Dequeue();
                    _offset = 0;
                }

                return served;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(Read(buffer, offset, count));

            public override void Write(byte[] buffer, int offset, int count) => _written.Write(buffer, offset, count);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Write(buffer, offset, count);
                return Task.CompletedTask;
            }

            public override void Flush()
            {
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
