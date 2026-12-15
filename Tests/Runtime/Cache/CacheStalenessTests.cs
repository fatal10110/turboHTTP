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
    /// must-revalidate versus no-cache (#482) and stale-while-revalidate background de-duplication (#475).
    /// </summary>
    [TestFixture]
    public class CacheStalenessTests
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);
        private static readonly DateTime Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private sealed class ManualClock
        {
            private long _ticks = Start.Ticks;

            public DateTime Read() => new DateTime(Interlocked.Read(ref _ticks), DateTimeKind.Utc);

            public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
        }

        private sealed class Origin
        {
            private int _calls;

            public int Calls => Volatile.Read(ref _calls);

            public readonly List<string> IfNoneMatch = new List<string>();

            public int Next(UHttpRequest request)
            {
                lock (IfNoneMatch)
                {
                    IfNoneMatch.Add(request.Headers.Get("If-None-Match"));
                }

                return Interlocked.Increment(ref _calls);
            }
        }

        private static UHttpResponse Respond(
            UHttpRequest request,
            RequestContext context,
            string cacheControl,
            string eTag,
            string body)
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", cacheControl);
            if (eTag != null)
                headers.Set("ETag", eTag);

            if (eTag != null && request.Headers.Get("If-None-Match") == eTag)
                return new UHttpResponse(HttpStatusCode.NotModified, headers, Array.Empty<byte>(), context.Elapsed, request);

            return new UHttpResponse(HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes(body), context.Elapsed, request);
        }

        private static async Task<(string Cache, string Body)> GetAsync(TestInterceptorPipeline pipeline, Uri uri)
        {
            var request = new UHttpRequest(HttpMethod.GET, uri);
            using var response = await pipeline.ExecuteAsync(request, new RequestContext(request)).ConfigureAwait(false);
            return (response.Headers.Get("X-Cache"), response.GetBodyAsString());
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

        private static async Task WaitForStoreAsync(MemoryCacheStorage storage, int count)
        {
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (await storage.GetCountAsync().ConfigureAwait(false) != count)
            {
                if (DateTime.UtcNow >= deadline)
                    Assert.Fail("The cache store did not complete.");
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        // ---- #482: must-revalidate forbids stale reuse only ----

        [Test]
        public void MustRevalidate_FreshEntry_IsServedAsHit_AndRevalidatedOnceStale()
        {
            Task.Run(async () =>
            {
                var clock = new ManualClock();
                var storage = new MemoryCacheStorage();
                var cache = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Read };
                var origin = new Origin();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    origin.Next(req);
                    return Task.FromResult(Respond(req, ctx, "max-age=3600, must-revalidate", "\"v1\"", "payload"));
                });
                var pipeline = new TestInterceptorPipeline(new[] { cache }, transport);
                var uri = new Uri("https://example.test/must-revalidate");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);

                clock.Advance(TimeSpan.FromMinutes(30));
                var fresh = await GetAsync(pipeline, uri);
                Assert.AreEqual("HIT", fresh.Cache, "A fresh must-revalidate response must be reused (RFC 9111 5.2.2.2).");
                Assert.AreEqual("payload", fresh.Body);
                Assert.AreEqual(1, origin.Calls);

                clock.Advance(TimeSpan.FromHours(1));
                var stale = await GetAsync(pipeline, uri);
                Assert.AreNotEqual("HIT", stale.Cache);
                Assert.AreNotEqual("STALE", stale.Cache);
                Assert.AreEqual("payload", stale.Body);
                Assert.AreEqual(2, origin.Calls, "A stale must-revalidate response must be validated before reuse.");
                Assert.AreEqual("\"v1\"", origin.IfNoneMatch[1]);
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void MustRevalidate_StaleEntryWithoutValidator_IsNotServed()
        {
            Task.Run(async () =>
            {
                var clock = new ManualClock();
                var storage = new MemoryCacheStorage();
                var cache = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Read };
                var origin = new Origin();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var call = origin.Next(req);
                    return Task.FromResult(Respond(req, ctx, "max-age=60, must-revalidate", null, "body-" + call));
                });
                var pipeline = new TestInterceptorPipeline(new[] { cache }, transport);
                var uri = new Uri("https://example.test/must-revalidate-no-validator");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);

                Assert.AreEqual("HIT", (await GetAsync(pipeline, uri)).Cache);
                Assert.AreEqual(1, origin.Calls);

                clock.Advance(TimeSpan.FromMinutes(2));
                var after = await GetAsync(pipeline, uri);
                Assert.AreEqual("body-2", after.Body, "An expired must-revalidate entry without a validator must not be served.");
                Assert.AreEqual(2, origin.Calls);
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void MustRevalidate_WithStaleWhileRevalidate_IsNotServedStale()
        {
            Task.Run(async () =>
            {
                var clock = new ManualClock();
                var storage = new MemoryCacheStorage();
                var cache = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Read };
                var origin = new Origin();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    origin.Next(req);
                    return Task.FromResult(Respond(
                        req, ctx, "max-age=60, must-revalidate, stale-while-revalidate=600", "\"v1\"", "payload"));
                });
                var pipeline = new TestInterceptorPipeline(new[] { cache }, transport);
                var uri = new Uri("https://example.test/must-revalidate-swr");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);

                clock.Advance(TimeSpan.FromMinutes(2));
                var result = await GetAsync(pipeline, uri);
                Assert.AreNotEqual("STALE", result.Cache, "must-revalidate forbids stale-while-revalidate (RFC 9111 4.2.4).");
                Assert.AreEqual(2, origin.Calls, "The stale entry must be validated in the foreground.");
                Assert.AreEqual(0, cache.BackgroundRevalidationCount);
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        // Heuristics apply only when DoNotCacheWithoutFreshness is off (policy docs); under it (the default) a
        // must-revalidate response with a validator is stored with a zero lifetime and validated before every use.
        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        public void MustRevalidate_WithoutExplicitFreshness_IsNeverAPermanentHit(bool heuristic, bool doNotCacheWithoutFreshness)
        {
            var heuristicHit = heuristic && !doNotCacheWithoutFreshness;
            Task.Run(async () =>
            {
                var clock = new ManualClock();
                var storage = new MemoryCacheStorage();
                var policy = new CachePolicy
                {
                    Storage = storage,
                    EnableHeuristicFreshness = heuristic,
                    DoNotCacheWithoutFreshness = doNotCacheWithoutFreshness,
                    HeuristicFreshnessLifetime = TimeSpan.FromMinutes(5),
                };
                var cache = new CacheInterceptor(policy) { UtcNowProvider = clock.Read };
                var origin = new Origin();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    origin.Next(req);
                    return Task.FromResult(Respond(req, ctx, "must-revalidate", "\"v1\"", "payload"));
                });
                var pipeline = new TestInterceptorPipeline(new[] { cache }, transport);
                var uri = new Uri("https://example.test/must-revalidate-no-freshness");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);

                clock.Advance(TimeSpan.FromMinutes(1));
                var second = await GetAsync(pipeline, uri);
                if (heuristicHit)
                {
                    Assert.AreEqual("HIT", second.Cache, "Heuristically fresh must-revalidate responses are reusable.");
                    Assert.AreEqual(1, origin.Calls);
                }
                else
                {
                    Assert.AreNotEqual("HIT", second.Cache, "No freshness lifetime means stale (RFC 9111 4.2).");
                    Assert.AreEqual(2, origin.Calls);
                }

                await WaitUntilAsync(() => cache.PendingMutationCount == 0, "The 304 merge did not complete.");
                clock.Advance(TimeSpan.FromMinutes(10));
                var later = await GetAsync(pipeline, uri);
                Assert.AreNotEqual("HIT", later.Cache);
                Assert.AreEqual(heuristicHit ? 2 : 3, origin.Calls, "A stale must-revalidate response must be validated.");
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void NoCache_FreshEntry_IsRevalidatedOnEveryUse()
        {
            Task.Run(async () =>
            {
                var clock = new ManualClock();
                var storage = new MemoryCacheStorage();
                var cache = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Read };
                var origin = new Origin();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    origin.Next(req);
                    return Task.FromResult(Respond(req, ctx, "max-age=3600, no-cache", "\"v1\"", "payload"));
                });
                var pipeline = new TestInterceptorPipeline(new[] { cache }, transport);
                var uri = new Uri("https://example.test/no-cache");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);

                var second = await GetAsync(pipeline, uri);
                Assert.AreNotEqual("HIT", second.Cache, "no-cache requires validation before every reuse (RFC 9111 5.2.2.4).");
                Assert.AreEqual("payload", second.Body);
                Assert.AreEqual(2, origin.Calls);
                Assert.AreEqual("\"v1\"", origin.IfNoneMatch[1]);
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void CacheEntry_ValidationFlags_AreSeparate_AndSurviveCopies()
        {
            Task.Run(async () =>
            {
                var legacy = new CacheEntry(
                    "k", HttpStatusCode.OK, null, EntryBody, Start, Start.AddHours(1), "\"v\"", null, EntryUri, null, null,
                    TimeSpan.FromMinutes(10), mustRevalidate: true);
                Assert.IsTrue(legacy.AlwaysValidate, "The legacy constructor keeps the conservative reading.");
                Assert.IsTrue(legacy.NoStaleReuse);
                Assert.IsTrue(legacy.MustRevalidate);
                Assert.IsFalse(legacy.IsFresh(Start));

                var mustRevalidate = CreateSplitEntry("k", alwaysValidate: false, noStaleReuse: true);
                Assert.IsTrue(mustRevalidate.MustRevalidate);
                Assert.IsTrue(mustRevalidate.IsFresh(Start), "must-revalidate does not affect a fresh entry.");
                Assert.IsFalse(mustRevalidate.IsFresh(Start.AddHours(2)));
                Assert.IsFalse(mustRevalidate.IsStaleWhileRevalidate(Start.AddHours(1).AddMinutes(1)));

                var noCache = CreateSplitEntry("k", alwaysValidate: true, noStaleReuse: false);
                Assert.IsFalse(noCache.IsFresh(Start));
                Assert.IsFalse(noCache.IsStaleWhileRevalidate(Start.AddHours(1).AddMinutes(1)));

                var plain = CreateSplitEntry("k", alwaysValidate: false, noStaleReuse: false);
                Assert.IsFalse(plain.MustRevalidate);
                Assert.IsTrue(plain.IsStaleWhileRevalidate(Start.AddHours(1).AddMinutes(1)));

                var clone = mustRevalidate.Clone();
                Assert.IsFalse(clone.AlwaysValidate);
                Assert.IsTrue(clone.NoStaleReuse);

                // MemoryCacheStorage rebuilds the entry when the storage key differs from CacheEntry.Key.
                using var storage = new MemoryCacheStorage();
                await storage.SetAsync("other-key", mustRevalidate);
                var stored = await storage.GetAsync("other-key");
                Assert.AreEqual("other-key", stored.Key);
                Assert.IsFalse(stored.AlwaysValidate);
                Assert.IsTrue(stored.NoStaleReuse);
            }).GetAwaiter().GetResult();
        }

        private static readonly byte[] EntryBody = Encoding.UTF8.GetBytes("payload");
        private static readonly Uri EntryUri = new Uri("https://example.test/entry");

        private static CacheEntry CreateSplitEntry(string key, bool alwaysValidate, bool noStaleReuse)
        {
            return new CacheEntry(
                key, HttpStatusCode.OK, null, EntryBody, Start, Start.AddHours(1), "\"v\"", null, EntryUri, null, null,
                TimeSpan.FromMinutes(10), alwaysValidate, noStaleReuse, trailers: null);
        }

        // ---- #475: background revalidation de-duplication ----

        private sealed class GatedOrigin
        {
            private readonly TaskCompletionSource<bool> _gate =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _calls;
            private int _blocked;

            public int Calls => Volatile.Read(ref _calls);

            public int Blocked => Volatile.Read(ref _blocked);

            public bool FailRevalidations { get; set; }

            public bool Gated { get; set; } = true;

            public void Release() => _gate.TrySetResult(true);

            public async Task<UHttpResponse> HandleAsync(UHttpRequest req, RequestContext ctx, CancellationToken ct)
            {
                Interlocked.Increment(ref _calls);
                if (req.Headers.Get("If-None-Match") != null)
                {
                    if (Gated)
                    {
                        Interlocked.Increment(ref _blocked);
                        using (ct.Register(() => _gate.TrySetCanceled()))
                            await _gate.Task.ConfigureAwait(false);
                    }

                    if (FailRevalidations)
                        throw new InvalidOperationException("origin failure");
                }

                return Respond(req, ctx, "max-age=60, stale-while-revalidate=600", "\"v1\"", "payload");
            }
        }

        private static (CacheInterceptor Cache, MemoryCacheStorage Storage, TestInterceptorPipeline Pipeline, ManualClock Clock)
            CreateSwrPipeline(GatedOrigin origin)
        {
            var clock = new ManualClock();
            var storage = new MemoryCacheStorage();
            var cache = new CacheInterceptor(new CachePolicy { Storage = storage }) { UtcNowProvider = clock.Read };
            var transport = new MockTransport((req, ctx, ct) => origin.HandleAsync(req, ctx, ct));
            return (cache, storage, new TestInterceptorPipeline(new[] { cache }, transport), clock);
        }

        [Test]
        public void StaleWhileRevalidate_ConcurrentStaleHits_StartOneBackgroundRevalidationPerKey()
        {
            Task.Run(async () =>
            {
                var origin = new GatedOrigin();
                var (cache, storage, pipeline, clock) = CreateSwrPipeline(origin);
                var uri = new Uri("https://example.test/swr-dedup");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);
                clock.Advance(TimeSpan.FromMinutes(2));

                for (var i = 0; i < 5; i++)
                {
                    var stale = await GetAsync(pipeline, uri);
                    Assert.AreEqual("STALE", stale.Cache);
                    Assert.AreEqual("payload", stale.Body);
                }

                Assert.AreEqual(1, cache.BackgroundRevalidationCount);
                await WaitUntilAsync(() => origin.Blocked == 1, "The background revalidation did not reach the origin.");

                origin.Release();
                await WaitUntilAsync(() => cache.BackgroundRevalidationCount == 0, "The revalidation slot was not released.");
                Assert.AreEqual(2, origin.Calls, "Five stale hits must share one background revalidation.");

                // The slot is free again: the next stale hit starts a new revalidation.
                await WaitUntilAsync(() => cache.PendingMutationCount == 0, "The 304 merge did not complete.");
                clock.Advance(TimeSpan.FromMinutes(2));
                Assert.AreEqual("STALE", (await GetAsync(pipeline, uri)).Cache);
                await WaitUntilAsync(() => cache.BackgroundRevalidationCount == 0, "The second revalidation did not finish.");
                Assert.AreEqual(3, origin.Calls);
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void StaleWhileRevalidate_GlobalBound_LimitsBackgroundRevalidations()
        {
            Task.Run(async () =>
            {
                var origin = new GatedOrigin();
                var (cache, storage, pipeline, clock) = CreateSwrPipeline(origin);
                cache.MaxBackgroundRevalidations = 2;
                var uris = new[]
                {
                    new Uri("https://example.test/swr-a"),
                    new Uri("https://example.test/swr-b"),
                    new Uri("https://example.test/swr-c"),
                };

                foreach (var uri in uris)
                    await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 3);
                clock.Advance(TimeSpan.FromMinutes(2));

                foreach (var uri in uris)
                    Assert.AreEqual("STALE", (await GetAsync(pipeline, uri)).Cache);

                Assert.AreEqual(2, cache.BackgroundRevalidationCount);
                await WaitUntilAsync(() => origin.Blocked == 2, "The background revalidations did not reach the origin.");

                origin.Release();
                await WaitUntilAsync(() => cache.BackgroundRevalidationCount == 0, "The revalidation slots were not released.");
                Assert.AreEqual(5, origin.Calls, "The third stale hit must not start a revalidation past the bound.");
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void StaleWhileRevalidate_FailedRevalidation_ReleasesTheSlot()
        {
            Task.Run(async () =>
            {
                var origin = new GatedOrigin { Gated = false, FailRevalidations = true };
                var (cache, storage, pipeline, clock) = CreateSwrPipeline(origin);
                var uri = new Uri("https://example.test/swr-failure");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);
                clock.Advance(TimeSpan.FromMinutes(2));

                Assert.AreEqual("STALE", (await GetAsync(pipeline, uri)).Cache);
                await WaitUntilAsync(
                    () => origin.Calls == 2 && cache.BackgroundRevalidationCount == 0,
                    "A failed revalidation did not release its slot.");

                Assert.AreEqual("STALE", (await GetAsync(pipeline, uri)).Cache);
                await WaitUntilAsync(
                    () => origin.Calls == 3 && cache.BackgroundRevalidationCount == 0,
                    "The freed slot did not admit a new revalidation.");
                cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void StaleWhileRevalidate_Dispose_CancelsAndReleasesTheSlot()
        {
            Task.Run(async () =>
            {
                var origin = new GatedOrigin();
                var (cache, storage, pipeline, clock) = CreateSwrPipeline(origin);
                var uri = new Uri("https://example.test/swr-dispose");

                await GetAsync(pipeline, uri);
                await WaitForStoreAsync(storage, 1);
                clock.Advance(TimeSpan.FromMinutes(2));

                Assert.AreEqual("STALE", (await GetAsync(pipeline, uri)).Cache);
                await WaitUntilAsync(() => origin.Blocked == 1, "The background revalidation did not reach the origin.");
                Assert.AreEqual(1, cache.BackgroundRevalidationCount);

                cache.Dispose();
                await WaitUntilAsync(
                    () => cache.BackgroundRevalidationCount == 0,
                    "Dispose did not release the in-flight revalidation slot.");
                Assert.AreEqual(2, origin.Calls);
            }).GetAwaiter().GetResult();
        }
    }
}
