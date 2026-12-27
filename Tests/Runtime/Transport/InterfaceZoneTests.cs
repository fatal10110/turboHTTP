using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #825: the zone id of a scoped IPv6 literal may be an interface name (RFC 4007 Section 11.2). It is turned
    /// into the interface index before DNS, since Mono parses a name as scope 0; a name without an interface fails
    /// the request and never dials the address without its zone. No IPv6 and no real interface: the name lookup
    /// and the pool's resolver are seams.
    /// </summary>
    [TestFixture]
    public sealed class InterfaceZoneTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private readonly List<string> _lookups = new List<string>();

        [SetUp]
        public void SetUp()
        {
            _lookups.Clear();
            InterfaceZone.Lookup = name =>
            {
                lock (_lookups)
                    _lookups.Add(name);
                return name == "wlan0" ? 31u : name == "abcdefghijklmno" ? 5u : 0u;
            };
        }

        [TearDown]
        public void TearDown()
        {
            InterfaceZone.Lookup = null;
        }

        [TestCase("http://[fe80::1%25wlan0]/", "fe80::1%31")]
        [TestCase("http://[fe80::1%25wl%61n0]/", "fe80::1%31")]
        [TestCase("http://[fe80::1%25abcdefghijklmno]/", "fe80::1%5")]
        public void ConnectHost_InterfaceName_BecomesItsIndex(string uri, string expected)
        {
            Assert.AreEqual(expected, ConnectHost(uri, out var error), error);
            Assert.IsNull(error);
            Assert.AreEqual(1, _lookups.Count);
        }

        [TestCase("http://[fe80::1%2531]/", "fe80::1%31")]
        [TestCase("http://[fe80::1%250]/", "fe80::1%0")]
        [TestCase("http://[fe80::1%254294967295]/", "fe80::1%4294967295")]
        [TestCase("http://[fe80::1]/", "fe80::1")]
        [TestCase("http://192.0.2.1/", "192.0.2.1")]
        [TestCase("http://wlan0/", "wlan0")]
        public void ConnectHost_WithoutAName_DoesNotLookUp(string uri, string expected)
        {
            Assert.AreEqual(expected, ConnectHost(uri, out var error), error);
            Assert.IsNull(error);
            CollectionAssert.IsEmpty(_lookups);
        }

        // The last two are no interface index (over 32 bits) and longer than an interface name can be
        // (bionic would truncate it to the name of another interface).
        [TestCase("eth9")]
        [TestCase("3a")]
        [TestCase("4294967296")]
        [TestCase("abcdefghijklmnop")]
        public void ConnectHost_UnknownName_FailsAndNamesOnlyTheZone(string zone)
        {
            Assert.IsNull(ConnectHost("http://[fe80::1%25" + zone + "]/", out var error));
            StringAssert.Contains("'" + zone + "'", error);
            StringAssert.DoesNotContain("fe80", error);
            CollectionAssert.DoesNotContain(_lookups, "abcdefghijklmnop");
        }

        [TestCase("a%2Fb")]
        [TestCase("a%0D%0Ab")]
        [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
        public void ConnectHost_InvalidZone_FailsWithoutLookupOrEcho(string zone)
        {
            Assert.IsNull(ConnectHost("http://[fe80::1%25" + zone + "]/", out var error));
            Assert.AreEqual(WireHost.InvalidZoneMessage, error);
            CollectionAssert.IsEmpty(_lookups);
        }

        [Test]
        public void SystemLookup_FindsTheLoopbackInterface()
        {
            // "lo" on Linux and Android, "lo0" on Apple platforms; Windows has no lookup.
            var loopback = Math.Max(InterfaceZone.SystemIndexOf("lo"), InterfaceZone.SystemIndexOf("lo0"));

            Assert.AreEqual(Path.DirectorySeparatorChar == '/', loopback != 0);
            Assert.AreEqual(0u, InterfaceZone.SystemIndexOf("no-such-if"));
        }

        [Test]
        public void Http_UnknownName_IsInvalidRequest_AndNeverResolves()
        {
            var resolved = new List<string>();

            var failure = Send("http://[fe80::1%25eth9]:8080/", resolved, proxy: null);

            Assert.AreEqual(UHttpErrorType.InvalidRequest, failure.HttpError.Type, failure.ToString());
            StringAssert.Contains("'eth9'", failure.HttpError.Message);
            StringAssert.DoesNotContain("fe80", failure.HttpError.Message);
            CollectionAssert.IsEmpty(resolved);
        }

        [Test]
        public void Http_Name_IsResolvedOnceAsItsIndex()
        {
            var resolved = new List<string>();

            Send("http://[fe80::1%25wlan0]:8080/", resolved, proxy: null);

            CollectionAssert.AreEqual(new[] { "fe80::1%31" }, resolved);
            CollectionAssert.AreEqual(new[] { "wlan0" }, _lookups);
        }

        [Test]
        public void Http_ThroughAProxy_DoesNotLookUp()
        {
            var resolved = new List<string>();

            Send("http://[fe80::1%25eth9]:8080/", resolved, new Uri("http://proxy.test:3128"));

            CollectionAssert.AreEqual(new[] { "proxy.test" }, resolved);
            CollectionAssert.IsEmpty(_lookups);
        }

        private static string ConnectHost(string uri, out string error)
        {
            var parsed = new Uri(uri);
            return WireHost.ConnectHost(parsed, WireHost.LookupHost(parsed), out error);
        }

        // Every request here fails: before DNS, or in the resolver, which records the host and refuses it.
        private static UHttpException Send(string uri, List<string> resolved, Uri proxy)
        {
            var pool = new TcpConnectionPool(new TcpConnectionPoolSeams(dnsResolver: host =>
            {
                lock (resolved)
                    resolved.Add(host);
                return Task.FromException<IPAddress[]>(new IOException("test resolver: refused"));
            }));
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new RawSocketTransport(pool),
                DisposeTransport = true,
                AllowCleartext = true,
                DefaultTimeout = Bound,
                Proxy = new ProxySettings { Address = proxy, UseEnvironmentVariables = false }
            });

            return AssertAsync.ThrowsAsync<UHttpException>(
                async () =>
                {
                    using var response = await client.Get(uri).SendBufferedAsync();
                },
                Bound);
        }
    }
}
