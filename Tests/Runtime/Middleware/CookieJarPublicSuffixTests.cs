using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
#if !TURBOHTTP_NO_PUBLIC_SUFFIX_LIST
using TurboHTTP.PublicSuffix;
#endif

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #772: the default jar scopes <c>Domain</c> attributes by the bundled Public Suffix List (RFC 6265
    /// section 5.3 step 5), falls back to its built-in list without it, and a caller's predicate
    /// replaces both. #765: hosts and <c>Domain</c> attributes are compared as A-labels (5.1.2).
    /// #768: the clock a store uses is the clock its limit pass uses.
    /// The cases that need the bundled list compile only when TurboHTTP.PublicSuffix does (it is
    /// excluded by the <c>TURBOHTTP_NO_PUBLIC_SUFFIX_LIST</c> opt-out); the rest run in both modes.
    /// </summary>
    [TestFixture]
    public class CookieJarPublicSuffixTests
    {
        private static readonly DateTime T0 = new DateTime(2020, 6, 1, 12, 0, 0, DateTimeKind.Utc);

#if !TURBOHTTP_NO_PUBLIC_SUFFIX_LIST
        [SetUp]
        public void RegisterTheBundledList()
        {
            // What TurboHTTP.PublicSuffix does at startup; idempotent.
            PublicSuffixListRegistration.EnsureRegistered();
        }

        // ---- #772: the bundled list ----

        [TestCase("https://bucket.s3.amazonaws.com/", "s3.amazonaws.com", "https://other.s3.amazonaws.com/")]
        [TestCase("https://school.nsw.edu.au/", "nsw.edu.au", "https://other.nsw.edu.au/")]
        [TestCase("https://www.shop.kawasaki.jp/", "shop.kawasaki.jp", "https://other.shop.kawasaki.jp/")] // *.kawasaki.jp
        [TestCase("https://shop.xn--55qx5d.cn/", "xn--55qx5d.cn", "https://other.xn--55qx5d.cn/")] // 公司.cn, an IDN rule
        [TestCase("https://tenant.github.io/", "github.io", "https://other.github.io/")]
        public void DefaultJar_RejectsDomainNamingAListedPublicSuffix(string origin, string domain, string sibling)
        {
            var jar = new CookieJar();
            Store(jar, origin, "sid=1; Path=/; Domain=" + domain);

            Assert.AreEqual(0, jar.Count);
            Assert.IsNull(Header(jar, origin));
            Assert.IsNull(Header(jar, sibling));
        }

        [Test]
        public void DefaultJar_DomainEqualToAListedSuffixHost_IsStoredHostOnly()
        {
            var jar = new CookieJar();
            Store(jar, "https://s3.amazonaws.com/", "sid=1; Path=/; Domain=s3.amazonaws.com");

            Assert.AreEqual("sid=1", Header(jar, "https://s3.amazonaws.com/"));
            Assert.IsNull(Header(jar, "https://bucket.s3.amazonaws.com/"));
        }

        [TestCase("https://www.city.kawasaki.jp/", "city.kawasaki.jp", "https://other.city.kawasaki.jp/")] // !city.kawasaki.jp
        [TestCase("https://www.example.co.uk/", "example.co.uk", "https://shop.example.co.uk/")]
        [TestCase("https://www.amazonaws.com/", "amazonaws.com", "https://aws.amazonaws.com/")] // not a listed suffix
        public void DefaultJar_AcceptsDomainNamingARegistrableDomain(string origin, string domain, string sibling)
        {
            var jar = new CookieJar();
            Store(jar, origin, "sid=1; Path=/; Domain=" + domain);

            Assert.AreEqual(1, jar.Count);
            Assert.AreEqual("sid=1", Header(jar, sibling));
        }
#endif

        [Test]
        public void Predicate_ReplacesTheBundledList()
        {
            var permissive = new CookieJar(isPublicSuffix: d => false);
            Store(permissive, "https://bucket.s3.amazonaws.com/", "sid=1; Path=/; Domain=s3.amazonaws.com");
            Assert.AreEqual("sid=1", Header(permissive, "https://other.s3.amazonaws.com/"));

            var strict = new CookieJar(isPublicSuffix: d => d == "example.test");
            Store(strict, "https://www.example.test/", "sid=1; Path=/; Domain=example.test");
            Assert.AreEqual(0, strict.Count);

            // A single label is a public suffix whatever the predicate says.
            Store(permissive, "https://www.localdomain/", "sid=2; Path=/; Domain=localdomain");
            Assert.IsNull(Header(permissive, "https://other.localdomain/"));
        }

        [Test]
        public void WithoutTheList_JarFallsBackToItsBuiltInList()
        {
            var jar = new CookieJar(50, 3000, isPublicSuffix: null, useRegisteredPublicSuffixList: false, utcNow: null);
            Store(jar, "https://bucket.amazonaws.com/", "sid=1; Path=/; Domain=amazonaws.com");
            Store(jar, "https://www.example.co.uk/", "sid=2; Path=/; Domain=co.uk");
            Assert.AreEqual(0, jar.Count);

            // The fallback list is not the Public Suffix List: it does not know s3.amazonaws.com.
            Store(jar, "https://bucket.s3.amazonaws.com/", "sid=3; Path=/; Domain=s3.amazonaws.com");
            Assert.AreEqual("sid=3", Header(jar, "https://other.s3.amazonaws.com/"));
        }

#if !TURBOHTTP_NO_PUBLIC_SUFFIX_LIST
        [Test]
        public void BundledData_DecodesToEveryRule()
        {
            Assert.IsTrue(CookieJar.IsPublicSuffixListRegistered);
            Assert.AreEqual(PublicSuffixListData.RuleCount, PublicSuffixList.LoadBundled().RuleCount);
        }

        [TestCase("com", true)]
        [TestCase("example.com", false)]
        [TestCase("ck", true)]
        [TestCase("foo.ck", true)] // *.ck
        [TestCase("www.ck", false)] // !www.ck
        [TestCase("a.www.ck", false)]
        [TestCase("a.foo.ck", false)]
        [TestCase("xn--55qx5d.cn", true)] // 公司.cn
        [TestCase("shop.xn--55qx5d.cn", false)]
        [TestCase("localdomain", true)] // the implicit "*" rule
        [TestCase("example.localdomain", false)]
        public void Matcher_FollowsTheListAlgorithm(string domain, bool expected)
        {
            var list = PublicSuffixList.Parse("com\n*.ck\n!www.ck\ncn\n公司.cn\n");

            Assert.AreEqual(5, list.RuleCount);
            Assert.AreEqual(expected, list.IsPublicSuffix(domain), domain);
        }
#endif

        // ---- #765: A-labels ----

        [Test]
        public void IdnHost_DomainInALabelForm_IsStoredAndSentBack()
        {
            var jar = new CookieJar();
            Store(jar, "https://bücher.example/", "sid=1; Path=/; Domain=xn--bcher-kva.example");

            Assert.AreEqual(1, jar.Count);
            Assert.AreEqual("sid=1", Header(jar, "https://bücher.example/"));
            Assert.AreEqual("sid=1", Header(jar, "https://www.xn--bcher-kva.example/"));
            Assert.AreEqual(1, jar.GetDomainCount("xn--bcher-kva.example"));
            Assert.AreEqual(1, jar.GetDomainCount("bücher.example"));
        }

        [Test]
        public void IdnHost_HostOnlyCookie_MatchesEitherSpellingOfTheHost()
        {
            var jar = new CookieJar();
            Store(jar, "https://bücher.example/", "sid=1; Path=/");

            Assert.AreEqual("sid=1", Header(jar, "https://xn--bcher-kva.example/"));
            Assert.AreEqual("sid=1", Header(jar, "https://BÜCHER.example/"));
            Assert.IsTrue(jar.Remove("sid", "bücher.example", "/"));
        }

        [Test]
        public void UnicodeDomainAttribute_IsComparedInALabelForm()
        {
            var jar = new CookieJar();
            Store(jar, "https://www.xn--bcher-kva.example/", "sid=1; Path=/; Domain=bücher.example");

            Assert.AreEqual("sid=1", Header(jar, "https://shop.bücher.example/"));
            Assert.AreEqual(1, jar.GetDomainCount("xn--bcher-kva.example"));
        }

#if !TURBOHTTP_NO_PUBLIC_SUFFIX_LIST
        [Test]
        public void UnicodeDomainAttributeNamingAListedSuffix_IsRejected()
        {
            var jar = new CookieJar();
            Store(jar, "https://shop.公司.cn/", "sid=1; Path=/; Domain=公司.cn");

            Assert.AreEqual(0, jar.Count);
        }
#endif

        // ---- #768: one clock per store ----

        [Test]
        public void CookieStoredWithPastOverride_IsReturnedAtTheOverriddenTime()
        {
            var jar = new CookieJar(maxCookiesPerDomain: 1, maxTotalCookies: 1);
            jar.StoreFromSetCookieHeaders(new Uri("https://example.test/"), new[] { "a=b; Max-Age=3600; Path=/" },
                utcNowOverride: T0);

            Assert.AreEqual("a=b", jar.GetCookieHeader(new Uri("https://example.test/"), HttpMethod.GET,
                isCrossSiteRequest: false, utcNowOverride: T0.AddMinutes(1)));
        }

        [Test]
        public void InjectedClock_IsUsedWhenNoOverrideIsPassed()
        {
            var now = T0;
            var jar = new CookieJar(50, 3000, isPublicSuffix: null, useRegisteredPublicSuffixList: true, utcNow: () => now);
            Store(jar, "https://example.test/", "a=b; Max-Age=3600; Path=/");

            now = T0.AddMinutes(59);
            Assert.AreEqual("a=b", Header(jar, "https://example.test/"));

            now = T0.AddMinutes(61);
            Assert.IsNull(Header(jar, "https://example.test/"));
        }

        private static void Store(CookieJar jar, string uri, string setCookie)
        {
            jar.StoreFromSetCookieHeaders(new Uri(uri), new[] { setCookie });
        }

        private static string Header(CookieJar jar, string uri)
        {
            return jar.GetCookieHeader(new Uri(uri), HttpMethod.GET, isCrossSiteRequest: false);
        }
    }
}
