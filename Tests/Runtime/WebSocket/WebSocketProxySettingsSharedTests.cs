using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// <see cref="WebSocketProxySettings"/> shares Core's proxy rules (#1157): the bypass grammar of
    /// <see cref="ProxyBypassMatcher"/>, the <see cref="ProxySettings"/> adapter and the
    /// <see cref="ProxySettings.AllowPlaintextProxyAuth"/> consent.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketProxySettingsSharedTests
    {
        private static readonly Uri ProxyUri = new Uri("http://proxy.example:3128");
        private static readonly string[] CorpRules = { ".corp.example", "10.0.0.0/8", "[::1]" };

        [Test]
        public void ShouldBypass_CoreRuleGrammar_MatchesDomainCidrAndBracketedIPv6()
        {
            var settings = new WebSocketProxySettings(ProxyUri, null, CorpRules);

            Assert.IsTrue(settings.ShouldBypass("api.corp.example"), ".domain must match a subdomain");
            Assert.IsTrue(settings.ShouldBypass("corp.example"), ".domain must match the apex");
            Assert.IsTrue(settings.ShouldBypass("10.1.2.3"), "CIDR must match an address inside it");
            Assert.IsTrue(settings.ShouldBypass("::1"), "[::1] must match the bracket-stripped host");
            Assert.IsTrue(settings.ShouldBypass("[::1]"));

            Assert.IsFalse(settings.ShouldBypass("corp.example.org"));
            Assert.IsFalse(settings.ShouldBypass("notcorp.example"));
            Assert.IsFalse(settings.ShouldBypass("11.1.2.3"));
            Assert.IsFalse(settings.ShouldBypass("::2"));
        }

        [TestCase("api.corp.example", 80)]
        [TestCase("10.1.2.3", 80)]
        [TestCase("::1", 443)]
        public void FromProxySettings_BypassList_AgreesWithHttpMatcher(string host, int port)
        {
            var core = new ProxySettings { Address = ProxyUri, BypassList = CorpRules };

            var settings = WebSocketProxySettings.FromProxySettings(core);

            Assert.IsTrue(ProxyBypassMatcher.IsBypassed(host, port, core.BypassList));
            Assert.IsTrue(settings.ShouldBypass(host, port));
        }

        [Test]
        public void ShouldBypass_PortRule_MatchesOnlyThatPort()
        {
            var settings = new WebSocketProxySettings(ProxyUri, null, new[] { "ws.example:8080" });

            Assert.IsTrue(settings.ShouldBypass("ws.example", 8080));
            Assert.IsFalse(settings.ShouldBypass("ws.example", 80));
            Assert.IsFalse(settings.ShouldBypass("ws.example"), "a port rule needs the port");
        }

        [Test]
        public void FromProxySettings_CopiesAddressCredentialsBypassAndConsent()
        {
            var bypass = new List<string> { ".corp.example" };
            var core = new ProxySettings
            {
                Address = ProxyUri,
                Credentials = new NetworkCredential("user", "pass"),
                BypassList = bypass,
                AllowPlaintextProxyAuth = true
            };

            var settings = WebSocketProxySettings.FromProxySettings(core);
            bypass.Add("other.example");
            core.AllowPlaintextProxyAuth = false;

            Assert.AreEqual(ProxyUri, settings.ProxyUri);
            Assert.IsTrue(settings.Credentials.HasValue);
            Assert.AreEqual("user", settings.Credentials.Value.Username);
            Assert.AreEqual("pass", settings.Credentials.Value.Password);
            Assert.IsTrue(settings.AllowPlaintextProxyAuth);
            CollectionAssert.AreEqual(new[] { ".corp.example" }, settings.BypassList);
        }

        [Test]
        public void FromProxySettings_NoAddress_IsNone_InvalidSettings_Throw()
        {
            Assert.AreSame(WebSocketProxySettings.None, WebSocketProxySettings.FromProxySettings(new ProxySettings()));
            Assert.Throws<ArgumentNullException>(() => WebSocketProxySettings.FromProxySettings(null));
            Assert.Throws<ArgumentException>(() => WebSocketProxySettings.FromProxySettings(
                new ProxySettings { Address = new Uri("https://proxy.example:3128") }));
            Assert.Throws<ArgumentException>(() => WebSocketProxySettings.FromProxySettings(
                new ProxySettings { Credentials = new NetworkCredential("user", "pass") }));
        }

        [Test]
        public void Constructor_KeepsCleartextOnlyConsent()
        {
            Assert.IsTrue(new WebSocketProxySettings(ProxyUri).AllowPlaintextProxyAuth);
        }

        [Test]
        public void Connect_CidrBypassRule_ConnectsDirectly()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer();
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = new WebSocketProxySettings(
                    new Uri("http://127.0.0.1:" + proxy.Port), null, new[] { "127.0.0.0/8" });

                await client.ConnectAsync(server.CreateUri("/cidr-bypass"), options, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.AreEqual(WebSocketState.Open, client.State);
                Assert.AreEqual(0, proxy.ConnectionCount, "a CIDR bypass rule must skip the proxy");
            });
        }

        [Test]
        public void Connect_PortRule_BypassesOnlyThatPort()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer();
                var proxyUri = new Uri("http://127.0.0.1:" + proxy.Port);

                await using (var direct = new WebSocketClient(new RawSocketWebSocketTransport()))
                {
                    var options = CreateOptions();
                    options.ProxySettings = new WebSocketProxySettings(
                        proxyUri, null, new[] { "127.0.0.1:" + server.Port });
                    await direct.ConnectAsync(server.CreateUri("/port-match"), options, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                Assert.AreEqual(0, proxy.ConnectionCount, "a rule for the target port must skip the proxy");

                await using (var proxied = new WebSocketClient(new RawSocketWebSocketTransport()))
                {
                    var options = CreateOptions();
                    int otherPort = server.Port == 1 ? 2 : 1;
                    options.ProxySettings = new WebSocketProxySettings(
                        proxyUri, null, new[] { "127.0.0.1:" + otherPort });
                    await proxied.ConnectAsync(server.CreateUri("/port-mismatch"), options, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                Assert.AreEqual("127.0.0.1:" + server.Port, proxy.LastAuthority, "a rule for another port must not bypass");
            });
        }

        [Test]
        public void Connect_FromProxySettingsWithoutPlaintextAuth_DoesNotSendCredentials()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer("user", "pass");
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = WebSocketProxySettings.FromProxySettings(new ProxySettings
                {
                    Address = new Uri("http://127.0.0.1:" + proxy.Port),
                    Credentials = new NetworkCredential("user", "pass"),
                    UseEnvironmentVariables = false
                });

                var ex = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.ConnectAsync(
                        server.CreateUri("/no-consent"),
                        options,
                        CancellationToken.None).ConfigureAwait(false));

                // AllowCleartext is true: only ProxySettings.AllowPlaintextProxyAuth withholds the credentials.
                Assert.AreEqual(WebSocketError.CleartextNotPermitted, ex.Error);
                StringAssert.Contains("AllowPlaintextProxyAuth", ex.Message);
                Assert.AreEqual(0, proxy.AuthenticatedConnectCount);
            });
        }

        [Test]
        public void Connect_FromProxySettingsWithPlaintextAuth_SendsCredentials()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var proxy = new WebSocketTestProxyServer("user", "pass");
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());

                var options = CreateOptions();
                options.ProxySettings = WebSocketProxySettings.FromProxySettings(new ProxySettings
                {
                    Address = new Uri("http://127.0.0.1:" + proxy.Port),
                    Credentials = new NetworkCredential("user", "pass"),
                    AllowPlaintextProxyAuth = true,
                    UseEnvironmentVariables = false
                });

                await client.ConnectAsync(server.CreateUri("/consent"), options, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.AreEqual(1, proxy.AuthenticatedConnectCount);
                Assert.AreEqual("127.0.0.1:" + server.Port, proxy.LastAuthority);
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
