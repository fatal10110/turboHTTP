using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for #801: <see cref="RequestMetadataKeys.IsCrossSiteRequest"/> on a redirect
    /// hop is a site comparison (scheme and registrable domain, RFC 6265bis section 5.2) against the
    /// first request of the chain, not an origin comparison with the previous hop, and stays sticky
    /// once a hop left the site (#802).
    /// </summary>
    [TestFixture]
    public class RedirectSiteForCookiesTests
    {
        public enum CookieOrder
        {
            RedirectOuterCookieInner,
            CookieOuterRedirectInner
        }

        [TestCase(CookieOrder.RedirectOuterCookieInner)]
        [TestCase(CookieOrder.CookieOuterRedirectInner)]
        public void Post307ToSameSiteHost_SendsLaxAndStrictCookies(CookieOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                jar.StoreFromSetCookieHeaders(new Uri("https://auth.example.com/"), new[]
                {
                    "auth_lax=1; Path=/; SameSite=Lax",
                    "auth_strict=2; Path=/; SameSite=Strict"
                });

                var hops = await RunChainAsync(order, jar, HttpStatusCode.TemporaryRedirect, new Dictionary<string, string>
                {
                    ["https://api.example.com/login"] = "https://auth.example.com/login"
                }, new UHttpRequest(HttpMethod.POST, new Uri("https://api.example.com/login"), body: new byte[] { 1 }));

                Assert.AreEqual(2, hops.Count);
                Assert.AreEqual("POST", hops[1].Method);
                Assert.AreEqual(false, hops[1].CrossSite, "api.example.com -> auth.example.com is same-site");
                Assert.AreEqual("auth_lax=1; auth_strict=2", hops[1].Cookie);
            });
        }

        [TestCase(CookieOrder.RedirectOuterCookieInner)]
        [TestCase(CookieOrder.CookieOuterRedirectInner)]
        public void SameSiteChain_AToBToB_StaysSameSite(CookieOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                jar.StoreFromSetCookieHeaders(new Uri("https://auth.example.com/"), new[]
                {
                    "auth_strict=1; Path=/; SameSite=Strict"
                });

                var hops = await RunChainAsync(order, jar, HttpStatusCode.Found, new Dictionary<string, string>
                {
                    ["https://api.example.com/start"] = "https://auth.example.com/step",
                    ["https://auth.example.com/step"] = "https://auth.example.com/final"
                }, new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.com/start")));

                Assert.AreEqual(3, hops.Count);
                Assert.AreEqual("auth_strict=1", hops[1].Cookie, "hop 1");
                Assert.AreEqual("auth_strict=1", hops[2].Cookie, "hop 2");
                Assert.AreEqual(false, hops[2].CrossSite);
            });
        }

        [TestCase(CookieOrder.RedirectOuterCookieInner)]
        [TestCase(CookieOrder.CookieOuterRedirectInner)]
        public void CrossSiteChain_AToBToB_StaysCrossSite(CookieOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                jar.StoreFromSetCookieHeaders(new Uri("https://login.other.org/"), new[]
                {
                    "other_strict=1; Domain=other.org; Path=/; SameSite=Strict",
                    "other_none=2; Domain=other.org; Path=/; SameSite=None; Secure"
                });

                var hops = await RunChainAsync(order, jar, HttpStatusCode.Found, new Dictionary<string, string>
                {
                    ["https://api.example.com/start"] = "https://login.other.org/step",
                    ["https://login.other.org/step"] = "https://www.other.org/final"
                }, new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.com/start")));

                Assert.AreEqual(3, hops.Count);
                Assert.AreEqual(true, hops[1].CrossSite);
                Assert.AreEqual(true, hops[2].CrossSite, "a same-site hop on the foreign site stays cross-site");
                Assert.AreEqual("other_none=2", hops[1].Cookie);
                Assert.AreEqual("other_none=2", hops[2].Cookie);
            });
        }

        [TestCase(CookieOrder.RedirectOuterCookieInner)]
        [TestCase(CookieOrder.CookieOuterRedirectInner)]
        public void ReturnToFirstSiteAfterForeignHop_StaysCrossSite(CookieOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                jar.StoreFromSetCookieHeaders(new Uri("https://auth.example.com/"), new[]
                {
                    "auth_strict=1; Path=/; SameSite=Strict"
                });

                var hops = await RunChainAsync(order, jar, HttpStatusCode.Found, new Dictionary<string, string>
                {
                    ["https://api.example.com/start"] = "https://other.org/bounce",
                    ["https://other.org/bounce"] = "https://auth.example.com/final"
                }, new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.com/start")));

                Assert.AreEqual(3, hops.Count);
                Assert.AreEqual(true, hops[2].CrossSite);
                Assert.IsNull(hops[2].Cookie, "the chain left the site: no Strict cookie on the way back");
            });
        }

        [TestCase("https://api.example.com/", "https://auth.example.com/x", true)]
        [TestCase("https://api.example.com/", "https://example.com:8443/", true)]
        [TestCase("https://example.com/", "http://example.com/", false)]
        [TestCase("https://a.example.co.uk/", "https://b.example.co.uk/", true)]
        [TestCase("https://a.co.uk/", "https://b.co.uk/", false)]
        [TestCase("https://127.0.0.1/", "https://127.0.0.1:8080/", true)]
        [TestCase("https://127.0.0.1/", "https://127.0.0.2/", false)]
        [TestCase("https://localhost/", "https://localhost:5001/", true)]
        [TestCase("https://example.com/", "https://example.org/", false)]
        public void IsSameSite_ComparesSchemeAndRegistrableDomain(string first, string second, bool expected)
        {
            Assert.AreEqual(expected, CookieJar.IsSameSite(new Uri(first), new Uri(second)));
            Assert.AreEqual(expected, CookieJar.IsSameSite(new Uri(second), new Uri(first)));
        }

        private sealed class Hop
        {
            public string Method;
            public string Cookie;
            public bool CrossSite;
        }

        private static async Task<List<Hop>> RunChainAsync(
            CookieOrder order,
            CookieJar jar,
            HttpStatusCode redirectStatus,
            Dictionary<string, string> redirects,
            UHttpRequest request)
        {
            var hops = new List<Hop>();
            var transport = new MockTransport((req, ctx, ct) =>
            {
                hops.Add(new Hop
                {
                    Method = req.Method.ToString(),
                    Cookie = req.Headers.Get("Cookie"),
                    CrossSite = req.Metadata != null &&
                                req.Metadata.TryGetValue(RequestMetadataKeys.IsCrossSiteRequest, out var raw) &&
                                raw is bool flag && flag
                });

                if (redirects.TryGetValue(req.Uri.AbsoluteUri, out var location))
                {
                    var headers = new HttpHeaders();
                    headers.Set("Location", location);
                    return Task.FromResult(new UHttpResponse(redirectStatus, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                }

                return Task.FromResult(new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
            });

            var cookie = new CookieInterceptor(jar);
            var redirect = new RedirectInterceptor();
            var interceptors = order == CookieOrder.RedirectOuterCookieInner
                ? new IHttpInterceptor[] { redirect, cookie }
                : new IHttpInterceptor[] { cookie, redirect };

            var pipeline = new TestInterceptorPipeline(interceptors, transport);
            using (request)
            using (var response = await pipeline.ExecuteAsync(request, new RequestContext(request)))
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

            return hops;
        }
    }
}
