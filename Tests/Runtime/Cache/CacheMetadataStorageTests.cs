using System;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// With an ICacheMetadataStorage the interceptor decides on metadata and reads a body only to use it (#1346), and a
    /// body is never paired with the metadata of another entry (RFC 9111 sections 4.1 and 4.3.4).
    /// </summary>
    [TestFixture]
    public class CacheMetadataStorageTests
    {
        [Test]
        public void FreshHit_AmongSeveralVariants_ReadsOneBody() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var cache = origin.CreateCache(storage);
            await origin.GetAsync(cache, "gzip");
            await origin.GetAsync(cache, "br");
            Assert.AreEqual(0, storage.BodyReads, "Stores and misses need no body.");

            Assert.AreEqual("v1:gzip", await origin.GetAsync(cache, "gzip"));

            Assert.AreEqual(1, storage.BodyReads);
            Assert.AreEqual(2, origin.Transport.RequestCount);
        });

        [Test]
        public void ReplacedByValidation_RemovedAndInvalidated_WithoutReadingABody() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { CacheControl = "max-age=0" };
            using var cache = origin.CreateCache(storage);
            Assert.AreEqual("v1:gzip", await origin.GetAsync(cache, "gzip"));

            // Stale: validated, and the 200 replaces the stored entry.
            Assert.AreEqual("v2:gzip", await origin.GetAsync(cache, "gzip"));
            await origin.SendAsync(cache, HttpMethod.POST);

            Assert.AreEqual(0, await storage.GetCountAsync());
            Assert.Greater(storage.MetadataReads, 0);
            Assert.AreEqual(0, storage.BodyReads);
        });

        [Test]
        public void StaleWithoutValidation_IsRemovedWithoutReadingItsBody() => AssertAsync.Run(async () =>
        {
            var nowUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { CacheControl = "max-age=10", Vary = null };
            using var cache = new CacheInterceptor(new CachePolicy { Storage = storage, EnableRevalidation = false })
            {
                UtcNowProvider = () => nowUtc
            };
            await origin.GetAsync(cache);
            nowUtc = nowUtc.AddSeconds(60);
            origin.CacheControl = "no-store";

            Assert.AreEqual("v2:", await origin.GetAsync(cache));

            Assert.AreEqual(0, await storage.GetCountAsync());
            Assert.AreEqual(0, storage.BodyReads);
        });

        [Test]
        public void NotModified_ReadsTheBodyOnce_AndServesIt() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { CacheControl = "max-age=0", NotModified = true };
            using var cache = origin.CreateCache(storage);
            await origin.GetAsync(cache, "gzip");

            var response = await origin.SendAsync(cache, HttpMethod.GET, "gzip");

            Assert.AreEqual("REVALIDATED", response.Headers.Get("X-Cache"));
            Assert.AreEqual("v1:gzip", response.GetBodyAsString());
            Assert.AreEqual(1, storage.BodyReads);
            Assert.AreEqual(2, origin.Transport.RequestCount);
        });

        [Test]
        public void NotModified_BodyGone_RefetchesUnconditionally() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { CacheControl = "max-age=0", NotModified = true };
            using var cache = origin.CreateCache(storage);
            await origin.GetAsync(cache, "gzip");
            storage.BeforeBodyRead = () => storage.ClearAsync();

            Assert.AreEqual("v2:gzip", await origin.GetAsync(cache, "gzip"));

            Assert.AreEqual(3, origin.Transport.RequestCount, "The fetch, the validation and the unconditional refetch.");
        });

        [Test]
        public void NotModified_EntryReplaced_NeitherServesNorFreshensTheOtherEntry() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { CacheControl = "max-age=0", NotModified = true };
            using var cache = origin.CreateCache(storage);
            using var other = origin.CreateCache(storage);
            var nextTick = SetOneClock(cache, other);
            await origin.GetAsync(cache, "gzip");
            string storedVersion = null;
            storage.BeforeBodyRead = async () =>
            {
                await origin.SendAsync(other, HttpMethod.POST);
                nextTick();
                await origin.GetAsync(other, "gzip");
                // Checked below: the cache would take a failure thrown in here for a body read fault.
                storedVersion = (await storage.GetMetadataAsync(storage.LastStoredKey))?.Headers.Get("X-Version");
            };

            // The 304 validated v1, which is gone: v2 is not what it selected (RFC 9111 section 4.3.4).
            Assert.AreEqual("v3:gzip", await origin.GetAsync(cache, "gzip"));
            Assert.AreEqual("2", storedVersion, "v1 was only removed, not replaced by v2.");
        });

        [Test]
        public void FreshHit_BodyGone_IsAMiss() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var cache = origin.CreateCache(storage);
            await origin.GetAsync(cache, "gzip");
            storage.BeforeBodyRead = () => storage.ClearAsync();

            Assert.AreEqual("v2:gzip", await origin.GetAsync(cache, "gzip"));
        });

        [Test]
        public void FreshHit_BodyReadFails_IsAMiss() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var cache = origin.CreateCache(storage);
            await origin.GetAsync(cache, "gzip");
            storage.BeforeBodyRead = () => throw new InvalidOperationException("Injected body read fault.");

            Assert.AreEqual("v2:gzip", await origin.GetAsync(cache, "gzip"));
        });

        [Test]
        public void FreshHit_EntryReplaced_ServesTheNewEntryWhole() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin();
            using var cache = origin.CreateCache(storage);
            using var other = origin.CreateCache(storage);
            var nextTick = SetOneClock(cache, other);
            await origin.GetAsync(cache, "gzip");
            storage.BeforeBodyRead = async () =>
            {
                await origin.SendAsync(other, HttpMethod.POST);
                nextTick();
                await origin.GetAsync(other, "gzip");
            };

            // ProbeOrigin.GetAsync checks that the fields and the body are of the same version.
            Assert.AreEqual("v2:gzip", await origin.GetAsync(cache, "gzip"));
            Assert.AreEqual(3, origin.Transport.RequestCount, "Two fetches and the POST: the replacement was a hit.");
        });

        [Test]
        public void FreshHit_ReplacedByAStaleEntry_IsValidated() => AssertAsync.Run(async () =>
        {
            var storage = new ProbeCacheStorage();
            var origin = new ProbeOrigin { NotModified = true };
            using var cache = origin.CreateCache(storage);
            using var other = origin.CreateCache(storage);
            var nextTick = SetOneClock(cache, other);
            await origin.GetAsync(cache, "gzip");
            storage.BeforeBodyRead = async () =>
            {
                await origin.SendAsync(other, HttpMethod.POST);
                nextTick();
                origin.CacheControl = "max-age=0";
                await origin.GetAsync(other, "gzip");
            };

            var response = await origin.SendAsync(cache, HttpMethod.GET, "gzip");

            Assert.AreEqual("REVALIDATED", response.Headers.Get("X-Cache"), "The freshness of the first entry was applied.");
            Assert.AreEqual("v2:gzip", response.GetBodyAsString());
        });

        [Test]
        public void WithoutBody_KeepsTheFieldsAndLength_AndIsReadOnly()
        {
            var entry = CreateEntry("key", "body", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            var metadata = entry.WithoutBody(entry.BodyLength);

            Assert.IsFalse(entry.IsMetadataOnly);
            Assert.IsTrue(metadata.IsMetadataOnly);
            Assert.IsTrue(metadata.Clone().IsMetadataOnly);
            Assert.AreEqual(0, metadata.Body.Length);
            Assert.AreEqual(4, metadata.BodyLength);
            Assert.AreEqual(entry.ETag, metadata.ETag);
            Assert.AreEqual(entry.CachedAtUtc, metadata.CachedAtUtc);
            Assert.AreEqual("a", metadata.Headers.Get("X-Test"));
            Assert.Throws<InvalidOperationException>(() => metadata.Headers.Set("X-Test", "b"));
            Assert.Throws<ArgumentOutOfRangeException>(() => entry.WithoutBody(-1));
        }

        [Test]
        public void MemoryStorage_TryReplace_ChangesOnlyTheExpectedEntry() => AssertAsync.Run(async () =>
        {
            var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            using var storage = new MemoryCacheStorage(maxEntries: 10, maxSizeBytes: 8 * 1024);
            var first = CreateEntry("key", "one", time);
            var second = CreateEntry("key", "two", time);

            Assert.IsFalse(await storage.TryReplaceAsync("key", first, second), "Nothing is stored.");
            Assert.IsTrue(await storage.TryReplaceAsync("key", null, first));
            Assert.IsFalse(await storage.TryReplaceAsync("key", null, second), "An entry is stored.");
            Assert.IsFalse(await storage.TryReplaceAsync("key", second, second), "Another body is stored.");
            Assert.IsFalse(await storage.TryReplaceAsync("key", CreateEntry("key", "one", time.AddTicks(1)), second));
            Assert.IsFalse(await storage.TryReplaceAsync("key", CreateEntry("key", "one", time, "\"other\""), second));
            Assert.IsFalse(await storage.TryReplaceAsync("key", null, null), "Removal of a missing entry was expected.");

            // Larger than the storage: nothing changes.
            Assert.IsFalse(await storage.TryReplaceAsync("key", first, CreateEntry("key", new string('x', 9 * 1024), time)));
            Assert.AreEqual("one", Encoding.UTF8.GetString((await storage.GetAsync("key")).Body.Span));

            // Equal by value, and the entry the storage returned.
            Assert.IsTrue(await storage.TryReplaceAsync("key", CreateEntry("key", "one", time), second));
            Assert.IsTrue(await storage.TryReplaceAsync("key", await storage.GetAsync("key"), null));
            Assert.AreEqual(0, await storage.GetCountAsync());
            Assert.AreEqual(0, await storage.GetSizeAsync());
        });

        [Test]
        public void MemoryStorage_RefusesAnEntryWithoutItsBody() => AssertAsync.Run(async () =>
        {
            using var storage = new MemoryCacheStorage();
            var metadata = CreateEntry("key", "body", DateTime.UtcNow).WithoutBody(4);

            await AssertThrowsArgumentAsync(() => storage.SetAsync("key", metadata));
            await AssertThrowsArgumentAsync(() => storage.TryReplaceAsync("key", null, metadata));
            Assert.AreEqual(0, await storage.GetCountAsync());
        });

        // Sets one clock for the caches and returns the step that moves it one tick. A request stamped in the clock tick
        // of an invalidation counts as sent before it, and its response is not stored (RFC 9111 section 4.4), so a GET
        // that must be stored after a POST needs that step: the platform's clock may not have moved by itself.
        private static Action SetOneClock(params CacheInterceptor[] caches)
        {
            var nowUtc = DateTime.UtcNow;
            foreach (var cache in caches)
                cache.UtcNowProvider = () => nowUtc;
            return () => nowUtc = nowUtc.AddTicks(1);
        }

        private static async Task AssertThrowsArgumentAsync(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (ArgumentException)
            {
                return;
            }

            Assert.Fail("Expected an ArgumentException.");
        }

        private static CacheEntry CreateEntry(string key, string body, DateTime cachedAtUtc, string eTag = "\"tag\"")
        {
            var headers = new HttpHeaders();
            headers.Set("X-Test", "a");
            return new CacheEntry(
                key,
                HttpStatusCode.OK,
                headers,
                Encoding.UTF8.GetBytes(body),
                cachedAtUtc,
                expiresAtUtc: null,
                eTag: eTag,
                lastModified: null,
                responseUrl: null,
                varyHeaders: null,
                varyKey: null,
                staleWhileRevalidate: null,
                mustRevalidate: false);
        }
    }
}
