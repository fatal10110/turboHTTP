using System;
using System.Collections.Concurrent;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>The key of the HTTP/2 connection tables (#737, #685).</summary>
    [TestFixture]
    public sealed class RouteKeyTests
    {
        [Test]
        public void Equality_SeparatesEveryPart()
        {
            var tunnel = RouteKey.Tunnel("a.example", 443, "proxy", 3128);
            var others = new[]
            {
                RouteKey.Direct("a.example", 443),
                RouteKey.Tunnel("b.example", 443, "proxy", 3128),
                RouteKey.Tunnel("a.example", 8443, "proxy", 3128),
                RouteKey.Tunnel("a.example", 443, "c0123@proxy", 3128),
                RouteKey.Tunnel("a.example", 443, "proxy", 3129),
                default,
            };

            var table = new ConcurrentDictionary<RouteKey, int>(RouteKey.Comparer.Instance);
            Assert.IsTrue(table.TryAdd(tunnel, 0));
            foreach (var other in others)
            {
                Assert.IsFalse(tunnel.Equals(other));
                Assert.IsTrue(table.TryAdd(other, 1), "a different route is another entry");
            }

            // Built from other string instances, as on every request.
            var same = RouteKey.Tunnel(new string("a.example".ToCharArray()), 443, new string("proxy".ToCharArray()), 3128);
            Assert.AreEqual(tunnel, same);
            Assert.AreEqual(tunnel.GetHashCode(), same.GetHashCode());
            Assert.IsTrue(table.TryGetValue(same, out int value));
            Assert.AreEqual(0, value);
        }

        [Test]
        public void Origin_DropsTheProxy()
        {
            var tunnel = RouteKey.Tunnel("a.example", 443, "proxy", 3128);

            Assert.IsTrue(tunnel.IsTunnel);
            Assert.IsFalse(tunnel.Origin.IsTunnel);
            Assert.AreEqual(RouteKey.Direct("a.example", 443), tunnel.Origin);
        }

        [Test]
        public void Tunnel_WithoutProxyHost_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => RouteKey.Tunnel("a.example", 443, null, 0));
        }

        [Test]
        public void Hosts_CompareCaseInsensitively()
        {
            Assert.AreEqual(RouteKey.Direct("a.example", 443), RouteKey.Direct("A.Example", 443));
            Assert.AreEqual(
                RouteKey.Tunnel("a.example", 443, "c0123@proxy", 3128),
                RouteKey.Tunnel("A.EXAMPLE", 443, "c0123@PROXY", 3128));
        }

        // The transport dials the host of the key: fe80::1%enP2p1s0 on another interface is another address.
        [Test]
        public void ScopedIPv6Host_KeepsItsZone()
        {
            Assert.AreEqual("fe80::1%enP2p1s0", RouteKey.Direct("fe80::1%enP2p1s0", 443).Host);
        }

        // A key is built for every request: a host that is lower case already is not copied.
        [Test]
        public void Host_LowerCase_IsTheCallersInstance()
        {
            var host = new string("a.example".ToCharArray());
            var proxy = new string("proxy".ToCharArray());

            Assert.AreSame(host, RouteKey.Direct(host, 443).Host);
            Assert.AreSame(proxy, RouteKey.Tunnel(host, 443, proxy, 3128).ProxyKeyHost);
        }

        // Two spellings of one origin share its connection (RFC 9113 Section 9.1).
        [TestCase("https://API.Example.COM/", "https://api.example.com/")]
        [TestCase("https://XN--BCHER-KVA.Example/", "https://xn--bcher-kva.example/")]
        [TestCase("https://B\u00dcCHER.Example/", "https://b\u00fccher.example/")]
        [TestCase("https://[2001:DB8::A]/", "https://[2001:db8::a]/")]
        public void LookupHost_AnyCasing_GivesOneKey(string first, string second)
        {
            Assert.AreEqual(
                RouteKey.Direct(WireHost.LookupHost(new Uri(first)), 443),
                RouteKey.Direct(WireHost.LookupHost(new Uri(second)), 443));
        }
    }
}
