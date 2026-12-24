using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    // #1543: the opt-in Cache-Status member (RFC 9211): off by default, one member per response, always after the
    // members of the caches closer to the origin, and never stored.
    [TestFixture]
    public class CacheStatusFieldTests
    {
        private const string UpstreamMember = "\"CDN Company Here\"; hit; ttl=545";

        private static CachePolicy OptedIn()
        {
            return new CachePolicy { Storage = new MemoryCacheStorage(), AddCacheStatusHeader = true };
        }

        private static async Task<string> StatusOfAsync(
            ClockedCacheFixture fixture,
            string path = "/resource",
            params string[] requestFields)
        {
            var (response, _) = await fixture.SendAsync(path, requestFields);
            using (response)
                return response.Headers.GetCombined("Cache-Status");
        }

        [Test]
        public void DefaultPolicy_AddsNoMemberAndKeepsXCache()
        {
            AssertAsync.Run(async () =>
            {
                Assert.IsFalse(new CachePolicy().AddCacheStatusHeader);
                var fixture = new ClockedCacheFixture(
                    new CachePolicy { Storage = new MemoryCacheStorage() },
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));
                Assert.IsNull(await StatusOfAsync(fixture), "network response");

                var (hit, _) = await fixture.SendAsync();
                using (hit)
                {
                    Assert.AreEqual(1, fixture.OriginCalls);
                    Assert.IsFalse(hit.Headers.Contains("Cache-Status"));
                    Assert.AreEqual("HIT", hit.Headers.Get("X-Cache"));
                }

                fixture.Cache.Dispose();
            });
        }

        [Test]
        public void MissThenHits_AppendOneMemberAfterTheUpstreamOne()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new ClockedCacheFixture(
                    OptedIn(),
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60", "Cache-Status", UpstreamMember));

                Assert.AreEqual(UpstreamMember + ", TurboHTTP; fwd=miss", await StatusOfAsync(fixture));

                fixture.AdvanceMonotonic(TimeSpan.FromSeconds(10.5));
                Assert.AreEqual(UpstreamMember + ", TurboHTTP; hit; ttl=49", await StatusOfAsync(fixture));
                Assert.AreEqual(
                    UpstreamMember + ", TurboHTTP; hit; ttl=49",
                    await StatusOfAsync(fixture),
                    "neither the miss's nor the first hit's member is stored");
                Assert.AreEqual(1, fixture.OriginCalls);

                fixture.Cache.Dispose();
            });
        }

        [Test]
        public void XCacheTurnedOff_MemberStaysOn()
        {
            AssertAsync.Run(async () =>
            {
                var policy = OptedIn();
                policy.AddXCacheHeader = false;
                var fixture = new ClockedCacheFixture(
                    policy,
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));
                (await fixture.SendAsync()).Response.Dispose();

                var (response, _) = await fixture.SendAsync();
                using (response)
                {
                    Assert.IsFalse(response.Headers.Contains("X-Cache"));
                    Assert.AreEqual("TurboHTTP; hit; ttl=60", response.Headers.Get("Cache-Status"));
                }

                fixture.Cache.Dispose();
            });
        }

        // RFC 9211 section 2.1: a stale response used without going forward is a hit; its ttl is negative.
        [Test]
        public void StaleServedForMaxStale_IsHitWithNegativeTtl()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new ClockedCacheFixture(
                    OptedIn(),
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));
                (await fixture.SendAsync()).Response.Dispose();

                fixture.AdvanceMonotonic(TimeSpan.FromSeconds(60.5));
                Assert.AreEqual(
                    "TurboHTTP; hit; ttl=-1",
                    await StatusOfAsync(fixture, "/resource", "Cache-Control", "max-stale"));
                Assert.AreEqual(1, fixture.OriginCalls);

                fixture.Cache.Dispose();
            });
        }

        [Test]
        public void StaleWhileRevalidate_IsHitWithNegativeTtl()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new ClockedCacheFixture(
                    OptedIn(),
                    () => ClockedCacheFixture.Fields(
                        "Cache-Control", "max-age=60, stale-while-revalidate=600",
                        "ETag", "\"v1\""));
                (await fixture.SendAsync()).Response.Dispose();

                fixture.AdvanceMonotonic(TimeSpan.FromSeconds(70));
                Assert.AreEqual("TurboHTTP; hit; ttl=-10", await StatusOfAsync(fixture));

                fixture.Cache.Dispose();
            });
        }

        // RFC 9211 section 2.2: the stored response was stale, or fresh but refused by the request.
        [TestCase(70, null, "stale")]
        [TestCase(70, "no-cache", "stale")]
        [TestCase(10, "no-cache", "request")]
        [TestCase(10, "max-age=5", "request")]
        public void StoredResponseNotUsed_NamesTheReason(int ageSeconds, string requestCacheControl, string reason)
        {
            AssertAsync.Run(async () =>
            {
                foreach (var validator in new[] { null, "\"v1\"" })
                {
                    var fixture = new ClockedCacheFixture(
                        OptedIn(),
                        () => validator == null
                            ? ClockedCacheFixture.Fields("Cache-Control", "max-age=60")
                            : ClockedCacheFixture.Fields("Cache-Control", "max-age=60", "ETag", validator));
                    (await fixture.SendAsync()).Response.Dispose();

                    fixture.AdvanceMonotonic(TimeSpan.FromSeconds(ageSeconds));
                    var status = requestCacheControl == null
                        ? await StatusOfAsync(fixture)
                        : await StatusOfAsync(fixture, "/resource", "Cache-Control", requestCacheControl);
                    Assert.AreEqual("TurboHTTP; fwd=" + reason, status, "validator: " + validator);
                    Assert.AreEqual(2, fixture.OriginCalls);

                    fixture.Cache.Dispose();
                }
            });
        }

        [TestCase(true, "bytes=0-1")]
        [TestCase(false, null)]
        public void RequestTheCacheDoesNotHandle_IsBypass(bool enableCache, string range)
        {
            AssertAsync.Run(async () =>
            {
                var policy = OptedIn();
                policy.EnableCache = enableCache;
                var fixture = new ClockedCacheFixture(
                    policy,
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));

                var status = range == null
                    ? await StatusOfAsync(fixture)
                    : await StatusOfAsync(fixture, "/resource", "Range", range);
                Assert.AreEqual("TurboHTTP; fwd=bypass", status);

                fixture.Cache.Dispose();
            });
        }

        // RFC 9211 section 2: a locally generated response that is not based on a stored one gets no member.
        [Test]
        public void OnlyIfCachedGatewayTimeout_GetsNoMember()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new ClockedCacheFixture(
                    OptedIn(),
                    () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));

                var (response, _) = await fixture.SendAsync("/absent", "Cache-Control", "only-if-cached");
                using (response)
                {
                    Assert.AreEqual(504, (int)response.StatusCode);
                    Assert.IsFalse(response.Headers.Contains("Cache-Status"));
                }

                fixture.Cache.Dispose();
            });
        }

        [TestCase(true, true, "method")]
        [TestCase(true, false, "method")]
        [TestCase(false, true, "bypass")]
        public void UnsafeMethod_NamesTheReason(bool enableCache, bool invalidate, string reason)
        {
            AssertAsync.Run(async () =>
            {
                var policy = OptedIn();
                policy.EnableCache = enableCache;
                policy.InvalidateOnUnsafeMethods = invalidate;
                using (var cache = new CacheInterceptor(policy))
                using (var response = await SendAsync(cache, HttpMethod.POST, request => Respond(request, 200)))
                    Assert.AreEqual("TurboHTTP; fwd=" + reason, response.Headers.Get("Cache-Status"));
            });
        }

        [TestCase(304, "TurboHTTP; fwd=stale; fwd-status=304")]
        [TestCase(503, "TurboHTTP; fwd=stale")]
        public void Validation_ReportsStaleAndANotModifiedStatus(int validationStatus, string expected)
        {
            AssertAsync.Run(async () =>
            {
                using (var cache = new CacheInterceptor(OptedIn()))
                {
                    var calls = 0;
                    Func<UHttpRequest, UHttpResponse> origin = request =>
                        Interlocked.Increment(ref calls) == 1
                            ? Respond(request, 200, "Cache-Control", "no-cache", "ETag", "\"v1\"", "Cache-Status", "Old; hit")
                            : Respond(request, validationStatus, "ETag", "\"v1\"", "Cache-Status", "New; fwd=miss");
                    (await SendAsync(cache, HttpMethod.GET, origin)).Dispose();
                    await DrainAsync(cache);

                    // Twice: the member of the first answer is not merged into the stored response.
                    for (int i = 0; i < 2; i++)
                    {
                        using (var response = await SendAsync(cache, HttpMethod.GET, origin))
                        {
                            Assert.AreEqual(validationStatus == 304 ? 200 : validationStatus, (int)response.StatusCode);
                            Assert.AreEqual("New; fwd=miss, " + expected, response.Headers.GetCombined("Cache-Status"));
                        }

                        await DrainAsync(cache);
                    }
                }
            });
        }

        // The producer of the response may keep its header collection: the member goes into a copy.
        [Test]
        public void ForwardedResponse_HeadersOfTheProducerAreNotChanged()
        {
            AssertAsync.Run(async () =>
            {
                using (var cache = new CacheInterceptor(OptedIn()))
                {
                    var headers = ClockedCacheFixture.Fields("Cache-Control", "no-store");
                    var handler = new HeaderCapture();
                    var dispatch = cache.Wrap(async (request, inner, context, cancellationToken) =>
                    {
                        inner.OnRequestStart(request, context);
                        await inner.OnResponseStartAsync(200, headers, new MockResponseBodySource(Array.Empty<byte>()), context);
                    });
                    using (var request = new UHttpRequest(HttpMethod.GET, new Uri("https://cache.test/shared")))
                        await dispatch(request, handler, new RequestContext(request), CancellationToken.None);

                    Assert.AreEqual("TurboHTTP; fwd=miss", handler.Headers.GetCombined("Cache-Status"));
                    Assert.IsFalse(headers.Contains("Cache-Status"));
                }
            });
        }

        private static UHttpResponse Respond(UHttpRequest request, int status, params string[] fields)
        {
            return new UHttpResponse(
                (HttpStatusCode)status,
                ClockedCacheFixture.Fields(fields),
                status == 304 ? Array.Empty<byte>() : Encoding.UTF8.GetBytes("body"),
                TimeSpan.Zero,
                request);
        }

        private static async Task<UHttpResponse> SendAsync(
            CacheInterceptor cache,
            HttpMethod method,
            Func<UHttpRequest, UHttpResponse> origin)
        {
            var transport = new MockTransport((request, context, cancellationToken) => Task.FromResult(origin(request)));
            var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { cache }, transport);
            var sent = new UHttpRequest(method, new Uri("https://cache.test/resource"));
            return await pipeline.ExecuteAsync(sent, new RequestContext(sent)).ConfigureAwait(false);
        }

        private static async Task DrainAsync(CacheInterceptor cache)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (cache.PendingMutationCount != 0)
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail("Cache storage mutations did not drain.");
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        private sealed class HeaderCapture : IHttpHandler
        {
            internal HttpHeaders Headers { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Headers = headers;
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail(error.ToString());
            }
        }
    }
}
