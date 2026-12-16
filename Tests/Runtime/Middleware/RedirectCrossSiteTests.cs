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
    /// Regression tests for #802 (the cross-site flag stays set for the rest of a redirect chain,
    /// RFC 6265bis section 5.2) and #1166 (opt-in origin-bound custom credential headers are
    /// removed from, and not re-added as defaults to, cross-origin redirect hops in either
    /// interceptor order, RFC 9110 section 15.4).
    /// </summary>
    [TestFixture]
    public class RedirectCrossSiteTests
    {
        public enum CookieOrder
        {
            RedirectOuterCookieInner,
            CookieOuterRedirectInner
        }

        public enum DefaultsOrder
        {
            RedirectOuterDefaultsInner,
            DefaultsOuterRedirectInner
        }

        // ---- #802: sticky IsCrossSiteRequest -------------------------------------------------

        [Test]
        public void BuildRedirectRequest_CrossSiteFlag_IsStickyAcrossSameOriginHops()
        {
            using var start = new UHttpRequest(HttpMethod.GET, new Uri("https://a.test/start"));
            using var toB = RedirectInterceptor.BuildRedirectRequest(
                start, new Uri("https://b.test/step"), HttpStatusCode.Found, crossOrigin: true);
            using var toB2 = RedirectInterceptor.BuildRedirectRequest(
                toB, new Uri("https://b.test/final"), HttpStatusCode.Found, crossOrigin: false);
            using var sameSite = RedirectInterceptor.BuildRedirectRequest(
                start, new Uri("https://a.test/next"), HttpStatusCode.Found, crossOrigin: false);

            Assert.AreEqual(true, toB.Metadata[RequestMetadataKeys.IsCrossSiteRequest]);
            Assert.AreEqual(true, toB2.Metadata[RequestMetadataKeys.IsCrossSiteRequest],
                "a same-origin hop after a cross-site hop must stay cross-site");
            Assert.AreEqual(false, sameSite.Metadata[RequestMetadataKeys.IsCrossSiteRequest]);
        }

        [TestCase(CookieOrder.RedirectOuterCookieInner)]
        [TestCase(CookieOrder.CookieOuterRedirectInner)]
        public void CrossSiteThenSameOriginHop_DoesNotSendStrictCookies(CookieOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                jar.StoreFromSetCookieHeaders(new Uri("https://b.test/"), new[]
                {
                    "b_strict=1; Path=/; SameSite=Strict",
                    "b_lax=2; Path=/; SameSite=Lax"
                });

                // A -> B -> B': the chain left site A, so B' is still a cross-site request.
                var cookies = await RunCookieChainAsync(order, jar, new Dictionary<string, string>
                {
                    ["https://a.test/start"] = "https://b.test/step",
                    ["https://b.test/step"] = "https://b.test/final"
                }, new UHttpRequest(HttpMethod.GET, new Uri("https://a.test/start")));

                Assert.AreEqual(3, cookies.Count);
                Assert.IsNull(cookies[0]);
                Assert.AreEqual("b_lax=2", cookies[1], "hop to B");
                Assert.AreEqual("b_lax=2", cookies[2], "same-origin hop B -> B' after a cross-site hop");
            });
        }

        [TestCase(CookieOrder.RedirectOuterCookieInner)]
        [TestCase(CookieOrder.CookieOuterRedirectInner)]
        public void CallerSuppliedCrossSite_SurvivesSameOriginRedirect(CookieOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                jar.StoreFromSetCookieHeaders(new Uri("https://a.test/"), new[]
                {
                    "a_strict=1; Path=/; SameSite=Strict"
                });

                var request = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("https://a.test/start"),
                    metadata: new Dictionary<string, object> { [RequestMetadataKeys.IsCrossSiteRequest] = true });

                var cookies = await RunCookieChainAsync(order, jar, new Dictionary<string, string>
                {
                    ["https://a.test/start"] = "https://a.test/final"
                }, request);

                Assert.AreEqual(2, cookies.Count);
                Assert.IsNull(cookies[0]);
                Assert.IsNull(cookies[1], "a same-origin redirect must not reset the caller's cross-site flag");
            });
        }

        // ---- #1166: opt-in origin-bound headers ----------------------------------------------

        [TestCase(DefaultsOrder.RedirectOuterDefaultsInner)]
        [TestCase(DefaultsOrder.DefaultsOuterRedirectInner)]
        public void ConstructorList_CrossOriginHops_NeverCarryNamedHeaders(DefaultsOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://origin.test/start"));
                request.WithHeader("X-Auth-Token", "token-1");

                // Lower-case names: matching is case-insensitive.
                var redirect = new RedirectInterceptor(new[] { "x-api-key", "x-auth-token" });
                var hops = await RunHeaderChainAsync(order, redirect, CrossOriginChain(), request);

                AssertCrossOriginChainStripped(hops);
            });
        }

        [TestCase(DefaultsOrder.RedirectOuterDefaultsInner)]
        [TestCase(DefaultsOrder.DefaultsOuterRedirectInner)]
        public void MetadataList_CrossOriginHops_NeverCarryNamedHeaders(DefaultsOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://origin.test/start"));
                request.WithHeader("X-Auth-Token", "token-1");
                request.WithMetadata(RequestMetadataKeys.CrossOriginStrippedHeaders, new[] { "X-API-KEY", "X-Auth-Token" });

                var hops = await RunHeaderChainAsync(order, new RedirectInterceptor(), CrossOriginChain(), request);

                AssertCrossOriginChainStripped(hops);
            });
        }

        [TestCase(DefaultsOrder.RedirectOuterDefaultsInner)]
        [TestCase(DefaultsOrder.DefaultsOuterRedirectInner)]
        public void MetadataSingleString_CrossOriginHops_NeverCarryNamedHeader(DefaultsOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://origin.test/start"));
                request.WithHeader("X-Auth-Token", "token-1");
                // One name as a plain string (string is IEnumerable<char>, not IEnumerable<string>).
                request.WithMetadata(RequestMetadataKeys.CrossOriginStrippedHeaders, " x-api-key ");

                var hops = await RunHeaderChainAsync(order, new RedirectInterceptor(), CrossOriginChain(), request);

                Assert.AreEqual(3, hops.Count);
                Assert.AreEqual("key-1", hops[0].ApiKey);
                for (int i = 1; i < hops.Count; i++)
                {
                    Assert.IsNull(hops[i].ApiKey, "X-Api-Key leaked to another origin on hop " + i);
                    Assert.IsNull(hops[i].Authorization, "hop " + i);
                    Assert.AreEqual("token-1", hops[i].AuthToken, "unlisted custom header still follows on hop " + i);
                    Assert.AreEqual("application/json", hops[i].Accept, "non-credential default on hop " + i);
                }
            });
        }

        [Test]
        public void MetadataSingleString_IsReadAsOneName()
        {
            var single = new Dictionary<string, object> { [RequestMetadataKeys.CrossOriginStrippedHeaders] = " X-Api-Key " };
            var blank = new Dictionary<string, object> { [RequestMetadataKeys.CrossOriginStrippedHeaders] = "  " };

            CollectionAssert.AreEqual(new[] { "X-Api-Key" }, RedirectInterceptor.ResolveCrossOriginStrippedHeaders(single, null));
            Assert.IsNull(RedirectInterceptor.ResolveCrossOriginStrippedHeaders(blank, null));
            Assert.IsTrue(RedirectInterceptor.IsListedCrossOriginStrippedHeader(single, "x-api-key"));
            Assert.IsFalse(RedirectInterceptor.IsListedCrossOriginStrippedHeader(single, "X-Api"));
            Assert.IsFalse(RedirectInterceptor.IsListedCrossOriginStrippedHeader(blank, ""));
        }

        [TestCase(DefaultsOrder.RedirectOuterDefaultsInner)]
        [TestCase(DefaultsOrder.DefaultsOuterRedirectInner)]
        public void SameOriginRedirect_KeepsNamedHeaders(DefaultsOrder order)
        {
            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://origin.test/start"));
                request.WithHeader("X-Auth-Token", "token-1");

                var redirect = new RedirectInterceptor(new[] { "X-Api-Key", "X-Auth-Token" });
                var hops = await RunHeaderChainAsync(order, redirect, new Dictionary<string, string>
                {
                    ["https://origin.test/start"] = "https://origin.test/final"
                }, request);

                Assert.AreEqual(2, hops.Count);
                for (int i = 0; i < hops.Count; i++)
                {
                    Assert.AreEqual("key-1", hops[i].ApiKey, "hop " + i);
                    Assert.AreEqual("token-1", hops[i].AuthToken, "hop " + i);
                }
            });
        }

        [TestCase(DefaultsOrder.RedirectOuterDefaultsInner)]
        [TestCase(DefaultsOrder.DefaultsOuterRedirectInner)]
        public void WithoutList_CustomHeadersFollowCrossOriginRedirects(DefaultsOrder order)
        {
            // Defaults unchanged when the option is not used: only the built-in three are origin-bound.
            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://origin.test/start"));
                request.WithHeader("X-Auth-Token", "token-1");

                var hops = await RunHeaderChainAsync(order, new RedirectInterceptor(), CrossOriginChain(), request);

                Assert.AreEqual(3, hops.Count);
                for (int i = 0; i < hops.Count; i++)
                {
                    Assert.AreEqual("key-1", hops[i].ApiKey, "hop " + i);
                    Assert.AreEqual("token-1", hops[i].AuthToken, "hop " + i);
                }

                Assert.IsNull(hops[1].Authorization);
                Assert.IsFalse(hops[1].HasStrippedHeadersMetadata);
            });
        }

        [Test]
        public void Constructor_RejectsNullListAndBlankNames()
        {
            Assert.Throws<ArgumentNullException>(() => new RedirectInterceptor((IEnumerable<string>)null));
            Assert.Throws<ArgumentException>(() => new RedirectInterceptor(new[] { "X-Api-Key", " " }));
            Assert.Throws<ArgumentException>(() => new RedirectInterceptor(new string[] { null }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RedirectInterceptor(new[] { "X-Api-Key" }, defaultMaxRedirects: -1));
        }

        private static Dictionary<string, string> CrossOriginChain()
        {
            // A -> B -> B': the B' hop is same-origin with B but the chain is still away from A.
            return new Dictionary<string, string>
            {
                ["https://origin.test/start"] = "https://other.test/step",
                ["https://other.test/step"] = "https://other.test/final"
            };
        }

        private static void AssertCrossOriginChainStripped(List<Hop> hops)
        {
            Assert.AreEqual(3, hops.Count);
            Assert.AreEqual("key-1", hops[0].ApiKey);
            Assert.AreEqual("token-1", hops[0].AuthToken);
            Assert.AreEqual("Bearer secret", hops[0].Authorization);

            for (int i = 1; i < hops.Count; i++)
            {
                Assert.IsNull(hops[i].ApiKey, "X-Api-Key leaked to another origin on hop " + i);
                Assert.IsNull(hops[i].AuthToken, "X-Auth-Token leaked to another origin on hop " + i);
                Assert.IsNull(hops[i].Authorization, "hop " + i);
                Assert.AreEqual("application/json", hops[i].Accept, "non-credential default on hop " + i);
            }
        }

        private sealed class Hop
        {
            public string ApiKey;
            public string AuthToken;
            public string Authorization;
            public string Accept;
            public bool HasStrippedHeadersMetadata;
        }

        private static async Task<List<Hop>> RunHeaderChainAsync(
            DefaultsOrder order,
            RedirectInterceptor redirect,
            Dictionary<string, string> redirects,
            UHttpRequest request)
        {
            var hops = new List<Hop>();
            var transport = new MockTransport((req, ctx, ct) =>
            {
                hops.Add(new Hop
                {
                    ApiKey = req.Headers.Get("X-Api-Key"),
                    AuthToken = req.Headers.Get("X-Auth-Token"),
                    Authorization = req.Headers.Get("Authorization"),
                    Accept = req.Headers.Get("Accept"),
                    HasStrippedHeadersMetadata = req.Metadata.ContainsKey(RequestMetadataKeys.CrossOriginStrippedHeaders)
                });

                return Task.FromResult(Respond(req, ctx, redirects.TryGetValue(req.Uri.AbsoluteUri, out var location) ? location : null));
            });

            var defaultHeaders = new HttpHeaders();
            defaultHeaders.Set("Authorization", "Bearer secret");
            defaultHeaders.Set("X-Api-Key", "key-1");
            defaultHeaders.Set("Accept", "application/json");
            var defaults = new DefaultHeadersInterceptor(defaultHeaders);

            var interceptors = order == DefaultsOrder.RedirectOuterDefaultsInner
                ? new IHttpInterceptor[] { redirect, defaults }
                : new IHttpInterceptor[] { defaults, redirect };

            var pipeline = new TestInterceptorPipeline(interceptors, transport);
            using (var response = await pipeline.ExecuteAsync(request, new RequestContext(request)))
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

            return hops;
        }

        private static async Task<List<string>> RunCookieChainAsync(
            CookieOrder order,
            CookieJar jar,
            Dictionary<string, string> redirects,
            UHttpRequest request)
        {
            var cookies = new List<string>();
            var transport = new MockTransport((req, ctx, ct) =>
            {
                cookies.Add(req.Headers.Get("Cookie"));
                return Task.FromResult(Respond(req, ctx, redirects.TryGetValue(req.Uri.AbsoluteUri, out var location) ? location : null));
            });

            var cookie = new CookieInterceptor(jar);
            var redirect = new RedirectInterceptor();
            var interceptors = order == CookieOrder.RedirectOuterCookieInner
                ? new IHttpInterceptor[] { redirect, cookie }
                : new IHttpInterceptor[] { cookie, redirect };

            var pipeline = new TestInterceptorPipeline(interceptors, transport);
            using (var response = await pipeline.ExecuteAsync(request, new RequestContext(request)))
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

            return cookies;
        }

        private static UHttpResponse Respond(UHttpRequest req, RequestContext ctx, string location)
        {
            if (location == null)
                return new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req);

            var headers = new HttpHeaders();
            headers.Set("Location", location);
            return new UHttpResponse(HttpStatusCode.Found, headers, Array.Empty<byte>(), ctx.Elapsed, req);
        }
    }
}
