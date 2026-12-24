using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// An unsafe method through one interceptor reaches what another interceptor over the same ICacheMetadataStorage
    /// stored or is about to store (#1837, RFC 9111 section 4.4). The hooks of the probes run the other interceptor's
    /// operation to completion at a chosen point.
    /// </summary>
    [TestFixture]
    public class CacheSharedInvalidationTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void FullMemoryStorage_HitVariantStaysInvalidatable(bool postThroughFirst) => AssertAsync.Run(async () =>
        {
            var storage = new MemoryCacheStorage(maxEntries: 4);
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(first, "gzip");
            await origin.GetAsync(first, "br");

            // Only the variants are used, so their record becomes the least recently used entry of a full storage.
            origin.Vary = null;
            for (int i = 0; i < 6; i++)
            {
                await AssertStatusAsync(origin, first, "HIT", "gzip");
                await AssertStatusAsync(origin, first, "HIT", "br");
                await origin.GetAsync(first, path: "other" + i);
                Assert.LessOrEqual(await storage.GetCountAsync(), 4);
            }

            await origin.SendAsync(postThroughFirst ? first : second, HttpMethod.POST);

            Assert.AreEqual(1, await storage.GetCountAsync(), "Only the last other response is left.");
        });

        [Test]
        public void MemoryStorage_RecordWithoutStoredVariants_IsEvicted() => AssertAsync.Run(async () =>
        {
            var storage = new MemoryCacheStorage(maxEntries: 3);
            var origin = new ProbeOrigin();
            using var cache = origin.CreateCache(storage);
            await origin.GetAsync(cache, "gzip", "varied");

            origin.Vary = null;
            for (int i = 0; i < 4; i++)
                await origin.GetAsync(cache, path: "other" + i);

            for (int i = 1; i < 4; i++)
                await AssertStatusAsync(origin, cache, "HIT", path: "other" + i);
        });

        [Test]
        public void MemoryStorage_RecordThatListsARecord_DoesNotBlockEviction() => AssertAsync.Run(async () =>
        {
            // Only a caller that writes records itself can store this one: it lists its own key.
            var storage = new MemoryCacheStorage(maxEntries: 1);
            var recordKey = CacheInterceptor.BuildVariantRecordKey("GET https://example.test/");
            var headers = new HttpHeaders();
            headers.Set("X-TurboHTTP-Variant-Record", "1");
            await storage.SetAsync(recordKey, CreateEntry(recordKey, headers, "1:a9:~variants"));

            await storage.SetAsync("next", CreateEntry("next", new HttpHeaders(), "body"));

            Assert.IsNull(await storage.GetAsync(recordKey));
            Assert.IsNotNull(await storage.GetAsync("next"));
        });

        [Test]
        public void RequestInFlight_OvertakenThroughAnotherInterceptor_IsNotStored(
            [Values(null, "Accept-Encoding")] string vary,
            [Values] Invalidation invalidation) => AssertAsync.Run(async () =>
        {
            var storage = new MemoryCacheStorage();
            var origin = new ProbeOrigin { Vary = vary };
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);

            origin.BeforeAnswer = () => InvalidateAsync(origin, second, invalidation);
            await origin.GetAsync(first, "gzip");
            Assert.AreEqual(0, await storage.GetCountAsync(), "The response predates the invalidation.");

            var laterUtc = DateTime.UtcNow.AddSeconds(1);
            first.UtcNowProvider = () => laterUtc;
            await origin.GetAsync(first, "gzip");
            await AssertStatusAsync(origin, first, "HIT", "gzip");
        });

        [TestCase(null, false)]
        [TestCase("Accept-Encoding", false)]
        [TestCase(null, true)]
        [TestCase("Accept-Encoding", true)]
        public void StoreInProgress_OvertakenThroughAnotherInterceptor_IsRemoved(string vary, bool notModified) => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { Vary = vary, CacheControl = "no-cache", NotModified = notModified };
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            if (notModified)
                await origin.GetAsync(first, "gzip");

            // After the times were compared: the invalidation finds nothing of this store yet.
            storage.BeforeSet = () => origin.SendAsync(second, HttpMethod.POST);
            var response = await origin.SendAsync(first, HttpMethod.GET, "gzip");

            Assert.AreEqual(notModified ? "REVALIDATED" : "MISS", response.Headers.Get("X-Cache") ?? "MISS");
            Assert.IsTrue(storage.SetHooksRan);
            Assert.AreEqual(0, await storage.GetCountAsync(), "The response predates the invalidation.");
        });

        [Test]
        public void StorageWithoutTheInterface_KeepsTimesPerInterceptor() => AssertAsync.Run(async () =>
        {
            var storage = new PlainStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);

            origin.BeforeAnswer = () => origin.SendAsync(second, HttpMethod.POST);
            await origin.GetAsync(first, "gzip");

            await AssertStatusAsync(origin, first, "HIT", "gzip");
        });

        [Test]
        public void InvalidationTimes_AreSharedPerStorageAndBounded()
        {
            var storage = new MemoryCacheStorage();
            var times = CacheInvalidationTimes.For(storage);
            Assert.AreSame(times, CacheInvalidationTimes.For(storage));
            Assert.AreNotSame(times, CacheInvalidationTimes.For(new MemoryCacheStorage()));
            Assert.AreNotSame(CacheInvalidationTimes.For(null), CacheInvalidationTimes.For(null));

            var startUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i <= CacheInterceptor.MaxTrackedInvalidations; i++)
            {
                times.Record("GET https://example.test/" + i, startUtc.AddSeconds(i));
                Assert.LessOrEqual(times.Count, CacheInterceptor.MaxTrackedInvalidations);
            }

            Assert.IsTrue(times.Precedes("GET https://example.test/0", startUtc), "The table forgot an invalidation.");
            Assert.IsFalse(times.Precedes("GET https://example.test/0", startUtc.AddDays(1)));
            GC.KeepAlive(storage);
        }

        [Test]
        public void DisposeBetweenStoreAndRecord_LeavesNoUnlistedVariant([Values] bool storeReportsCancellation) => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(second, "br");

            storage.AfterSet = () =>
            {
                first.Dispose();
                return storeReportsCancellation
                    ? Task.FromCanceled(new CancellationToken(canceled: true))
                    : Task.CompletedTask;
            };
            await origin.GetAsync(first, "gzip");

            Assert.IsTrue(storage.SetHooksRan);
            Assert.AreEqual(2, await storage.GetCountAsync(), "The other interceptor's variant and the record.");
            await AssertStatusAsync(origin, second, "HIT", "br");
            await origin.SendAsync(second, HttpMethod.POST);
            Assert.AreEqual(0, await storage.GetCountAsync(), "A stored variant was missing from the record.");
        });

        [Test]
        public void StoreFailedBeforeItChangedAnything_KeepsTheStoredVariant() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { NotModified = true };
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(second, "gzip");

            var laterUtc = DateTime.UtcNow.AddSeconds(1);
            first.UtcNowProvider = () => laterUtc;
            storage.BeforeSet = () => throw new InvalidOperationException("Injected store fault.");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/resource"));
            request.Headers.Set("Accept-Encoding", "gzip");
            request.Headers.Set("Cache-Control", "no-cache");
            await origin.SendAsync(first, request);

            Assert.IsTrue(storage.SetHooksRan);
            await AssertStatusAsync(origin, second, "HIT", "gzip");
        });

        public enum Invalidation
        {
            UnsafeMethod,
            InvalidateAsync,
            ClearAsync
        }

        private static Task InvalidateAsync(ProbeOrigin origin, CacheInterceptor cache, Invalidation invalidation)
        {
            switch (invalidation)
            {
                case Invalidation.InvalidateAsync:
                    return cache.InvalidateAsync(new Uri("https://example.test/resource"));
                case Invalidation.ClearAsync:
                    return cache.ClearAsync();
                default:
                    return origin.SendAsync(cache, HttpMethod.POST);
            }
        }

        private static CacheEntry CreateEntry(string key, HttpHeaders headers, string body)
        {
            return new CacheEntry(
                key,
                System.Net.HttpStatusCode.OK,
                headers,
                System.Text.Encoding.UTF8.GetBytes(body),
                DateTime.UtcNow,
                expiresAtUtc: null,
                eTag: null,
                lastModified: null,
                responseUrl: null,
                varyHeaders: null,
                varyKey: null,
                staleWhileRevalidate: null,
                mustRevalidate: false);
        }

        private static async Task AssertStatusAsync(
            ProbeOrigin origin,
            CacheInterceptor cache,
            string expected,
            string acceptEncoding = null,
            string path = "resource")
        {
            var response = await origin.SendAsync(cache, HttpMethod.GET, acceptEncoding, path);
            Assert.AreEqual(expected, response.Headers.Get("X-Cache"), path + " " + acceptEncoding);
        }

        private sealed class PlainStorage : ICacheStorage
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage();

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
                => _inner.GetAsync(key, cancellationToken);

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
                => _inner.SetAsync(key, entry, cancellationToken);

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
                => _inner.RemoveAsync(key, cancellationToken);

            public Task ClearAsync(CancellationToken cancellationToken = default) => _inner.ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);
        }
    }
}
