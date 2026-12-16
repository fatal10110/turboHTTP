using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for #770: the per-domain limit counts by registrable domain and runs
    /// before the total limit (RFC 6265 section 5.3), so one site cannot evict other sites' cookies.
    /// </summary>
    [TestFixture]
    public class CookieJarLimitTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [Test]
        public void ResponseSettingCookiesOnEveryParentDomain_DoesNotEvictUnrelatedSites()
        {
            var jar = new CookieJar(maxCookiesPerDomain: 3, maxTotalCookies: 10);
            Store(jar, "https://www.example.org/", T0, "org=1; Path=/");
            Store(jar, "https://shop.test.net/", T0, "net=1; Path=/");
            Store(jar, "https://store.site.co.uk/", T0, "uk=1; Path=/");

            var flood = new List<string>();
            string[] parents = { "a.b.c.evil.com", "b.c.evil.com", "c.evil.com", "evil.com" };
            for (int p = 0; p < parents.Length; p++)
            {
                for (int i = 0; i < 3; i++)
                    flood.Add("d" + p + "_" + i + "=x; Path=/; Domain=" + parents[p]);
            }

            for (int i = 0; i < 3; i++)
                flood.Add("h" + i + "=x; Path=/");

            jar.StoreFromSetCookieHeaders(new Uri("https://a.b.c.evil.com/"), flood, T0.AddMinutes(1));

            Assert.AreEqual("org=1", Header(jar, "https://www.example.org/"));
            Assert.AreEqual("net=1", Header(jar, "https://shop.test.net/"));
            Assert.AreEqual("uk=1", Header(jar, "https://store.site.co.uk/"));

            // 15 cookies for evil.com were offered; its registrable-domain budget is 3.
            Assert.AreEqual(6, jar.Count);
            var evilHeader = Header(jar, "https://a.b.c.evil.com/");
            Assert.IsNotNull(evilHeader);
            Assert.AreEqual(3, evilHeader.Split(';').Length);
        }

        [Test]
        public void PerDomainLimit_RunsBeforeTotalLimit_ForASingleDomain()
        {
            var jar = new CookieJar(maxCookiesPerDomain: 2, maxTotalCookies: 3);
            Store(jar, "https://other.org/", T0, "keep=1; Path=/");

            jar.StoreFromSetCookieHeaders(
                new Uri("https://evil.com/"),
                new[] { "a=1; Path=/", "b=1; Path=/", "c=1; Path=/" },
                T0.AddMinutes(1));

            Assert.AreEqual("keep=1", Header(jar, "https://other.org/"));
            Assert.AreEqual(3, jar.Count);
        }

        [Test]
        public void PerDomainLimit_CountsSubdomainsOfOneRegistrableDomainTogether()
        {
            var jar = new CookieJar(maxCookiesPerDomain: 2, maxTotalCookies: 100);
            Store(jar, "https://a.example.com/", T0, "first=1; Path=/");
            Store(jar, "https://b.example.com/", T0.AddMinutes(1), "second=1; Path=/");
            Store(jar, "https://example.com/", T0.AddMinutes(2), "third=1; Path=/");

            Assert.AreEqual(2, jar.Count);
            Assert.IsNull(Header(jar, "https://a.example.com/"), "the least recently used cookie is evicted");
            Assert.AreEqual("second=1", Header(jar, "https://b.example.com/"));
            Assert.AreEqual("third=1", Header(jar, "https://example.com/"));
        }

        [Test]
        public void PerDomainLimit_EvictsTheLeastRecentlyUsedCookieOfTheDomain()
        {
            var jar = new CookieJar(maxCookiesPerDomain: 2, maxTotalCookies: 100);
            Store(jar, "https://a.example.com/", T0, "first=1; Path=/");
            Store(jar, "https://b.example.com/", T0.AddMinutes(1), "second=1; Path=/");

            // Reading "first" makes "second" the least recently used cookie of example.com.
            Assert.AreEqual("first=1", jar.GetCookieHeader(new Uri("https://a.example.com/"), HttpMethod.GET, isCrossSiteRequest: false, T0.AddMinutes(2)));
            Store(jar, "https://example.com/", T0.AddMinutes(3), "third=1; Path=/");

            Assert.AreEqual(2, jar.Count);
            Assert.AreEqual("first=1", Header(jar, "https://a.example.com/"));
            Assert.IsNull(Header(jar, "https://b.example.com/"));
        }

        [TestCase("https://one.co.uk/", "https://two.co.uk/")]
        [TestCase("https://one.github.io/", "https://two.github.io/")]
        [TestCase("https://10.0.1.1/", "https://192.168.1.1/")]
        [TestCase("https://[::1]/", "https://[::2]/")]
        public void PerDomainLimit_KeepsSitesUnderAPublicSuffixOrIpLiteralsApart(string first, string second)
        {
            var jar = new CookieJar(maxCookiesPerDomain: 1, maxTotalCookies: 100);
            Store(jar, first, T0, "a=1; Path=/");
            Store(jar, second, T0.AddMinutes(1), "b=1; Path=/");

            Assert.AreEqual(2, jar.Count);
            Assert.AreEqual("a=1", Header(jar, first));
            Assert.AreEqual("b=1", Header(jar, second));
        }

        [Test]
        public void PerDomainLimit_UsesTheCallerPublicSuffixPredicate()
        {
            var jar = new CookieJar(maxCookiesPerDomain: 1, maxTotalCookies: 100, isPublicSuffix: d => d == "platform.test");
            Store(jar, "https://one.platform.test/", T0, "a=1; Path=/");
            Store(jar, "https://two.platform.test/", T0.AddMinutes(1), "b=1; Path=/");

            Assert.AreEqual(2, jar.Count);
        }

        [Test]
        public void TotalLimit_StillEvictsTheLeastRecentlyUsedCookie()
        {
            var jar = new CookieJar(maxCookiesPerDomain: 50, maxTotalCookies: 3);
            Store(jar, "https://one.example/", T0, "a=1; Path=/");
            Store(jar, "https://two.example/", T0.AddMinutes(1), "b=1; Path=/");
            Store(jar, "https://three.example/", T0.AddMinutes(2), "c=1; Path=/");
            Store(jar, "https://four.example/", T0.AddMinutes(3), "d=1; Path=/");

            Assert.AreEqual(3, jar.Count);
            Assert.IsNull(Header(jar, "https://one.example/"));
            Assert.AreEqual("d=1", Header(jar, "https://four.example/"));
        }

        [TestCase("a.b.c.evil.com", false, "evil.com")]
        [TestCase("evil.com", false, "evil.com")]
        [TestCase("www.shop.co.uk", false, "shop.co.uk")]
        [TestCase("tenant.github.io", false, "tenant.github.io")]
        [TestCase("github.io", false, "github.io")]
        [TestCase("localhost", false, "localhost")]
        [TestCase("192.168.1.1", true, "192.168.1.1")]
        public void GetLimitGroup_ReturnsTheRegistrableDomain(string domain, bool isIpHost, string expected)
        {
            Assert.AreEqual(expected, CookieJar.GetLimitGroup(domain, isIpHost, isPublicSuffix: null));
        }

        private static void Store(CookieJar jar, string uri, DateTime nowUtc, string setCookie)
        {
            jar.StoreFromSetCookieHeaders(new Uri(uri), new[] { setCookie }, nowUtc);
        }

        private static string Header(CookieJar jar, string uri)
        {
            return jar.GetCookieHeader(new Uri(uri), HttpMethod.GET, isCrossSiteRequest: false);
        }
    }
}
