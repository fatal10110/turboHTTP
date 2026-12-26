using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>The number of buckets is bounded, and a limited host never gets a new full one (#118).</summary>
    public class TokenBucketStoreTests
    {
        private static readonly RateLimitPolicy TenPerTenSeconds = new RateLimitPolicy(10, TimeSpan.FromSeconds(10));

        [Test]
        public void ManyHosts_StayWithinTheBound_AndLimitedHostsStayLimited()
        {
            var clock = new RateLimitTestClock();
            var store = new TokenBucketStore(TenPerTenSeconds, clock, maxTracked: 4);
            for (int i = 0; i < 4; i++)
                Assert.AreEqual(10, Drain(store, "limited" + i));

            // Nothing is idle: the other hosts share one bucket instead of evicting a limited one.
            Assert.AreEqual(10, Drain(store, "other0"));
            for (int i = 1; i < 100; i++)
                Assert.AreEqual(0, Drain(store, "other" + i));

            Assert.AreEqual(4, store.Count);
            for (int i = 0; i < 4; i++)
                Assert.AreEqual(0, Drain(store, "limited" + i));
        }

        [Test]
        public void FullBuckets_AreEvicted_ForNewHosts()
        {
            var clock = new RateLimitTestClock();
            var store = new TokenBucketStore(TenPerTenSeconds, clock, maxTracked: 2);
            Assert.AreEqual(10, Drain(store, "idle"));
            clock.Advance(TimeSpan.FromSeconds(9));
            Assert.AreEqual(10, Drain(store, "limited"));
            clock.Advance(TimeSpan.FromSeconds(1));

            Assert.AreEqual(10, Drain(store, "new"));
            Assert.AreEqual(2, store.Count);
            Assert.AreEqual(1, Drain(store, "limited"), "One second refilled one token.");
        }

        [Test]
        public void HostFromTheSharedBucket_KeepsItsDebt_WhenItGetsItsOwn()
        {
            var clock = new RateLimitTestClock();
            var store = new TokenBucketStore(TenPerTenSeconds, clock, maxTracked: 1);
            Assert.AreEqual(10, Drain(store, "first"));
            clock.Advance(TimeSpan.FromSeconds(6));
            Assert.AreEqual(10, Drain(store, "shared"));

            clock.Advance(TimeSpan.FromSeconds(4)); // "first" is full again, the shared bucket has 4 tokens.
            Assert.AreEqual(4, Drain(store, "shared"));
            Assert.AreEqual(1, store.Count);
        }

        [Test]
        public void PausedOrPinnedBuckets_AreNotEvicted()
        {
            var clock = new RateLimitTestClock();
            var store = new TokenBucketStore(TenPerTenSeconds, clock, maxTracked: 2);
            var paused = store.Pin(KeyOf("paused"));
            paused.Bucket.Pause(TimeSpan.FromSeconds(5));
            store.Unpin(paused);
            var pinned = store.Pin(KeyOf("pinned"));

            store.Unpin(store.Pin(KeyOf("new")));

            Assert.AreEqual(0, Drain(store, "paused"));
            Assert.AreSame(pinned, store.Pin(KeyOf("pinned")));
        }

        private static int Drain(TokenBucketStore store, string host)
        {
            var entry = store.Pin(KeyOf(host));
            int taken = TokenBucketTests.Drain(entry.Bucket);
            store.Unpin(entry);
            return taken;
        }

        private static TokenBucketStore.Key KeyOf(string host)
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://" + host + ".test/"));
            Assert.IsTrue(TokenBucketStore.Key.TryCreate(TenPerTenSeconds, request, out var key));
            return key;
        }
    }
}
