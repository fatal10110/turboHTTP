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
using TurboHTTP.Tests.Transport;
using TurboHTTP.Tests.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1088: the WebSocket CONNECT tunnel shares the HTTP transport's CONNECT exchange. A Basic 407 the
    /// proxy will not follow with another CONNECT on the same connection (Connection: close, a chunked
    /// body) is answered with credentials on a new proxy connection, as HTTPS through
    /// <c>RawSocketTransport</c> is, instead of failing the connect.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketProxyAuthReconnectTests
    {
        private const string ExpectedBasic = "Basic dXNlcjpwYXNz";

        private const string BasicChallenge407Close =
            "HTTP/1.1 407 Proxy Authentication Required\r\n" +
            "Proxy-Authenticate: Basic realm=\"proxy\"\r\n" +
            "Connection: close\r\nContent-Length: 0\r\n\r\n";

        private const string Established = "HTTP/1.1 200 Connection Established\r\n\r\nTUN";

        [Test]
        public void ProxyAuth407WithConnectionClose_ReconnectsWithCredentials()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new LoopbackProxy(head => head.Contains("Proxy-Authorization:")
                    ? new Reply(Established, close: false)
                    : new Reply(BasicChallenge407Close, close: true));
                using var transport = new RawSocketWebSocketTransport();

                using var tunnel = await transport.ConnectAsync(Target, Options(proxy.Port, withCredentials: true), CancellationToken.None);

                Assert.AreEqual("TUN", await ReadExactlyAsync(tunnel, 3));
                var heads = proxy.Heads;
                Assert.AreEqual(2, heads.Count, "one CONNECT per proxy connection");
                StringAssert.StartsWith("CONNECT echo.example.com:80 HTTP/1.1\r\n", heads[0]);
                StringAssert.DoesNotContain("Proxy-Authorization", heads[0]);
                StringAssert.Contains("\r\nProxy-Authorization: " + ExpectedBasic + "\r\n", heads[1]);
                Assert.AreEqual(2, proxy.AcceptCount);
            });
        }

        [Test]
        public void ProxyAuth407WithChunkedBody_ReconnectsWithCredentials()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new LoopbackProxy(head => head.Contains("Proxy-Authorization:")
                    ? new Reply(Established, close: false)
                    : new Reply(
                        "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                        "Proxy-Authenticate: Basic realm=\"proxy\"\r\n" +
                        "Transfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n0\r\n\r\n",
                        close: false));
                using var transport = new RawSocketWebSocketTransport();

                using var tunnel = await transport.ConnectAsync(Target, Options(proxy.Port, withCredentials: true), CancellationToken.None);

                Assert.AreEqual("TUN", await ReadExactlyAsync(tunnel, 3));
                Assert.AreEqual(2, proxy.AcceptCount);
                StringAssert.Contains("\r\nProxy-Authorization: " + ExpectedBasic + "\r\n", proxy.Heads[1]);
            });
        }

        [Test]
        public void ProxyRejectsCredentialsAfterReconnect_FailsWithoutAThirdConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new LoopbackProxy(_ => new Reply(BasicChallenge407Close, close: true));
                using var transport = new RawSocketWebSocketTransport();

                var ex = await CaptureAsync(transport.ConnectAsync(Target, Options(proxy.Port, withCredentials: true), CancellationToken.None));

                Assert.IsInstanceOf<WebSocketException>(ex);
                Assert.AreEqual(WebSocketError.ProxyTunnelFailed, ((WebSocketException)ex).Error);
                Assert.AreEqual(2, proxy.AcceptCount);
                StringAssert.Contains("\r\nProxy-Authorization: " + ExpectedBasic + "\r\n", proxy.Heads[1]);
            });
        }

        [Test]
        public void ProxyAuth407WithoutCredentials_FailsWithoutReconnecting()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new LoopbackProxy(_ => new Reply(BasicChallenge407Close, close: true));
                using var transport = new RawSocketWebSocketTransport();

                var ex = await CaptureAsync(transport.ConnectAsync(Target, Options(proxy.Port, withCredentials: false), CancellationToken.None));

                Assert.IsInstanceOf<WebSocketException>(ex);
                Assert.AreEqual(WebSocketError.ProxyAuthenticationRequired, ((WebSocketException)ex).Error);
                Assert.AreEqual(1, proxy.AcceptCount);
            });
        }

        [Test]
        public void Wss_ProxyAuth407WithConnectionClose_ReconnectsWithCredentials()
        {
            AssertAsync.Run(async () =>
            {
                // The issue's wss:// case end to end: the reconnect happens before the TLS handshake,
                // which then runs inside the authenticated tunnel. BouncyCastle carries the committed
                // localhost test certificate, as in WebSocketBouncyCastleTlsTests.
                TestRequirements.RequireBouncyCastle();
                using var certificate = LocalTlsTestServer.TryCreateLocalhostCertificate();
                if (certificate == null)
                    TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");

                using var server = new WebSocketTestServer(new WebSocketTestServerOptions
                {
                    ServerCertificate = certificate
                });
                using var proxy = new WebSocketTestProxyServer(
                    username: "user",
                    password: "pass",
                    authChallengeConnectionClose: true);
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = new WebSocketConnectionOptions
                {
                    AllowCleartext = true,
                    TlsBackend = TlsBackend.BouncyCastle,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    PingInterval = TimeSpan.Zero,
                    ProxySettings = new WebSocketProxySettings(
                        new Uri("http://127.0.0.1:" + proxy.Port),
                        new ProxyCredentials("user", "pass"))
                };

                await client.ConnectAsync(server.CreateSecureUri("/wss-proxy-auth-close"), options, CancellationToken.None)
                    .ConfigureAwait(false);
                await client.SendAsync("wss-ok", CancellationToken.None).ConfigureAwait(false);
                using var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);

                Assert.AreEqual("wss-ok", message.Text);
                Assert.AreEqual(1, proxy.AuthenticatedConnectCount);
            });
        }

        private static readonly Uri Target = new Uri("ws://echo.example.com/socket");

        private static WebSocketConnectionOptions Options(int proxyPort, bool withCredentials)
        {
            var proxyUri = new Uri("http://127.0.0.1:" + proxyPort);
            return new WebSocketConnectionOptions
            {
                AllowCleartext = true,
                ProxySettings = withCredentials
                    ? new WebSocketProxySettings(proxyUri, new ProxyCredentials("user", "pass"))
                    : new WebSocketProxySettings(proxyUri)
            };
        }

        private static async Task<Exception> CaptureAsync(Task<Stream> connect)
        {
            try
            {
                var stream = await connect;
                stream.Dispose();
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail("ConnectAsync succeeded");
            return null;
        }

        private static async Task<string> ReadExactlyAsync(Stream stream, int count)
        {
            var buffer = new byte[count];
            var total = 0;
            while (total < count)
            {
                var read = await stream.ReadAsync(buffer, total, count - total);
                if (read <= 0)
                    break;
                total += read;
            }

            return Encoding.ASCII.GetString(buffer, 0, total);
        }

        private readonly struct Reply
        {
            public Reply(string text, bool close)
            {
                Text = text;
                Close = close;
            }

            public string Text { get; }

            public bool Close { get; }
        }

        /// <summary>
        /// Loopback http:// proxy: each connection reads one CONNECT head, records it and answers with
        /// the scripted reply; a reply with <c>close</c> closes that connection, any other stays open.
        /// </summary>
        private sealed class LoopbackProxy : IDisposable
        {
            private const int MaxConnections = 4;
            private readonly TcpListener _listener;
            private readonly Func<string, Reply> _script;
            private readonly object _gate = new object();
            private readonly List<string> _heads = new List<string>();
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private int _acceptCount;

            public LoopbackProxy(Func<string, Reply> script)
            {
                _script = script;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = Task.Run(AcceptLoopAsync);
            }

            public int Port { get; }

            public int AcceptCount => Volatile.Read(ref _acceptCount);

            public IReadOnlyList<string> Heads
            {
                get
                {
                    lock (_gate)
                        return _heads.ToArray();
                }
            }

            public void Dispose()
            {
                try { _listener.Stop(); } catch { }
                lock (_gate)
                {
                    foreach (var client in _clients)
                    {
                        try { client.Close(); } catch { }
                    }
                }
            }

            private async Task AcceptLoopAsync()
            {
                for (var i = 0; i < MaxConnections; i++)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    lock (_gate)
                        _clients.Add(client);
                    Interlocked.Increment(ref _acceptCount);

                    // Each connection gets its reply before the next one is accepted.
                    await ServeAsync(client);
                }
            }

            private async Task ServeAsync(TcpClient client)
            {
                try
                {
                    var stream = client.GetStream();
                    var head = await ReadHeadAsync(stream);
                    if (head == null)
                        return;

                    lock (_gate)
                        _heads.Add(head);

                    var reply = _script(head);
                    var bytes = Encoding.ASCII.GetBytes(reply.Text);
                    await stream.WriteAsync(bytes, 0, bytes.Length);
                    await stream.FlushAsync();
                    if (reply.Close)
                        client.Close();
                }
                catch (Exception)
                {
                    // The client went away; the test asserts what it saw.
                }
            }

            private static async Task<string> ReadHeadAsync(Stream stream)
            {
                var sb = new StringBuilder();
                var one = new byte[1];
                while (sb.Length < 16 * 1024)
                {
                    var read = await stream.ReadAsync(one, 0, 1);
                    if (read <= 0)
                        return null;
                    sb.Append((char)one[0]);
                    if (sb.Length >= 4 &&
                        sb[sb.Length - 4] == '\r' && sb[sb.Length - 3] == '\n' &&
                        sb[sb.Length - 2] == '\r' && sb[sb.Length - 1] == '\n')
                    {
                        return sb.ToString();
                    }
                }

                return null;
            }
        }
    }
}
