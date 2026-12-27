using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1621: a WebSocket URI whose IPv6 zone id is an interface name (RFC 4007 Section 11.2) dials the
    /// interface's index, as the HTTP transport does (#825); an unknown name fails the connect before DNS and is
    /// never dropped. No IPv6 and no real interface: the name lookup and the resolver are seams.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketInterfaceZoneTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private readonly List<string> _lookups = new List<string>();
        private readonly List<string> _resolved = new List<string>();

        [SetUp]
        public void SetUp()
        {
            _lookups.Clear();
            _resolved.Clear();
            InterfaceZone.Lookup = name =>
            {
                lock (_lookups)
                    _lookups.Add(name);
                return name == "wlan0" ? 31u : 0u;
            };
        }

        [TearDown]
        public void TearDown()
        {
            InterfaceZone.Lookup = null;
        }

        [TestCase("ws")]
        [TestCase("wss")]
        public void UnknownName_IsInvalidRequest_AndNeverResolves(string scheme)
        {
            var failure = Connect(scheme + "://[fe80::1%25eth9]:8080/", proxy: null);

            Assert.AreEqual(WebSocketError.InvalidRequest, failure.Error, failure.ToString());
            StringAssert.Contains("'eth9'", failure.Message);
            StringAssert.DoesNotContain("fe80", failure.Message);
            CollectionAssert.IsEmpty(_resolved);
        }

        [Test]
        public void Name_IsResolvedOnceAsItsIndex()
        {
            Connect("ws://[fe80::1%25wlan0]:8080/", proxy: null);

            CollectionAssert.AreEqual(new[] { "fe80::1%31" }, _resolved);
            CollectionAssert.AreEqual(new[] { "wlan0" }, _lookups);
        }

        [Test]
        public void ThroughAProxy_DoesNotLookUp()
        {
            Connect("ws://[fe80::1%25eth9]:8080/", new Uri("http://proxy.test:3128"));

            CollectionAssert.AreEqual(new[] { "proxy.test" }, _resolved);
            CollectionAssert.IsEmpty(_lookups);
        }

        // Every connect here fails: before DNS, or in the resolver, which records the host and refuses it.
        private WebSocketException Connect(string uri, Uri proxy)
        {
            var transport = new RawSocketWebSocketTransport(TlsBackend.Auto, null, host =>
            {
                lock (_resolved)
                    _resolved.Add(host);
                return Task.FromException<IPAddress[]>(new IOException("test resolver: refused"));
            });
            var options = new WebSocketConnectionOptions
            {
                AllowCleartext = true,
                HandshakeTimeout = Bound,
                PingInterval = TimeSpan.Zero
            };
            if (proxy != null)
                options.ProxySettings = new WebSocketProxySettings(proxy);

            return AssertAsync.ThrowsAsync<WebSocketException>(
                async () =>
                {
                    await using var client = new WebSocketClient(transport);
                    await client.ConnectAsync(new Uri(uri), options, CancellationToken.None);
                },
                Bound);
        }
    }
}
