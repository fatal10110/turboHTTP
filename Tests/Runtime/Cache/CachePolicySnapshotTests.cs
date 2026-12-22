using System;
using NUnit.Framework;
using TurboHTTP.Cache;

namespace TurboHTTP.Tests.Cache
{
    // #472: the interceptor snapshots and validates its policy, captures the storage once, and owns only the storage
    // the policy created itself.
    [TestFixture]
    public class CachePolicySnapshotTests
    {
        [Test]
        public void MutatingPolicyAfterConstruction_DoesNotChangeInterceptor()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var policy = new CachePolicy { Storage = storage };
                var fixture = new ClockedCacheFixture(policy, () => ClockedCacheFixture.Fields("Cache-Control", "max-age=60"));
                (await fixture.SendAsync()).Response.Dispose();

                policy.EnableCache = false;
                policy.Storage = new MemoryCacheStorage();
                policy.PartitionKeyProvider = request => "other";
                policy.AddXCacheHeader = false;

                var (response, _) = await fixture.SendAsync();
                using (response)
                {
                    Assert.AreEqual(1, fixture.OriginCalls, "the stored response is still served from the captured storage");
                    Assert.AreEqual("HIT", response.Headers.Get("X-Cache"));
                }

                fixture.Cache.Dispose();
            });
        }

        [Test]
        public void Constructor_RejectsNegativeHeuristicFreshnessLifetime()
        {
            var policy = new CachePolicy { HeuristicFreshnessLifetime = TimeSpan.FromSeconds(-1) };
            Assert.Throws<ArgumentOutOfRangeException>(() => new CacheInterceptor(policy));
        }

        [Test]
        public void Constructor_RejectsNullStorage()
        {
            Assert.Throws<ArgumentNullException>(() => new CacheInterceptor(new CachePolicy { Storage = null }));
        }

        [Test]
        public void StorageCreatedByPolicy_IsDisposedWithInterceptor()
        {
            AssertAsync.Run(async () =>
            {
                var policy = new CachePolicy();
                var storage = policy.Storage;
                var cache = new CacheInterceptor(policy);

                await cache.DisposeAsync();

                var count = storage.GetCountAsync();
                Assert.IsTrue(count.IsFaulted, "the policy's own storage is disposed with its interceptor");
                Assert.IsInstanceOf<ObjectDisposedException>(count.Exception.InnerException);
            });
        }

        [Test]
        public void StorageCreatedByPolicy_HasOneOwner()
        {
            AssertAsync.Run(async () =>
            {
                var policy = new CachePolicy();
                var storage = policy.Storage;
                var owner = new CacheInterceptor(policy);
                var sharer = new CacheInterceptor(policy);

                await sharer.DisposeAsync();
                Assert.AreEqual(0, await storage.GetCountAsync(), "only the first interceptor owns the policy's storage");

                await owner.DisposeAsync();
                Assert.IsTrue(storage.GetCountAsync().IsFaulted);
            });
        }

        [Test]
        public void StorageAssignedByCaller_IsNotDisposed()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var cache = new CacheInterceptor(new CachePolicy { Storage = storage });

                await cache.DisposeAsync();

                Assert.AreEqual(0, await storage.GetCountAsync());
                storage.Dispose();
            });
        }
    }
}
