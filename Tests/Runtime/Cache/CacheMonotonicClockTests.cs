using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;

namespace TurboHTTP.Tests.Cache
{
    // #471, RFC 9111 section 4.2.3: resident time of an entry this process stored is measured on the monotonic clock
    // too, so moving the device clock back neither extends freshness nor lowers Age.
    [TestFixture]
    public class CacheMonotonicClockTests
    {
        private static ClockedCacheFixture CreateFixture(ICacheStorage storage = null)
        {
            return new ClockedCacheFixture(
                new CachePolicy { Storage = storage ?? new MemoryCacheStorage() },
                () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));
        }

        [Test]
        public void WallClockSetBack_DoesNotExtendFreshness()
        {
            Task.Run(async () =>
            {
                var fixture = CreateFixture();
                (await fixture.SendAsync()).Response.Dispose();
                Assert.AreEqual(1, fixture.OriginCalls);

                // 70 s pass on the monotonic clock while the device clock is set back an hour.
                fixture.AdvanceMonotonic(TimeSpan.FromSeconds(70));
                fixture.SetWall(ClockedCacheFixture.Start - TimeSpan.FromHours(1));

                var (response, _) = await fixture.SendAsync();
                using (response)
                {
                    Assert.AreEqual(2, fixture.OriginCalls, "a 70 s old max-age=60 response must not be reused");
                }

                fixture.Cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void WallClockSetBack_AgeKeepsCounting()
        {
            Task.Run(async () =>
            {
                var fixture = CreateFixture();
                (await fixture.SendAsync()).Response.Dispose();

                fixture.AdvanceMonotonic(TimeSpan.FromSeconds(30));
                fixture.SetWall(ClockedCacheFixture.Start - TimeSpan.FromHours(1));

                var (response, _) = await fixture.SendAsync();
                using (response)
                {
                    Assert.AreEqual(1, fixture.OriginCalls);
                    Assert.AreEqual("30", response.Headers.Get("Age"));
                }

                fixture.Cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void StoppedMonotonicClock_WallClockStillAgesEntry()
        {
            Task.Run(async () =>
            {
                // A suspended device: the wall clock moves on, the monotonic clock does not.
                var fixture = CreateFixture();
                (await fixture.SendAsync()).Response.Dispose();

                fixture.SetWall(ClockedCacheFixture.Start + TimeSpan.FromSeconds(70));

                var (response, _) = await fixture.SendAsync();
                using (response)
                {
                    Assert.AreEqual(2, fixture.OriginCalls);
                }

                fixture.Cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void EntryRebuiltByCustomStorage_AgesByWallClock()
        {
            Task.Run(async () =>
            {
                // A storage that rebuilds entries field by field (as a persistent one does) has no monotonic anchor:
                // only the wall clock ages its entries.
                var fixture = CreateFixture(new RebuildingStorage());
                (await fixture.SendAsync()).Response.Dispose();

                fixture.AdvanceMonotonic(TimeSpan.FromSeconds(70));
                fixture.SetWall(ClockedCacheFixture.Start + TimeSpan.FromSeconds(30));

                var (response, _) = await fixture.SendAsync();
                using (response)
                {
                    Assert.AreEqual(1, fixture.OriginCalls);
                    Assert.AreEqual("30", response.Headers.Get("Age"));
                }

                fixture.Cache.Dispose();
            }).GetAwaiter().GetResult();
        }

        private sealed class RebuildingStorage : ICacheStorage
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage();

            public async Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                var entry = await _inner.GetAsync(key, cancellationToken).ConfigureAwait(false);
                if (entry == null)
                    return null;

                return new CacheEntry(
                    entry.Key,
                    entry.StatusCode,
                    entry.Headers,
                    entry.Body.ToArray(),
                    entry.CachedAtUtc,
                    entry.ExpiresAtUtc,
                    entry.ETag,
                    entry.LastModified,
                    entry.ResponseUrl,
                    entry.VaryHeaders,
                    entry.VaryKey,
                    entry.StaleWhileRevalidate,
                    entry.AlwaysValidate,
                    entry.NoStaleReuse,
                    entry.Trailers);
            }

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
                => _inner.SetAsync(key, entry, cancellationToken);

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
                => _inner.RemoveAsync(key, cancellationToken);

            public Task ClearAsync(CancellationToken cancellationToken = default)
                => _inner.ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);
        }
    }
}
