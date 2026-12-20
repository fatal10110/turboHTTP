using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    [TestFixture]
    public sealed class WebSocketProxyTests
    {
        [Test]
        public void ConnectThroughHttpProxy_Succeeds()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer();
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + proxy.Port));

                await client.ConnectAsync(
                    server.CreateUri("/proxy-connect"),
                    options,
                    CancellationToken.None).ConfigureAwait(false);

                await client.SendAsync("via-proxy", CancellationToken.None).ConfigureAwait(false);
                using var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual("via-proxy", message.Text);
                Assert.AreEqual("127.0.0.1:" + server.Port, proxy.LastAuthority);
            });
        }

        [Test]
        public void ProxyAuthentication_407_RetriesWithBasicCredentials()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer("user", "pass");
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + proxy.Port),
                    new ProxyCredentials("user", "pass"));

                await client.ConnectAsync(
                    server.CreateUri("/proxy-auth"),
                    options,
                    CancellationToken.None).ConfigureAwait(false);

                await client.SendAsync("auth-ok", CancellationToken.None).ConfigureAwait(false);
                using var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual("auth-ok", message.Text);
                Assert.GreaterOrEqual(proxy.AuthenticatedConnectCount, 1);
            });
        }

        [Test]
        public void ProxyAuthenticationRequired_WithoutCredentials_ThrowsSpecificError()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer("user", "pass");
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + proxy.Port));

                var ex = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.ConnectAsync(
                        server.CreateUri("/proxy-auth-required"),
                        options,
                        CancellationToken.None).ConfigureAwait(false));

                Assert.AreEqual(WebSocketError.ProxyAuthenticationRequired, ex.Error);
            });
        }

        [Test]
        public void ProxyAuthentication_407ConnectionClose_ReconnectsWithCredentials()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer(
                    username: "user",
                    password: "pass",
                    authChallengeConnectionClose: true);
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + proxy.Port),
                    new ProxyCredentials("user", "pass"));

                // #1088: the 407 cannot be followed by another CONNECT on its connection, so the
                // credentials go on a new one, as HTTPS through RawSocketTransport does.
                await client.ConnectAsync(
                    server.CreateUri("/proxy-auth-close"),
                    options,
                    CancellationToken.None).ConfigureAwait(false);

                await client.SendAsync("close-ok", CancellationToken.None).ConfigureAwait(false);
                using var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual("close-ok", message.Text);
                Assert.AreEqual(1, proxy.AuthenticatedConnectCount);
            });
        }

        [Test]
        public void ProxyAuthentication_407ChunkedBody_ReconnectsWithCredentials()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer(
                    username: "user",
                    password: "pass",
                    authChallengeChunkedBody: true);
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + proxy.Port),
                    new ProxyCredentials("user", "pass"));

                // #1088: the 407 cannot be followed by another CONNECT on its connection, so the
                // credentials go on a new one, as HTTPS through RawSocketTransport does.
                await client.ConnectAsync(
                    server.CreateUri("/proxy-auth-chunked"),
                    options,
                    CancellationToken.None).ConfigureAwait(false);

                await client.SendAsync("chunked-ok", CancellationToken.None).ConfigureAwait(false);
                using var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual("chunked-ok", message.Text);
                Assert.AreEqual(1, proxy.AuthenticatedConnectCount);
            });
        }

        [Test]
        public void ProxySettings_BypassList_MatchesExactAndWildcard()
        {
            var settings = new WebSocketProxySettings(
                new Uri("http://proxy.local:8080"),
                bypassList: new[] { "example.com", "*.internal.local" });

            Assert.IsTrue(settings.ShouldBypass("example.com"));
            Assert.IsTrue(settings.ShouldBypass("api.internal.local"));
            Assert.IsTrue(settings.ShouldBypass("a.b.internal.local"));
            Assert.IsFalse(settings.ShouldBypass("internal.local"));
            Assert.IsFalse(settings.ShouldBypass("example.net"));
        }

        [Test]
        public void ProxyConnectionFailure_ThrowsProxyConnectionFailed()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                // Held for the whole test: a released ephemeral port can be taken by another test's
                // listener, which accepts the connect and leaves the handshake to time out (#1259).
                using var closedPort = new RefusingLoopbackPort();

                var options = CreateOptions();
                // A refused loopback connect takes about 2 s on Windows (SYN retries); the handshake
                // timeout must not cut it, since a timeout is reported as a timeout, not as a proxy
                // connection failure (#226).
                options.HandshakeTimeout = TimeSpan.FromSeconds(15);
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + closedPort.Port));

                var ex = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.ConnectAsync(
                        server.CreateUri("/proxy-connect-failed"),
                        options,
                        CancellationToken.None).ConfigureAwait(false));

                Assert.AreEqual(WebSocketError.ProxyConnectionFailed, ex.Error);
            });
        }

        [Test]
        public void ProxyTunnelRejected_ThrowsProxyTunnelFailed()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer(
                    forcedConnectStatusCode: 502,
                    forcedConnectReason: "Bad Gateway");
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + proxy.Port));

                var ex = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.ConnectAsync(
                        server.CreateUri("/proxy-connect-rejected"),
                        options,
                        CancellationToken.None).ConfigureAwait(false));

                Assert.AreEqual(WebSocketError.ProxyTunnelFailed, ex.Error);
            });
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return new WebSocketConnectionOptions
            {
                AllowCleartext = true,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
                CloseHandshakeTimeout = TimeSpan.FromMilliseconds(500),
                PingInterval = TimeSpan.Zero,
                PongTimeout = TimeSpan.FromMilliseconds(200),
                ReceiveQueueCapacity = 32
            };
        }

    }
}
