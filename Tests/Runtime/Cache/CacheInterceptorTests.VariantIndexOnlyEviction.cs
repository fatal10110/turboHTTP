using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    // #1593: under the automatic bound the variant index never removes from a storage that is not a MemoryCacheStorage;
    // an evicted URI's variants stay reachable through the persisted variant record (#470).
    public partial class CacheInterceptorTests
    {
        private const string VaryOrigin = "https://example.test";

        [Test]
        public void CacheInterceptor_VariantIndex_AutomaticBoundIsIndexOnlyForCustomStorageOnly()
        {
            using var memory = new MemoryCacheStorage(maxEntries: 10);
            using var inner = new MemoryCacheStorage(maxEntries: 10);
            using var custom = new GatedRemoveCountingStorage(inner);

            using var automaticCustom = new CacheInterceptor(new CachePolicy { Storage = custom });
            using var automaticMemory = new CacheInterceptor(new CachePolicy { Storage = memory });
            using var explicitCustom = new CacheInterceptor(new CachePolicy { Storage = custom, VariantIndexCapacity = 5 });

            Assert.IsTrue(automaticCustom.VariantEvictionIndexOnly);
            Assert.AreEqual(CacheInterceptor.DefaultVariantIndexCapacity, automaticCustom.VariantIndexCapacity);
            Assert.IsFalse(automaticMemory.VariantEvictionIndexOnly);
            Assert.IsFalse(explicitCustom.VariantEvictionIndexOnly);
        }

        [Test]
        public void CacheInterceptor_VariantIndex_AutomaticDefault_CustomStorageGetsNoRemovals()
        {
            Task.Run(async () =>
            {
                const int uriCount = CacheInterceptor.DefaultVariantIndexCapacity + 4;
                using var inner = new MemoryCacheStorage(maxEntries: 3 * uriCount);
                using var storage = new GatedRemoveCountingStorage(inner);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, CreateVaryAcceptTransport());
                try
                {
                    for (int i = 0; i < uriCount; i++)
                        await SendVaryRequestAsync(pipeline, "/item/" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), "text/plain");

                    await WaitUntilAsync(
                        () => Task.FromResult(middleware.PendingMutationCount == 0),
                        TimeSpan.FromSeconds(60),
                        "Background cache mutations did not drain.");

                    Assert.LessOrEqual(middleware.VariantIndexCount, CacheInterceptor.DefaultVariantIndexCapacity);
                    Assert.AreEqual(0, storage.RemovedKeys.Count, string.Join(", ", storage.RemovedKeys.Take(5)));
                    Assert.AreEqual(2 * uriCount, await storage.GetCountAsync(), "Every variant and its record stay.");
                }
                finally
                {
                    middleware.Dispose();
                }
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void CacheInterceptor_VariantIndex_IndexOnlyEviction_LookupAndInvalidationReachEveryVariant()
        {
            Task.Run(async () =>
            {
                using var inner = new MemoryCacheStorage(maxEntries: 100);
                using var storage = new GatedRemoveCountingStorage(inner);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                middleware.SetAutomaticVariantIndexCapacity(2);
                var transport = CreateVaryAcceptTransport();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                try
                {
                    await SendVaryRequestAsync(pipeline, "/a", "text/plain");
                    await DrainVariantCapacityAsync(middleware, "/a text/plain");
                    await SendVaryRequestAsync(pipeline, "/a", "application/json");
                    await DrainVariantCapacityAsync(middleware, "/a application/json");
                    foreach (var path in new[] { "/b", "/c" })
                    {
                        await SendVaryRequestAsync(pipeline, path, "text/plain");
                        await DrainVariantCapacityAsync(middleware, path);
                    }

                    // /a left the index; storage keeps its two variants and its record.
                    Assert.AreEqual(0, middleware.GetVariantCount(HttpMethod.GET, new Uri(VaryOrigin + "/a")));
                    Assert.AreEqual(2, middleware.VariantIndexCount);
                    Assert.AreEqual(0, storage.RemovedKeys.Count, string.Join(", ", storage.RemovedKeys));
                    Assert.AreEqual(7, await storage.GetCountAsync(), "/a: two variants and a record; /b, /c: one each.");

                    // Lookup finds both variants through the record.
                    await SendVaryRequestAsync(pipeline, "/a", "text/plain");
                    await SendVaryRequestAsync(pipeline, "/a", "application/json");
                    Assert.AreEqual(4, transport.RequestCount, "A variant of the evicted URI was not served from storage.");

                    // RFC 9111 section 4.4: the unsafe request invalidates every stored response of /a.
                    var post = new UHttpRequest(HttpMethod.POST, new Uri(VaryOrigin + "/a"));
                    await pipeline.ExecuteAsync(post, new RequestContext(post));
                    await DrainVariantCapacityAsync(middleware, "POST /a");

                    var removedA = storage.RemovedKeys.Where(k => k.StartsWith("GET " + VaryOrigin + "/a|", StringComparison.Ordinal)).ToArray();
                    CollectionAssert.Contains(removedA, VariantRecordKey("/a"));
                    Assert.IsNull(await storage.GetAsync(VariantRecordKey("/a")));
                    Assert.AreEqual(4, await storage.GetCountAsync(), "Only /b and /c stay.");

                    await SendVaryRequestAsync(pipeline, "/a", "text/plain");
                    await SendVaryRequestAsync(pipeline, "/a", "application/json");
                    Assert.AreEqual(7, transport.RequestCount, "An invalidated variant of /a was served.");
                }
                finally
                {
                    middleware.Dispose();
                }
            }).GetAwaiter().GetResult();
        }

        // #1387 under index-only eviction: other URIs push the index past its bound while /a's store of a second
        // variant is held in storage. The record of /a must still list both variants, so a restarted interceptor
        // finds them, and nothing is removed.
        [Test]
        public void CacheInterceptor_VariantIndex_IndexOnlyEviction_HeldStoreKeepsEveryVariantInTheRecord()
        {
            Task.Run(async () =>
            {
                using var inner = new MemoryCacheStorage(maxEntries: 100);
                using var storage = new GatedRemoveCountingStorage(inner);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                middleware.SetAutomaticVariantIndexCapacity(2);
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, CreateVaryAcceptTransport());
                try
                {
                    await SendVaryRequestAsync(pipeline, "/a", "text/plain");
                    await DrainVariantCapacityAsync(middleware, "/a text/plain");

                    // /a loads its record (one variant) and holds in SetAsync of its second variant.
                    storage.HoldNextVariantSet("GET " + VaryOrigin + "/a|");
                    await SendVaryRequestAsync(pipeline, "/a", "application/json");
                    await WaitUntilAsync(
                        () => Task.FromResult(storage.HeldSetStarted),
                        TimeSpan.FromSeconds(10),
                        "The /a store did not reach storage.");

                    // The third URI's register puts the index past its bound while /a's store is held.
                    foreach (var path in new[] { "/b", "/c" })
                    {
                        await SendVaryRequestAsync(pipeline, path, "text/plain");
                        await WaitUntilAsync(
                            async () => await storage.GetAsync(VariantRecordKey(path)) != null,
                            TimeSpan.FromSeconds(10),
                            "The " + path + " store did not complete.");
                    }
                }
                finally
                {
                    storage.ReleaseHeldSet();
                }

                await DrainVariantCapacityAsync(middleware, "the held store");
                Assert.LessOrEqual(middleware.VariantIndexCount, 2);
                Assert.AreEqual(0, storage.RemovedKeys.Count, string.Join(", ", storage.RemovedKeys));
                Assert.AreEqual(7, await storage.GetCountAsync(), "/a: two variants and a record; /b, /c: one each.");
                middleware.Dispose();

                // A new interceptor knows only the record. Both variants share one Vary signature, so a lookup finds
                // them either way; the unsafe-method invalidation (RFC 9111 section 4.4) reaches only what the record
                // lists by vary key, so it shows whether the record still lists both.
                var restartedTransport = CreateVaryAcceptTransport();
                using var restarted = new CacheInterceptor(new CachePolicy { Storage = storage });
                var restartedPipeline = new TestInterceptorPipeline(new[] { restarted }, restartedTransport);
                await SendVaryRequestAsync(restartedPipeline, "/a", "text/plain");
                await SendVaryRequestAsync(restartedPipeline, "/a", "application/json");
                Assert.AreEqual(0, restartedTransport.RequestCount, "A variant of /a was not served from storage.");

                var post = new UHttpRequest(HttpMethod.POST, new Uri(VaryOrigin + "/a"));
                await restartedPipeline.ExecuteAsync(post, new RequestContext(post));
                await DrainVariantCapacityAsync(restarted, "POST /a");
                Assert.AreEqual(4, await storage.GetCountAsync(), "The record of /a does not list every variant.");

                await SendVaryRequestAsync(restartedPipeline, "/a", "text/plain");
                await SendVaryRequestAsync(restartedPipeline, "/a", "application/json");
                Assert.AreEqual(3, restartedTransport.RequestCount, "An invalidated variant of /a was served.");
            }).GetAwaiter().GetResult();
        }

        // A bucket whose record write failed may list a variant the record misses: its eviction removes that variant,
        // so no stored response is left that invalidation cannot reach (RFC 9111 section 4.4).
        [Test]
        public void CacheInterceptor_VariantIndex_IndexOnlyEviction_RemovesVariantsOfAStaleRecord()
        {
            Task.Run(async () =>
            {
                using var inner = new MemoryCacheStorage(maxEntries: 100);
                using var storage = new GatedRemoveCountingStorage(inner);
                storage.FailRecordSet(VariantRecordKey("/a"));
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                middleware.SetAutomaticVariantIndexCapacity(2);
                var transport = CreateVaryAcceptTransport();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                try
                {
                    foreach (var path in new[] { "/a", "/b", "/c" })
                    {
                        await SendVaryRequestAsync(pipeline, path, "text/plain");
                        await DrainVariantCapacityAsync(middleware, path);
                    }

                    var removed = storage.RemovedKeys;
                    Assert.AreEqual(1, removed.Count, string.Join(", ", removed));
                    StringAssert.StartsWith("GET " + VaryOrigin + "/a|", removed[0]);
                    Assert.IsFalse(CacheInterceptor.IsVariantRecordKey(removed[0]));
                    Assert.AreEqual(4, await storage.GetCountAsync(), "Only /b and /c stay.");

                    await SendVaryRequestAsync(pipeline, "/a", "text/plain");
                    Assert.AreEqual(4, transport.RequestCount, "The removed /a variant was served.");
                }
                finally
                {
                    middleware.Dispose();
                }
            }).GetAwaiter().GetResult();
        }

        // A mutation that registers a variant and throws before its record write (here: the removal of the variant
        // the per-key bound evicted fails) leaves the record without the new variant. The bucket counts as stale, so
        // its index-only eviction removes that variant instead of leaving it beyond invalidation (RFC 9111 4.4).
        [Test]
        public void CacheInterceptor_VariantIndex_IndexOnlyEviction_RemovesVariantRegisteredBeforeAFailedRecordWrite()
        {
            Task.Run(async () =>
            {
                using var inner = new MemoryCacheStorage(maxEntries: 100);
                using var storage = new GatedRemoveCountingStorage(inner);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                middleware.SetAutomaticVariantIndexCapacity(2);
                middleware.MaxVariantsPerBaseKey = 1;
                var transport = CreateVaryAcceptTransport();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                try
                {
                    await SendVaryRequestAsync(pipeline, "/a", "text/plain");
                    await DrainVariantCapacityAsync(middleware, "/a text/plain");
                    storage.FailNextVariantRemove("GET " + VaryOrigin + "/a|");
                    await SendVaryRequestAsync(pipeline, "/a", "application/json");
                    await DrainVariantCapacityAsync(middleware, "/a application/json");

                    var firstVariant = storage.FailedRemoveKey;
                    Assert.IsNotNull(firstVariant, "The per-key eviction of the first /a variant did not run.");
                    Assert.AreEqual(3, await storage.GetCountAsync(), "/a: both variants and the record listing the first.");

                    foreach (var path in new[] { "/b", "/c" })
                    {
                        await SendVaryRequestAsync(pipeline, path, "text/plain");
                        await DrainVariantCapacityAsync(middleware, path);
                    }

                    var removed = storage.RemovedKeys;
                    Assert.AreEqual(2, removed.Count, string.Join(", ", removed));
                    Assert.AreEqual(firstVariant, removed[0]);
                    StringAssert.StartsWith("GET " + VaryOrigin + "/a|", removed[1]);
                    Assert.AreNotEqual(firstVariant, removed[1]);
                    Assert.IsFalse(CacheInterceptor.IsVariantRecordKey(removed[1]));
                    Assert.AreEqual(6, await storage.GetCountAsync(), "/a: the first variant and its record; /b, /c: two each.");

                    // RFC 9111 section 4.4: the record still lists the first variant, so invalidation reaches it.
                    var post = new UHttpRequest(HttpMethod.POST, new Uri(VaryOrigin + "/a"));
                    await pipeline.ExecuteAsync(post, new RequestContext(post));
                    await DrainVariantCapacityAsync(middleware, "POST /a");
                    Assert.AreEqual(4, await storage.GetCountAsync(), "Only /b and /c stay.");
                }
                finally
                {
                    middleware.Dispose();
                }
            }).GetAwaiter().GetResult();
        }

        private static async Task SendVaryRequestAsync(TestInterceptorPipeline pipeline, string path, string accept)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri(VaryOrigin + path));
            request.Headers.Set("Accept", accept);
            await pipeline.ExecuteAsync(request, new RequestContext(request));
        }

        // A custom storage over a MemoryCacheStorage: records every removed key, can hold the next SetAsync of a
        // Vary variant under a key prefix until released, can fail SetAsync of one record key, and can fail the next
        // RemoveAsync of a variant under a key prefix.
        private sealed class GatedRemoveCountingStorage : ICacheStorage, IDisposable
        {
            private readonly MemoryCacheStorage _inner;
            private readonly List<string> _removedKeys = new List<string>();
            private readonly TaskCompletionSource<object> _release =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            private string _heldPrefix;
            private string _heldKey;
            private string _failingRecordKey;
            private string _failRemovePrefix;
            private string _failedRemoveKey;

            internal GatedRemoveCountingStorage(MemoryCacheStorage inner)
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

            internal bool HeldSetStarted => Volatile.Read(ref _heldKey) != null;

            internal void HoldNextVariantSet(string prefix)
            {
                Volatile.Write(ref _heldPrefix, prefix);
            }

            internal void ReleaseHeldSet()
            {
                _release.TrySetResult(null);
            }

            internal string FailedRemoveKey => Volatile.Read(ref _failedRemoveKey);

            // Fails the next RemoveAsync of a non-record key under the prefix (after recording it as removed).
            internal void FailNextVariantRemove(string prefix)
            {
                Volatile.Write(ref _failRemovePrefix, prefix);
            }

            internal void FailRecordSet(string recordKey)
            {
                Volatile.Write(ref _failingRecordKey, recordKey);
            }

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
                => _inner.GetAsync(key, cancellationToken);

            public async Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                if (string.Equals(key, Volatile.Read(ref _failingRecordKey), StringComparison.Ordinal))
                    throw new IOException("Simulated record write failure.");

                var heldPrefix = Volatile.Read(ref _heldPrefix);
                if (heldPrefix != null
                    && key.StartsWith(heldPrefix, StringComparison.Ordinal)
                    && !CacheInterceptor.IsVariantRecordKey(key)
                    && Interlocked.CompareExchange(ref _heldKey, key, null) == null)
                {
                    await _release.Task.ConfigureAwait(false);
                }

                await _inner.SetAsync(key, entry, cancellationToken).ConfigureAwait(false);
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                lock (_removedKeys)
                {
                    _removedKeys.Add(key);
                }

                var failPrefix = Volatile.Read(ref _failRemovePrefix);
                if (failPrefix != null
                    && key.StartsWith(failPrefix, StringComparison.Ordinal)
                    && !CacheInterceptor.IsVariantRecordKey(key)
                    && Interlocked.CompareExchange(ref _failRemovePrefix, null, failPrefix) == failPrefix)
                {
                    Volatile.Write(ref _failedRemoveKey, key);
                    throw new IOException("Simulated variant removal failure.");
                }

                return _inner.RemoveAsync(key, cancellationToken);
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
                => _inner.ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);

            public void Dispose()
            {
                _release.TrySetResult(null);
            }
        }
    }
}
