using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    // #473: the variant index bound comes from CachePolicy.VariantIndexCapacity, not from a concrete storage type.
    public partial class CacheInterceptorTests
    {
        [Test]
        public void CachePolicy_VariantIndexCapacity_DefaultsToAutomatic_AndRejectsNegative()
        {
            var policy = new CachePolicy();
            Assert.AreEqual(0, policy.VariantIndexCapacity);

            policy.VariantIndexCapacity = 5;
            Assert.AreEqual(5, policy.VariantIndexCapacity);
            policy.VariantIndexCapacity = 0;
            Assert.AreEqual(0, policy.VariantIndexCapacity);

            Assert.Throws<ArgumentOutOfRangeException>(() => policy.VariantIndexCapacity = -1);
            Assert.AreEqual(0, policy.VariantIndexCapacity);
        }

        [Test]
        public void CacheInterceptor_VariantIndexCapacity_DecoratorUsesTheSameBoundAsTheUndecoratedStorage()
        {
            using var plainStorage = new MemoryCacheStorage(maxEntries: 250);
            using var plain = new CacheInterceptor(new CachePolicy { Storage = plainStorage });

            using var innerStorage = new MemoryCacheStorage(maxEntries: 250);
            var decorator = new RemoveCountingStorage(innerStorage);
            using var decorated = new CacheInterceptor(new CachePolicy { Storage = decorator, VariantIndexCapacity = 250 });

            Assert.AreEqual(250, plain.VariantIndexCapacity);
            Assert.AreEqual(plain.VariantIndexCapacity, decorated.VariantIndexCapacity);

            // Automatic: a storage of unknown size keeps the fixed cap; an explicit value also wins over a
            // MemoryCacheStorage's own limit.
            using var automatic = new CacheInterceptor(new CachePolicy { Storage = decorator });
            Assert.AreEqual(CacheInterceptor.DefaultVariantIndexCapacity, automatic.VariantIndexCapacity);
            using var overridden = new CacheInterceptor(new CachePolicy { Storage = plainStorage, VariantIndexCapacity = 7 });
            Assert.AreEqual(7, overridden.VariantIndexCapacity);
        }

        [Test]
        public void CacheInterceptor_VariantIndexCapacity_IsReadWhenTheInterceptorIsConstructed()
        {
            using var storage = new MemoryCacheStorage(maxEntries: 1000);
            var policy = new CachePolicy { Storage = storage, VariantIndexCapacity = 3 };
            using var middleware = new CacheInterceptor(policy);

            policy.VariantIndexCapacity = 1;
            Assert.AreEqual(3, middleware.VariantIndexCapacity);
        }

        [Test]
        public void CacheInterceptor_VariantIndexCapacity_DecoratedStorage_EvictsOnlyBeyondThePolicyBound()
        {
            Task.Run(async () =>
            {
                using var inner = new MemoryCacheStorage(maxEntries: 1000);
                var storage = new RemoveCountingStorage(inner);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage, VariantIndexCapacity = 3 });
                var transport = CreateVaryAcceptTransport();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                try
                {
                    foreach (var path in new[] { "/a", "/b", "/c" })
                    {
                        await SendVaryAcceptRequestAsync(pipeline, path);
                        await DrainVariantCapacityAsync(middleware, path);
                    }

                    // Within the bound the index removes nothing from the decorated storage.
                    Assert.AreEqual(3, middleware.VariantIndexCount);
                    Assert.AreEqual(0, storage.RemovedKeys.Count, string.Join(", ", storage.RemovedKeys));
                    Assert.AreEqual(6, await storage.GetCountAsync(), "Three variants and their three records.");

                    // One more URI goes past the bound: the least recent one (/a) leaves the index and storage.
                    await SendVaryAcceptRequestAsync(pipeline, "/d");
                    await DrainVariantCapacityAsync(middleware, "/d");

                    Assert.AreEqual(3, middleware.VariantIndexCount);
                    CollectionAssert.Contains(storage.RemovedKeys, VariantRecordKey("/a"));
                    Assert.AreEqual(2, storage.RemovedKeys.Count, string.Join(", ", storage.RemovedKeys));
                    Assert.IsNotNull(await storage.GetAsync(VariantRecordKey("/b")));
                    Assert.AreEqual(6, await storage.GetCountAsync());
                }
                finally
                {
                    middleware.Dispose();
                }
            }).GetAwaiter().GetResult();
        }

        private static Task DrainVariantCapacityAsync(CacheInterceptor middleware, string path)
        {
            // Stores of different base keys run concurrently (#1387); draining after each request fixes the LRU order.
            return WaitUntilAsync(
                () => Task.FromResult(middleware.PendingMutationCount == 0),
                TimeSpan.FromSeconds(10),
                "Background cache mutations did not drain after " + path + ".");
        }

        // Forwards to a MemoryCacheStorage and records every removed key: a decorator (metrics, logging) the
        // interceptor cannot recognise by type.
        private sealed class RemoveCountingStorage : ICacheStorage
        {
            private readonly MemoryCacheStorage _inner;
            private readonly List<string> _removedKeys = new List<string>();

            internal RemoveCountingStorage(MemoryCacheStorage inner)
            {
                _inner = inner;
            }

            internal IReadOnlyList<string> RemovedKeys
            {
                get
                {
                    lock (_removedKeys)
                    {
                        return _removedKeys.ToArray();
                    }
                }
            }

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
                => _inner.GetAsync(key, cancellationToken);

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
                => _inner.SetAsync(key, entry, cancellationToken);

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                lock (_removedKeys)
                {
                    _removedKeys.Add(key);
                }

                return _inner.RemoveAsync(key, cancellationToken);
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
                => _inner.ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);
        }
    }
}
