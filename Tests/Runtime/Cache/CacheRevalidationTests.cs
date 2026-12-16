using System;
using System.Collections.Generic;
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
    /// <summary>
    /// What a validation answer does to the stored entry: non-replacing statuses keep it (#461), a 304 merges only
    /// into the entry its ETag selects (#485) and only when the merged response is still storable (#487).
    /// </summary>
    [TestFixture]
    public class CacheRevalidationTests
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

        private const string StoredETag = "\"v1\"";

        /// <summary>Call 1 primes the cache; every later call is answered by <see cref="Respond"/>.</summary>
        private sealed class Origin
        {
            private int _calls;
            private readonly object _lock = new object();
            private readonly List<string> _ifNoneMatch = new List<string>();

            public string PrimeCacheControl = "no-cache";

            public Func<int, UHttpRequest, (int Status, HttpHeaders Headers, string Body)> Respond;

            public int Calls => Volatile.Read(ref _calls);

            public string IfNoneMatchOf(int call)
            {
                lock (_lock)
                {
                    return _ifNoneMatch[call - 1];
                }
            }

            public Task<UHttpResponse> HandleAsync(UHttpRequest request, RequestContext context)
            {
                var call = Interlocked.Increment(ref _calls);
                lock (_lock)
                {
                    _ifNoneMatch.Add(request.Headers.Get("If-None-Match"));
                }

                int status;
                HttpHeaders headers;
                string body;
                if (call == 1)
                {
                    status = 200;
                    headers = new HttpHeaders();
                    headers.Set("Cache-Control", PrimeCacheControl);
                    headers.Set("ETag", StoredETag);
                    body = "stored";
                }
                else
                {
                    (status, headers, body) = Respond(call, request);
                }

                return Task.FromResult(new UHttpResponse(
                    (HttpStatusCode)status,
                    headers,
                    Encoding.UTF8.GetBytes(body ?? string.Empty),
                    context.Elapsed,
                    request));
            }
        }

        private static HttpHeaders Headers(params string[] nameValues)
        {
            var headers = new HttpHeaders();
            for (int i = 0; i + 1 < nameValues.Length; i += 2)
                headers.Set(nameValues[i], nameValues[i + 1]);
            return headers;
        }

        private static (CacheInterceptor Cache, MemoryCacheStorage Storage, TestInterceptorPipeline Pipeline) Create(
            Origin origin,
            CachePolicy policy = null)
        {
            var storage = new MemoryCacheStorage();
            policy = policy ?? new CachePolicy();
            policy.Storage = storage;
            var cache = new CacheInterceptor(policy);
            var transport = new MockTransport((req, ctx, ct) => origin.HandleAsync(req, ctx));
            return (cache, storage, new TestInterceptorPipeline(new[] { cache }, transport));
        }

        private static UHttpRequest Get(string path, params string[] nameValues)
        {
            return new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/" + path), Headers(nameValues));
        }

        private static async Task<UHttpResponse> SendAsync(TestInterceptorPipeline pipeline, UHttpRequest request)
        {
            return await pipeline.ExecuteAsync(request, new RequestContext(request)).ConfigureAwait(false);
        }

        // The primed response is stored by the queued tee; wait until it is visible before validating it.
        private static async Task PrimeAsync(TestInterceptorPipeline pipeline, MemoryCacheStorage storage, UHttpRequest request)
        {
            await SendAsync(pipeline, request).ConfigureAwait(false);
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (await storage.GetCountAsync().ConfigureAwait(false) != 1)
            {
                if (DateTime.UtcNow >= deadline)
                    Assert.Fail("The primed response was not stored.");
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string message)
        {
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    Assert.Fail(message);
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        // #461: a transient or unrelated answer to validation is forwarded and the stored entry stays.
        [TestCase(500)]
        [TestCase(503)]
        [TestCase(429)]
        [TestCase(408)]
        [TestCase(403)]
        [TestCase(301)]
        public void Revalidation_NonReplacingStatus_ForwardsResponseAndKeepsEntry(int status)
        {
            Task.Run(async () =>
            {
                var origin = new Origin
                {
                    Respond = (call, req) => call == 2
                        ? (status, Headers("Cache-Control", "max-age=60", "Location", "https://example.test/moved"), "error")
                        : (304, Headers("ETag", StoredETag), string.Empty)
                };
                var (cache, storage, pipeline) = Create(origin);
                var request = Get("kept");

                await PrimeAsync(pipeline, storage, request);
                var answered = await SendAsync(pipeline, request);

                Assert.AreEqual(status, (int)answered.StatusCode, "The validation answer is forwarded.");
                Assert.AreEqual("error", answered.GetBodyAsString());
                Assert.IsNull(answered.Headers.Get("X-Cache"));
                Assert.AreEqual(1, await storage.GetCountAsync(), "The stored entry is kept.");

                var revalidated = await SendAsync(pipeline, request);
                Assert.AreEqual(3, origin.Calls);
                Assert.AreEqual(StoredETag, origin.IfNoneMatchOf(3), "The kept entry is validated again.");
                Assert.AreEqual("REVALIDATED", revalidated.Headers.Get("X-Cache"));
                Assert.AreEqual("stored", revalidated.GetBodyAsString());
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        // #461: a full successful response or a "gone" status still removes the stored entry.
        [TestCase(200)]
        [TestCase(404)]
        [TestCase(410)]
        public void Revalidation_ReplacingStatus_RemovesEntry(int status)
        {
            Task.Run(async () =>
            {
                var origin = new Origin
                {
                    Respond = (call, req) => (status, Headers("Cache-Control", "no-store"), "replacement")
                };
                var (cache, storage, pipeline) = Create(origin);
                var request = Get("removed");

                await PrimeAsync(pipeline, storage, request);
                var answered = await SendAsync(pipeline, request);

                Assert.AreEqual(status, (int)answered.StatusCode);
                Assert.AreEqual("replacement", answered.GetBodyAsString());
                await WaitUntilAsync(() => cache.PendingMutationCount == 0, "Storage mutations did not drain.");
                Assert.AreEqual(0, await storage.GetCountAsync(), "The stored entry is removed.");
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        // #461 (RFC 5861 section 3): a failing background revalidation leaves the stale entry for later requests.
        [Test]
        public void StaleWhileRevalidate_BackgroundRevalidation503_KeepsEntry()
        {
            Task.Run(async () =>
            {
                var origin = new Origin
                {
                    PrimeCacheControl = "max-age=60, stale-while-revalidate=600",
                    Respond = (call, req) => (503, Headers("Retry-After", "1"), "unavailable")
                };
                var (cache, storage, pipeline) = Create(origin);
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                cache.UtcNowProvider = () => now;
                var request = Get("swr");

                await PrimeAsync(pipeline, storage, request);
                now = now.AddMinutes(2);

                var stale = await SendAsync(pipeline, request);
                Assert.AreEqual("STALE", stale.Headers.Get("X-Cache"));
                await WaitUntilAsync(
                    () => origin.Calls == 2 && cache.BackgroundRevalidationCount == 0 && cache.PendingMutationCount == 0,
                    "The background revalidation did not finish.");

                Assert.AreEqual(1, await storage.GetCountAsync(), "A failed background revalidation keeps the entry.");
                var later = await SendAsync(pipeline, request);
                Assert.AreEqual("STALE", later.Headers.Get("X-Cache"));
                Assert.AreEqual("stored", later.GetBodyAsString());
                await WaitUntilAsync(() => cache.BackgroundRevalidationCount == 0, "The second revalidation did not finish.");
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        // #485: a 304 naming another representation updates nothing; the resource is refetched unconditionally.
        [Test]
        public void NotModified_WithMismatchedETag_DropsEntryAndRefetchesUnconditionally()
        {
            Task.Run(async () =>
            {
                var origin = new Origin
                {
                    Respond = (call, req) => call == 2
                        ? (304, Headers("ETag", "\"v2\"", "Cache-Control", "max-age=60"), string.Empty)
                        : (200, Headers("ETag", "\"v2\"", "Cache-Control", "no-cache"), "fresh")
                };
                var (cache, storage, pipeline) = Create(origin);
                var request = Get("mismatch");

                await PrimeAsync(pipeline, storage, request);
                var answered = await SendAsync(pipeline, request);

                Assert.AreEqual(3, origin.Calls, "The mismatched 304 is followed by one refetch.");
                Assert.AreEqual(StoredETag, origin.IfNoneMatchOf(2));
                Assert.IsNull(origin.IfNoneMatchOf(3), "The refetch carries no cache validator.");
                Assert.AreEqual(HttpStatusCode.OK, answered.StatusCode);
                Assert.AreEqual("fresh", answered.GetBodyAsString());
                Assert.AreNotEqual("REVALIDATED", answered.Headers.Get("X-Cache"));

                await WaitUntilAsync(() => cache.PendingMutationCount == 0, "Storage mutations did not drain.");
                Assert.AreEqual(1, await storage.GetCountAsync(), "Only the refetched response is stored.");
                var next = await SendAsync(pipeline, request);
                Assert.AreEqual("\"v2\"", origin.IfNoneMatchOf(4), "The refetched response replaced the entry.");
                Assert.AreEqual("fresh", next.GetBodyAsString());
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        // #485: a matching (weak comparison) or absent ETag merges as before.
        [TestCase("W/\"v1\"")]
        [TestCase("\"v1\"")]
        [TestCase(null)]
        public void NotModified_WithMatchingOrAbsentETag_Merges(string notModifiedETag)
        {
            Task.Run(async () =>
            {
                var origin = new Origin
                {
                    Respond = (call, req) =>
                    {
                        var headers = Headers("Cache-Control", "max-age=60");
                        if (notModifiedETag != null)
                            headers.Set("ETag", notModifiedETag);
                        return (304, headers, string.Empty);
                    }
                };
                var (cache, storage, pipeline) = Create(origin);
                var request = Get("match");

                await PrimeAsync(pipeline, storage, request);
                var revalidated = await SendAsync(pipeline, request);
                var hit = await SendAsync(pipeline, request);

                Assert.AreEqual(2, origin.Calls);
                Assert.AreEqual("REVALIDATED", revalidated.Headers.Get("X-Cache"));
                Assert.AreEqual("stored", revalidated.GetBodyAsString());
                Assert.AreEqual("HIT", hit.Headers.Get("X-Cache"), "The 304's max-age was merged into the entry.");
                Assert.AreEqual(1, await storage.GetCountAsync());
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [TestCase("W/\"a\"", "\"a\"", true)]
        [TestCase("W/\"a\"", "W/\"a\"", true)]
        [TestCase(" \"a\" ", "\"a\"", true)]
        [TestCase("\"a\"", "\"b\"", false)]
        [TestCase("W/\"a\"", "W/\"b\"", false)]
        [TestCase("\"a\"", "\"A\"", false)]
        public void WeakETagEquals_ComparesOpaqueTags(string left, string right, bool expected)
        {
            Assert.AreEqual(expected, CacheInterceptor.WeakETagEquals(left, right));
            Assert.AreEqual(expected, CacheInterceptor.WeakETagEquals(right, left));
        }

        // #487: the storage rules of a full response also apply to the stored response freshened by a 304.
        [TestCase("no-store, max-age=60", null, true, false)]
        [TestCase("max-age=60", "no-store", true, false)]
        [TestCase("private, max-age=60", null, false, false)]
        [TestCase("max-age=60", null, true, true)]
        public void NotModified_FailingStorageRules_ServesStoredBodyAndRemovesEntry(
            string notModifiedCacheControl,
            string requestCacheControl,
            bool allowPrivate,
            bool authorized)
        {
            Task.Run(async () =>
            {
                var origin = new Origin
                {
                    Respond = (call, req) =>
                        (304, Headers("ETag", StoredETag, "Cache-Control", notModifiedCacheControl), string.Empty)
                };
                var (cache, storage, pipeline) = Create(origin, new CachePolicy { AllowPrivateResponses = allowPrivate });

                await PrimeAsync(pipeline, storage, Get("storability"));

                var revalidating = Get("storability");
                if (requestCacheControl != null)
                    revalidating.Headers.Set("Cache-Control", requestCacheControl);
                if (authorized)
                    revalidating.Headers.Set("Authorization", "Bearer token");
                var answered = await SendAsync(pipeline, revalidating);

                Assert.AreEqual(2, origin.Calls);
                Assert.AreEqual(HttpStatusCode.OK, answered.StatusCode);
                Assert.AreEqual("REVALIDATED", answered.Headers.Get("X-Cache"));
                Assert.AreEqual("stored", answered.GetBodyAsString(), "The stored body answers this request.");
                Assert.AreEqual(0, await storage.GetCountAsync(), "The unstorable merged response is removed.");
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        // #487 with #495: the storage rules see the conditional request as it left the pipeline, so an Authorization
        // header added by an interceptor inside the cache keeps the freshened response out of storage.
        [Test]
        public void NotModified_AuthorizationAddedInsideCache_RemovesEntry()
        {
            Task.Run(async () =>
            {
                var origin = new Origin
                {
                    Respond = (call, req) =>
                    {
                        Assert.AreEqual("Bearer token", req.Headers.Get("Authorization"));
                        return (304, Headers("ETag", StoredETag, "Cache-Control", "max-age=60"), string.Empty);
                    }
                };
                var storage = new MemoryCacheStorage();
                var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                var transport = new MockTransport((req, ctx, ct) => origin.HandleAsync(req, ctx));
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[] { cache, new AuthorizeConditionalRequests() },
                    transport);
                var request = Get("effective");

                await PrimeAsync(pipeline, storage, request);
                var answered = await SendAsync(pipeline, request);

                Assert.AreEqual("REVALIDATED", answered.Headers.Get("X-Cache"));
                Assert.AreEqual("stored", answered.GetBodyAsString());
                Assert.AreEqual(0, await storage.GetCountAsync(), "The response to an authorized request is not stored.");
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        /// <summary>Adds Authorization to conditional requests only, so the unconditional prime is still stored.</summary>
        private sealed class AuthorizeConditionalRequests : IHttpInterceptor
        {
            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    if (!request.Headers.Contains("If-None-Match"))
                        return next(request, handler, context, cancellationToken);

                    var copy = request.CopyWithSharedContent();
                    copy.Headers.Set("Authorization", "Bearer token");
                    context.UpdateRequest(copy);
                    return next(copy, handler, context, cancellationToken);
                };
            }
        }
    }
}
