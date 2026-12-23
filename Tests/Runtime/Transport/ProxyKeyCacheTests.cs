using System;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// The connection keys of proxied requests are built once per proxy and origin (#834), and a cached key
    /// never outlives the credentials it stands for (#835).
    /// </summary>
    [TestFixture]
    public class ProxyKeyCacheTests
    {
        [Test]
        public void TunnelKeys_SameProxyAndOrigin_AreTheSameString()
        {
            using var pool = new TcpConnectionPool();
            var connector = new ProxyConnector(pool, http2ThroughConnectTunnels: true);
            var proxy = Credentialed("alice", "secret-a");

            var keyHost = connector.GetTunnelProxyKeyHost("proxy.test", proxy);
            var poolKey = connector.GetConnectTunnelPoolKey(keyHost, 3128, "example.com", 443);

            Assert.AreEqual(ProxyConnector.BuildTunnelProxyKeyHost("proxy.test", proxy), keyHost);
            Assert.AreEqual(ProxyConnector.BuildConnectTunnelPoolKey(keyHost, 3128, "example.com", 443), poolKey);
            Assert.AreSame(keyHost, connector.GetTunnelProxyKeyHost("proxy.test", proxy.Clone()), "equal credentials");
            Assert.AreSame(poolKey, connector.GetConnectTunnelPoolKey(keyHost, 3128, "example.com", 443));
        }

        [Test]
        public void TunnelProxyKeyHost_CredentialsChangedInPlace_NeverServesTheOldKey()
        {
            using var pool = new TcpConnectionPool();
            var connector = new ProxyConnector(pool, http2ThroughConnectTunnels: false);
            var proxy = Credentialed("alice", "secret-a");
            var original = connector.GetTunnelProxyKeyHost("proxy.test", proxy);

            proxy.Credentials.Password = "secret-b";
            var changedPassword = connector.GetTunnelProxyKeyHost("proxy.test", proxy);
            proxy.Credentials.Domain = "corp";
            var changedDomain = connector.GetTunnelProxyKeyHost("proxy.test", proxy);
            proxy.Credentials.UserName = "bob";
            var changedUser = connector.GetTunnelProxyKeyHost("proxy.test", proxy);
            var otherProxy = connector.GetTunnelProxyKeyHost("other.test", proxy);
            proxy.Credentials = null;

            CollectionAssert.AllItemsAreUnique(
                new[] { original, changedPassword, changedDomain, changedUser, otherProxy });
            Assert.AreEqual(ProxyConnector.BuildTunnelProxyKeyHost("other.test", Credentialed("bob", "secret-b", "corp")), otherProxy);
            Assert.AreEqual("other.test", connector.GetTunnelProxyKeyHost("other.test", proxy), "no credentials");
            StringAssert.DoesNotContain("secret", original + changedPassword + changedDomain + changedUser);
            StringAssert.DoesNotContain("alice", original + changedPassword + changedDomain);
        }

        [Test]
        public void EndpointPairKeyCache_SeparatesEveryPart()
        {
            var cache = new EndpointPairKeyCache(ProxyConnector.BuildConnectTunnelPoolKey);

            CollectionAssert.AllItemsAreUnique(new[]
            {
                cache.Get("proxy.test", 3128, "example.com", 443),
                cache.Get("other.test", 3128, "example.com", 443),
                cache.Get("proxy.test", 8080, "example.com", 443),
                cache.Get("proxy.test", 3128, "example.org", 443),
                cache.Get("proxy.test", 3128, "example.com", 8443)
            });
            Assert.AreEqual(5, cache.Count);
        }

        // Origins can come from a peer (redirects): the cache never grows past its bound.
        [Test]
        public void EndpointPairKeyCache_ManyOrigins_StaysBounded()
        {
            var cache = new EndpointPairKeyCache(ProxyConnector.BuildConnectTunnelPoolKey);

            for (int i = 0; i < EndpointPairKeyCache.MaxEntries * 3; i++)
            {
                var origin = "o" + i + ".example";
                Assert.AreEqual(
                    ProxyConnector.BuildConnectTunnelPoolKey("proxy.test", 3128, origin, 443),
                    cache.Get("proxy.test", 3128, origin, 443));
                Assert.LessOrEqual(cache.Count, EndpointPairKeyCache.MaxEntries);
            }
        }

        [Test]
        public void ProxyHop_Text_NeverContainsTheCredential()
        {
            var hop = ProxyHop.Forward("Basic YWxpY2U6c2VjcmV0LWE=");

            Assert.AreEqual("Forward", hop.ToString());
        }

        private static ProxySettings Credentialed(string user, string password, string domain = null) => new ProxySettings
        {
            Address = new Uri("http://proxy.test:3128"),
            Credentials = new NetworkCredential(user, password, domain),
            AllowPlaintextProxyAuth = true
        };
    }
}
