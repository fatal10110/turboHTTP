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
using TurboHTTP.Transport;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #825: a scoped IPv6 literal (RFC 6874 Section 2, <c>http://[fe80::1%25en0]/</c>) is resolved and
    /// dialled with its zone id, so the address gets its scope id; the zone is local to this host and
    /// never reaches the wire host (Host, :authority), the TLS reference identity or the cleartext
    /// policy. No network: the pool's resolver seam maps the host to a loopback listener.
    /// </summary>
    [TestFixture]
    public sealed class Ipv6ZoneConnectHostTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private Func<string, bool> _savedPlatformPolicy;

        [SetUp]
        public void SetUp()
        {
            _savedPlatformPolicy = CleartextTrafficPolicy.PlatformPolicy;
            CleartextTrafficPolicy.PlatformPolicy = null;
        }

        [TearDown]
        public void TearDown()
        {
            CleartextTrafficPolicy.PlatformPolicy = _savedPlatformPolicy;
        }

        [TestCase("http://[fe80::1%25en0]:8080/", "fe80::1", "fe80::1%en0")]
        [TestCase("http://[FE80::0:1%25lo]/", "fe80::1", "fe80::1%lo")]
        [TestCase("http://[fe80::1%2511]/", "fe80::1", "fe80::1%11")]
        [TestCase("http://[fe80::1%25eth0.100]/", "fe80::1", "fe80::1%eth0.100")]
        [TestCase("http://[fe80::1%25a%2Fb]/", "fe80::1", "fe80::1")]
        [TestCase("http://[fe80::1%25]/", "fe80::1", "fe80::1")]
        [TestCase("http://[2001:db8::1]:8443/", "2001:db8::1", "2001:db8::1")]
        [TestCase("http://[::1]/", "::1", "::1")]
        [TestCase("http://192.0.2.1/", "192.0.2.1", "192.0.2.1")]
        [TestCase("http://Example.COM/", "example.com", "example.com")]
        public void ConnectHost_KeepsZone_LookupAndWireHostDropIt(string uri, string lookup, string connect)
        {
            var parsed = new Uri(uri);
            Assert.IsTrue(WireHost.TryFromUri(parsed, out var wireHost, out var error), error);

            var lookupHost = WireHost.LookupHost(parsed, wireHost);

            Assert.AreEqual(lookup, lookupHost);
            Assert.AreEqual(lookup, WireHost.LookupHost(parsed));
            Assert.AreEqual(connect, WireHost.ConnectHost(parsed, lookupHost));
            StringAssert.DoesNotContain("%", wireHost);
            StringAssert.DoesNotContain("%", HttpAuthority.FromUri(parsed));
        }

        [Test]
        public void ConnectHost_DropsOverlongZone()
        {
            var parsed = new Uri("http://[fe80::1%25" + new string('a', 65) + "]/");

            Assert.AreEqual("fe80::1", WireHost.ConnectHost(parsed, WireHost.LookupHost(parsed)));
        }

        [TestCase("fe80::1%en0", "fe80::1")]
        [TestCase("fe80::1", "fe80::1")]
        [TestCase("example.com", "example.com")]
        [TestCase("192.0.2.1", "192.0.2.1")]
        [TestCase(null, null)]
        public void WithoutZone_StripsOnlyAnIpv6Zone(string host, string expected)
        {
            Assert.AreEqual(expected, WireHost.WithoutZone(host));
        }

        [Test]
        public void Http_ScopedLiteral_DnsGetsZone_HostHeaderOmitsIt()
        {
            var resolved = new List<string>();
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var serve = ServeOneAsync(listener);
                    using var client = CreateClient(LoopbackResolver(resolved), allowCleartext: true);

                    using (var response = await client.Get("http://[fe80::1%25en0]:" + port + "/").SendBufferedAsync())
                        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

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
                CollectionAssert.AreEqual(new[] { "fe80::1%en0" }, resolved);
        }

        [Test]
        public void Https_ScopedLiteral_DnsGetsZone_TlsTargetOmitsIt()
        {
            var resolved = new List<string>();
            var tls = new RecordingTlsProvider();
            Exception caught = null;
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var pool = new TcpConnectionPool(
                        new TcpConnectionPoolSeams(dnsResolver: LoopbackResolverFunc(resolved), tlsProviderResolver: _ => tls));
                    using var client = CreateClient(pool, allowCleartext: false);

                    try
                    {
                        using var response = await client.Get("https://[fe80::1%25en0]:" + port + "/").SendBufferedAsync();
                    }
                    catch (Exception ex) when (!(ex is AssertionException))
                    {
                        caught = ex;
                    }
                }
                finally
                {
                    listener.Stop();
                }
            }, Bound);

            Assert.IsNotNull(caught, "the recording TLS provider fails every handshake");
            lock (resolved)
                CollectionAssert.AreEqual(new[] { "fe80::1%en0" }, resolved);
            lock (tls.Hosts)
                CollectionAssert.AreEqual(new[] { "fe80::1" }, tls.Hosts);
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
            UHttpException caught = null;
            using var client = CreateClient(LoopbackResolver(resolved), allowCleartext: true);

            AssertAsync.Run(async () =>
            {
                try
                {
                    using var response = await client.Get("http://[fe80::1%25en0]:8080/").SendBufferedAsync();
                }
                catch (UHttpException ex)
                {
                    caught = ex;
                }
            }, Bound);

            Assert.IsNotNull(caught);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, caught.HttpError.Type, caught.ToString());
            lock (asked)
                CollectionAssert.AreEqual(new[] { "fe80::1" }, asked);
            lock (resolved)
                CollectionAssert.IsEmpty(resolved, "the refusal happens before DNS");
        }

        private static Func<string, Task<IPAddress[]>> LoopbackResolverFunc(List<string> resolved)
        {
            return host =>
            {
                lock (resolved)
                    resolved.Add(host);
                return Task.FromResult(new[] { IPAddress.Loopback });
            };
        }

        private static TcpConnectionPool LoopbackResolver(List<string> resolved)
        {
            return new TcpConnectionPool(new TcpConnectionPoolSeams(dnsResolver: LoopbackResolverFunc(resolved)));
        }

        private static UHttpClient CreateClient(TcpConnectionPool pool, bool allowCleartext)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new RawSocketTransport(pool),
                DisposeTransport = true,
                AllowCleartext = allowCleartext,
                // Safety bound only: every exchange here is loopback or fails before DNS.
                DefaultTimeout = Bound,
                Proxy = new ProxySettings { UseEnvironmentVariables = false }
            });
        }

        // Reads one request head (bounded) and answers 200 with an empty body.
        private static async Task<string> ServeOneAsync(TcpListener listener)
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

            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(reply, 0, reply.Length).ConfigureAwait(false);
            return head;
        }

        private sealed class RecordingTlsProvider : ITlsProvider
        {
            public readonly List<string> Hosts = new List<string>();

            public string ProviderName => "Recording";

            public bool IsAlpnSupported() => true;

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct)
            {
                lock (Hosts)
                    Hosts.Add(host);
                // ITlsProvider ownership (#933): a failed wrap disposes the stream it was given.
                innerStream.Dispose();
                return Task.FromException<TlsResult>(new AuthenticationFailedForTest());
            }
        }

        private sealed class AuthenticationFailedForTest : IOException
        {
            public AuthenticationFailedForTest()
                : base("test TLS provider: handshake refused")
            {
            }
        }
    }
}
