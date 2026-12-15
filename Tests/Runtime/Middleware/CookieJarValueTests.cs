using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for #764 (a cookie-value is stored and returned byte-for-byte, DQUOTEs
    /// included: RFC 6265 4.1.1 grammar, 5.2 storage steps) and #1252 (domain-match requires the
    /// character before the domain suffix to be '.': RFC 6265 5.1.3).
    /// </summary>
    [TestFixture]
    public class CookieJarValueTests
    {
        [TestCase("token=\"abc\"; Path=/", "token=\"abc\"")]
        [TestCase("session=\"a\\054b:sig\"; Path=/", "session=\"a\\054b:sig\"")]
        [TestCase("empty=\"\"; Path=/", "empty=\"\"")]
        [TestCase("token=  \"abc\"  ; Path=/", "token=\"abc\"")]
        [TestCase("half=\"abc; Path=/", "half=\"abc")]
        public void QuotedValue_IsReturnedByteForByte(string setCookie, string expectedHeader)
        {
            var jar = new CookieJar();
            Store(jar, "https://example.test/", setCookie);

            Assert.AreEqual(expectedHeader, Header(jar, "https://example.test/resource"));
        }

        [TestCase("https://evilexample.com/")]
        [TestCase("https://xexample.com/")]
        public void DomainCookie_IsNotReturnedToHostSharingSuffixWithoutLabelBoundary(string requestUri)
        {
            var jar = new CookieJar();
            Store(jar, "https://example.com/", "sid=1; Path=/; Domain=example.com");

            Assert.AreEqual(1, jar.Count);
            Assert.IsNull(Header(jar, requestUri));
        }

        [TestCase("https://example.com/")]
        [TestCase("https://a.example.com/")]
        [TestCase("https://b.a.example.com/")]
        public void DomainCookie_IsReturnedToDomainAndSubdomains(string requestUri)
        {
            var jar = new CookieJar();
            Store(jar, "https://example.com/", "sid=1; Path=/; Domain=example.com");

            Assert.AreEqual("sid=1", Header(jar, requestUri));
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
