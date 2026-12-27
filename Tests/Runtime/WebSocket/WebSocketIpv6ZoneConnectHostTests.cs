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
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1621: a scoped IPv6 literal (RFC 6874 Section 2, <c>ws://[fe80::1%25en0]/</c>) is resolved and
    /// dialled with its zone id on a direct connection, so the address gets its scope id; the zone is
    /// local to this host and never reaches the handshake Host header, the CONNECT authority, the TLS
    /// server name, the proxy bypass rules or the cleartext policy. No network: the transport's resolver
    /// seam maps the host to a loopback listener.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketIpv6ZoneConnectHostTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private Func<string, bool> _savedPlatformPolicy;

        [SetUp]
        public void SetUp()
        {
            _savedPlatformPolicy = CleartextTrafficPolicy.PlatformPolicy;
            CleartextTrafficPolicy.PlatformPolicy = null;
            InterfaceZone.Lookup = name => name == "en0" ? 7u : 0u;
        }

        [TearDown]
        public void TearDown()
        {
            CleartextTrafficPolicy.PlatformPolicy = _savedPlatformPolicy;
            InterfaceZone.Lookup = null;
        }

        [Test]
        public void Ws_ScopedLiteral_DnsGetsZone_HostHeaderOmitsIt()
        {
            var resolved = new List<string>();
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var serve = RefuseOneAsync(listener, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    var transport = new RawSocketWebSocketTransport(TlsBackend.Auto, null, LoopbackResolver(resolved));
                    await using var client = new WebSocketClient(transport);

                    var failure = await ConnectFailureAsync(() => client.ConnectAsync(
                        new Uri("ws://[fe80::1%25en0]:" + port + "/"),
                        CreateOptions(allowCleartext: true),
                        CancellationToken.None));

                    Assert.IsInstanceOf<WebSocketException>(failure, "the server refuses the upgrade");
                    var head = await serve;
                    StringAssert.Contains("\r\nHost: [fe80::1]:" + port + "\r\n", head);
                    StringAssert.DoesNotContain("%", head);
                }
                finally
                {
                    listener.Stop();
                }
            }, Bound);

            lock (resolved)
                CollectionAssert.AreEqual(new[] { "fe80::1%7" }, resolved);
        }

        [TestCase("[fe80::1%25en0]", "fe80::1%7", "fe80::1")]
        [TestCase("[::1]", "::1", "::1")]
        [TestCase("127.0.0.1", "127.0.0.1", "127.0.0.1")]
        [TestCase("Example.COM", "example.com", "example.com")]
        public void Wss_DnsGetsZone_TlsTargetOmitsIt(string uriHost, string expectedDns, string expectedTls)
        {
            var resolved = new List<string>();
            var tls = new RecordingTlsProvider();
            AssertAsync.Run(async () =>
            {
                // The backlog completes the TCP connect; nothing needs to be accepted.
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    using var transport = new RawSocketWebSocketTransport(
                        TlsBackend.Auto, null, LoopbackResolver(resolved));
                    var options = CreateOptions(allowCleartext: false);
                    options.TlsProvider = tls;

                    var failure = await ConnectFailureAsync(() => transport.ConnectAsync(
                        new Uri("wss://" + uriHost + ":" + port + "/"), options, CancellationToken.None));

                    Assert.IsInstanceOf<HandshakeRefusedException>(failure);
                }
                finally
                {
                    listener.Stop();
                }
            }, Bound);

            lock (resolved)
                CollectionAssert.AreEqual(new[] { expectedDns }, resolved);
            lock (tls.Hosts)
                CollectionAssert.AreEqual(new[] { expectedTls }, tls.Hosts);
        }

        [Test]
        public void Proxied_ScopedLiteral_ProxyIsResolved_ConnectAuthorityOmitsZone()
        {
            var resolved = new List<string>();
            AssertAsync.Run(async () =>
            {
                var proxy = new TcpListener(IPAddress.Loopback, 0);
                proxy.Start();
                try
                {
                    int port = ((IPEndPoint)proxy.LocalEndpoint).Port;
                    var serve = RefuseOneAsync(proxy, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    using var transport = new RawSocketWebSocketTransport(
                        TlsBackend.Auto, null, LoopbackResolver(resolved));
                    var options = CreateOptions(allowCleartext: true);
                    options.ProxySettings = new WebSocketProxySettings(new Uri("http://proxy.test:" + port));

                    var failure = await ConnectFailureAsync(() => transport.ConnectAsync(
                        new Uri("ws://[fe80::1%25en0]:8080/"), options, CancellationToken.None));

                    Assert.IsInstanceOf<WebSocketException>(failure, "the proxy refuses the tunnel");
                    var head = await serve;
                    StringAssert.StartsWith("CONNECT [fe80::1]:8080 HTTP/1.1\r\n", head);
                    StringAssert.DoesNotContain("%", head);
                }
                finally
                {
                    proxy.Stop();
                }
            }, Bound);

            lock (resolved)
                CollectionAssert.AreEqual(new[] { "proxy.test" }, resolved);
        }

        [Test]
        public void BypassRule_MatchesZoneFreeHost_AndDirectDialKeepsZone()
        {
            var resolved = new List<string>();
            using var transport = new RawSocketWebSocketTransport(
                TlsBackend.Auto,
                null,
                host =>
                {
                    lock (resolved)
                        resolved.Add(host);
                    return Task.FromException<IPAddress[]>(new HandshakeRefusedException());
                });
            var options = CreateOptions(allowCleartext: true);
            options.ProxySettings = new WebSocketProxySettings(
                new Uri("http://proxy.test:8080"), bypassList: new[] { "fe80::1" });

            AssertAsync.ThrowsAsync<HandshakeRefusedException>(
                () => transport.ConnectAsync(new Uri("ws://[fe80::1%25en0]:8080/"), options, CancellationToken.None),
                Bound);

            lock (resolved)
                CollectionAssert.AreEqual(new[] { "fe80::1%7" }, resolved);
        }

        [Test]
        public void CleartextPolicy_ScopedLiteral_SeesZoneFreeHost()
        {
            var asked = new List<string>();
            CleartextTrafficPolicy.PlatformPolicy = host =>
            {
                lock (asked)
                    asked.Add(host);
                return false;
            };
            var resolved = new List<string>();
            using var transport = new RawSocketWebSocketTransport(TlsBackend.Auto, null, LoopbackResolver(resolved));

            var ex = AssertAsync.ThrowsAsync<WebSocketException>(
                () => transport.ConnectAsync(
                    new Uri("ws://[fe80::1%25en0]:8080/"), CreateOptions(allowCleartext: true), CancellationToken.None),
                Bound);

            Assert.AreEqual(WebSocketError.CleartextNotPermitted, ex.Error);
            lock (asked)
                CollectionAssert.AreEqual(new[] { "fe80::1" }, asked);
            lock (resolved)
                CollectionAssert.IsEmpty(resolved, "the refusal happens before DNS");
        }

        private static WebSocketConnectionOptions CreateOptions(bool allowCleartext)
        {
            return new WebSocketConnectionOptions
            {
                AllowCleartext = allowCleartext,
                // Safety bound only: every exchange here is loopback.
                HandshakeTimeout = Bound,
                PingInterval = TimeSpan.Zero
            };
        }

        private static Func<string, Task<IPAddress[]>> LoopbackResolver(List<string> resolved)
        {
            return host =>
            {
                lock (resolved)
                    resolved.Add(host);
                return Task.FromResult(new[] { IPAddress.Loopback });
            };
        }

        private static async Task<Exception> ConnectFailureAsync(Func<Task> connect)
        {
            try
            {
                await connect();
            }
            catch (Exception ex)
            {
                return ex;
            }

            return null;
        }

        // Reads one request head (bounded), answers with the given refusal and returns the head.
        private static async Task<string> RefuseOneAsync(TcpListener listener, string reply)
        {
            using var socket = await listener.AcceptSocketAsync().ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            var buffer = new byte[8192];
            int length = 0;
            string head;
            while (true)
            {
                int read = await stream.ReadAsync(buffer, length, buffer.Length - length).ConfigureAwait(false);
                if (read == 0)
                    throw new IOException("The client closed before the request head ended.");
                length += read;
                head = Encoding.ASCII.GetString(buffer, 0, length);
                if (head.Contains("\r\n\r\n"))
                    break;
                if (length == buffer.Length)
                    throw new IOException("The request head exceeds the test bound.");
            }

            var bytes = Encoding.ASCII.GetBytes(reply);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            return head;
        }

        private sealed class RecordingTlsProvider : ITlsProvider
        {
            public readonly List<string> Hosts = new List<string>();

            public string ProviderName => "Recording";

            public bool IsAlpnSupported() => false;

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct)
            {
                lock (Hosts)
                    Hosts.Add(host);
                // ITlsProvider ownership (#933): a failed wrap disposes the stream it was given.
                innerStream.Dispose();
                return Task.FromException<TlsResult>(new HandshakeRefusedException());
            }
        }

        private sealed class HandshakeRefusedException : Exception
        {
        }
    }
}
