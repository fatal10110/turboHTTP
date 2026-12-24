using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// Several interceptors over one ICacheMetadataStorage keep each other's Vary variants in the variant record (#1346),
    /// so an unsafe method through any of them invalidates every stored variant (RFC 9111 section 4.4). Each test ends
    /// with a POST through an interceptor that knows only what the record lists.
    /// </summary>
    [TestFixture]
    public class CacheSharedStorageTests
    {
        [Test]
        public void StoresOfTwoInterceptors_AreAllInvalidated() => AssertAsync.Run(async () =>
        {
            var storage = new MemoryCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);

            await origin.GetAsync(first, "gzip");
            await origin.GetAsync(second, "br");
            await origin.GetAsync(first, "deflate");
            Assert.AreEqual(4, await storage.GetCountAsync(), "Three variants and their record.");

            await AssertPostInvalidatesAllAsync(origin, storage);
        });

        [TestCase(true)]
        [TestCase(false)]
        public void InterleavedStores_UnsafeMethodThroughEither_InvalidatesAll(bool postThroughFirst) => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);

            // The second interceptor stores and records its variant between the first one's record read and write.
            storage.BeforeReplace = () => origin.GetAsync(second, "br");
            await origin.GetAsync(first, "gzip");
            Assert.IsTrue(storage.BeforeReplaceRan);
            Assert.AreEqual(3, await storage.GetCountAsync(), "Two variants and their record.");

            await origin.SendAsync(postThroughFirst ? first : second, HttpMethod.POST);
            Assert.AreEqual(0, await storage.GetCountAsync());
        });

        [Test]
        public void StoreDuringInvalidation_IsInvalidatedToo() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            // One clock tick, so the time does not tell the two records apart.
            var nowUtc = DateTime.UtcNow;
            first.UtcNowProvider = () => nowUtc;
            second.UtcNowProvider = () => nowUtc;
            await origin.GetAsync(first, "gzip");

            // The same variant again: the record lists what it listed when the invalidation read it.
            storage.BeforeReplace = () => origin.GetAsync(first, "gzip");
            await origin.SendAsync(second, HttpMethod.POST);

            Assert.IsTrue(storage.BeforeReplaceRan);
            Assert.AreEqual(0, await storage.GetCountAsync(), "The invalidation left a variant or dropped its record.");
        });

        [Test]
        public void InvalidationDuringStore_KeepsTheNewVariantListed() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(second, "br");

            storage.BeforeReplace = () => origin.SendAsync(second, HttpMethod.POST);
            await origin.GetAsync(first, "gzip");
            Assert.IsTrue(storage.BeforeReplaceRan);

            await AssertPostInvalidatesAllAsync(origin, storage);
        });

        [Test]
        public void VariantStoredAgainDuringItsRemoval_IsNotLeftUnlisted() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(second, "gzip");

            // The first interceptor's response varies on another field, so it removes gzip; the second stores it again
            // before the first one writes the record.
            origin.Vary = "Accept-Language";
            storage.BeforeReplace = () =>
            {
                origin.Vary = "Accept-Encoding";
                return origin.GetAsync(second, "gzip");
            };
            await origin.GetAsync(first, "br");
            Assert.IsTrue(storage.BeforeReplaceRan);

            await AssertPostInvalidatesAllAsync(origin, storage);
        });

        [Test]
        public void IndexEviction_KeepsTheOtherInterceptorsVariantsListed() => AssertAsync.Run(async () =>
        {
            var storage = new MemoryCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage, variantIndexCapacity: 1);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(first, "gzip", "one");
            await origin.GetAsync(second, "br", "one");

            // The first interceptor drops "one" from its index, and its gzip variant from the storage.
            await origin.GetAsync(first, "gzip", "two");
            await origin.SendAsync(first, HttpMethod.POST, path: "two");
            Assert.AreEqual(2, await storage.GetCountAsync(), "The br variant and its record.");

            await AssertPostInvalidatesAllAsync(origin, storage, "one");
        });

        [Test]
        public void RecordNotWritten_VariantIsNotKept([Values] bool fail) => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage { FailReplacements = fail, RefuseReplacements = !fail };
            var origin = new ProbeOrigin();
            using var cache = origin.CreateCache(storage);

            Assert.AreEqual("v1:gzip", await origin.GetAsync(cache, "gzip"));

            Assert.AreEqual(0, await storage.GetCountAsync(), "No other interceptor could find the variant.");
            Assert.AreEqual(fail ? 1 : CacheInterceptor.MaxSharedRecordAttempts, storage.ReplaceAttempts);
        });

        [Test]
        public void VariantEvictedByTheStorage_DoesNotDisplaceALiveOne() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var cache = origin.CreateCache(storage);
            cache.MaxVariantsPerBaseKey = 4;
            await origin.GetAsync(cache, "e0");
            var evictedKey = storage.LastStoredKey;
            for (int i = 1; i < 4; i++)
                await origin.GetAsync(cache, "e" + i);

            await storage.RemoveAsync(evictedKey);
            await GetWithoutStoringAsync(origin, cache, "e0");
            await origin.GetAsync(cache, "e4");

            Assert.AreEqual(5, await storage.GetCountAsync(), "Four live variants and their record.");
            for (int i = 1; i < 5; i++)
                await AssertHitAsync(origin, cache, "e" + i);
            await AssertPostInvalidatesAllAsync(origin, storage);
        });

        [TestCase(true)]
        [TestCase(false)]
        public void MissingVariantStoredAgainByAnother_IsKept(bool duringTheNextStore) => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var first = origin.CreateCache(storage);
            using var second = origin.CreateCache(storage);
            await origin.GetAsync(first, "gzip");
            var evictedKey = storage.LastStoredKey;
            await origin.GetAsync(first, "br");
            await storage.RemoveAsync(evictedKey);
            await GetWithoutStoringAsync(origin, first, "gzip");

            // The second interceptor stores gzip again: before the first one reads the record for its next store, or
            // after the first one saw that gzip is still missing.
            if (duringTheNextStore)
                storage.BeforeReplace = () => origin.GetAsync(second, "gzip");
            else
                await origin.GetAsync(second, "gzip");
            await origin.GetAsync(first, "deflate");

            Assert.IsTrue(storage.BeforeReplaceRan);
            Assert.AreEqual(4, await storage.GetCountAsync(), "Three variants and their record.");
            await AssertHitAsync(origin, second, "gzip");
            await AssertPostInvalidatesAllAsync(origin, storage);
        });

        private static async Task GetWithoutStoringAsync(ProbeOrigin origin, CacheInterceptor cache, string acceptEncoding)
        {
            var cacheControl = origin.CacheControl;
            origin.CacheControl = "no-store";
            await origin.GetAsync(cache, acceptEncoding);
            origin.CacheControl = cacheControl;
        }

        private static async Task AssertHitAsync(ProbeOrigin origin, CacheInterceptor cache, string acceptEncoding)
        {
            var response = await origin.SendAsync(cache, HttpMethod.GET, acceptEncoding);
            Assert.AreEqual("HIT", response.Headers.Get("X-Cache"), acceptEncoding);
        }

        private static async Task AssertPostInvalidatesAllAsync(
            ProbeOrigin origin,
            ICacheStorage storage,
            string path = "resource")
        {
            using var fresh = origin.CreateCache(storage);
            await origin.SendAsync(fresh, HttpMethod.POST, path: path);
            Assert.AreEqual(0, await storage.GetCountAsync(), "A stored variant was missing from the record.");
        }
    }
}
