using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    public partial class CacheInterceptorTests
    {
        [Test]
        public void CacheInterceptor_VariantIndex_StaysBoundedByMemoryStorageCapacity()
        {
            Task.Run(async () =>
            {
                var storage = new MemoryCacheStorage(maxEntries: 100);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });

                var headers = new HttpHeaders();
                headers.Set("Cache-Control", "max-age=60");
                var transport = new MockTransport(HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes("x"));
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                for (int i = 0; i < 10000; i++)
                {
                    var request = new UHttpRequest(
                        HttpMethod.GET,
                        new Uri("https://example.test/item/" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    await pipeline.ExecuteAsync(request, new RequestContext(request));
                }

                await WaitUntilAsync(
                    () => Task.FromResult(middleware.PendingMutationCount == 0),
                    TimeSpan.FromSeconds(30),
                    "Background cache stores did not drain.");

                Assert.AreEqual(10000, transport.RequestCount);
                Assert.LessOrEqual(middleware.VariantIndexCount, 100);
                Assert.LessOrEqual(await storage.GetCountAsync(), 100);
                middleware.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void CacheInterceptor_VariantIndex_EvictedVaryVariantIsRemovedFromStorage()
        {
            Task.Run(async () =>
            {
                var storage = new MemoryCacheStorage(maxEntries: 1000);
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                middleware.VariantIndexCapacity = 2;
                var transport = CreateVaryAcceptTransport();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);

                foreach (var path in new[] { "/a", "/b", "/c" })
                {
                    await SendVaryAcceptRequestAsync(pipeline, path);

                    // Stores of different base keys run concurrently (#1387). Draining after each request
                    // fixes the bucket order, so /a is the least recently used bucket when /c arrives.
                    await WaitUntilAsync(
                        () => Task.FromResult(middleware.PendingMutationCount == 0),
                        TimeSpan.FromSeconds(10),
                        "Background cache mutations did not drain after " + path + ".");
                }

                // The index dropped /a; its Vary entry and its variant record (#470) are removed from
                // storage too. /b and /c keep one variant and one record each.
                Assert.AreEqual(2, middleware.VariantIndexCount);
                Assert.IsNull(await storage.GetAsync(VariantRecordKey("/a")), "Evicted /a kept its record.");
                Assert.IsNotNull(await storage.GetAsync(VariantRecordKey("/b")), "/b lost its record.");
                Assert.IsNotNull(await storage.GetAsync(VariantRecordKey("/c")), "/c lost its record.");
                Assert.AreEqual(4, await storage.GetCountAsync());
                middleware.Dispose();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        // #1387: a bucket evicted by another base key's store while its own store is between the record
        // load and the register is created again by that register; its record must still be written.
        [Test]
        public void CacheInterceptor_VariantIndex_BucketEvictedDuringItsStoreKeepsVariantRecord()
        {
            Task.Run(async () =>
            {
                var storage = new HeldVariantSetStorage("GET https://example.test/a|");
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                middleware.VariantIndexCapacity = 2;
                var transport = CreateVaryAcceptTransport();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                try
                {
                    // /a loads its (missing) record, creates its bucket, and holds in SetAsync of its variant.
                    await SendVaryAcceptRequestAsync(pipeline, "/a");
                    await WaitUntilAsync(
                        () => Task.FromResult(storage.HeldSetStarted),
                        TimeSpan.FromSeconds(10),
                        "The /a store did not reach storage.");

                    await SendVaryAcceptRequestAsync(pipeline, "/b");
                    await WaitUntilAsync(
                        async () => await storage.GetAsync(VariantRecordKey("/b")) != null,
                        TimeSpan.FromSeconds(10),
                        "The /b store did not complete.");

                    // The third bucket evicts the least recently used one, /a, while its store is held.
                    await SendVaryAcceptRequestAsync(pipeline, "/c");
                    await WaitUntilAsync(
                        async () => await storage.GetAsync(VariantRecordKey("/c")) != null,
                        TimeSpan.FromSeconds(10),
                        "The /c store did not complete.");
                }
                finally
                {
                    storage.ReleaseHeldSet();
                }

                await WaitUntilAsync(
                    () => Task.FromResult(middleware.PendingMutationCount == 0),
                    TimeSpan.FromSeconds(10),
                    "Background cache mutations did not drain.");

                // The /a register re-created its bucket and evicted /b, the least recently used one then.
                // /a and /c keep one variant and one record each; /b leaves storage.
                Assert.AreEqual(2, middleware.VariantIndexCount);
                Assert.IsNotNull(await storage.GetAsync(storage.HeldKey), "/a lost its stored variant.");
                Assert.IsNotNull(await storage.GetAsync(VariantRecordKey("/a")), "/a's record does not list its variant.");
                Assert.IsNull(await storage.GetAsync(VariantRecordKey("/b")), "Evicted /b kept its record.");
                Assert.IsNotNull(await storage.GetAsync(VariantRecordKey("/c")), "/c lost its record.");
                Assert.AreEqual(4, await storage.GetCountAsync());
                middleware.Dispose();
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        private static MockTransport CreateVaryAcceptTransport()
        {
            return new MockTransport((req, ctx, ct) =>
            {
                var responseHeaders = new HttpHeaders();
                responseHeaders.Set("Cache-Control", "max-age=60");
                responseHeaders.Set("Vary", "Accept");
                return Task.FromResult(new UHttpResponse(
                    HttpStatusCode.OK,
                    responseHeaders,
                    Encoding.UTF8.GetBytes("payload"),
                    TimeSpan.Zero,
                    req));
            });
        }

        private static async Task SendVaryAcceptRequestAsync(TestInterceptorPipeline pipeline, string path)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test" + path));
            request.Headers.Set("Accept", "text/plain");
            await pipeline.ExecuteAsync(request, new RequestContext(request));
        }

        private static string VariantRecordKey(string path)
        {
            return CacheInterceptor.BuildVariantRecordKey("GET https://example.test" + path);
        }

        // Holds SetAsync of the first Vary variant under a key prefix until released; everything else
        // goes straight to a MemoryCacheStorage.
        private sealed class HeldVariantSetStorage : ICacheStorage, IDisposable
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage(maxEntries: 1000);
            private readonly TaskCompletionSource<object> _release =
                new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly string _heldPrefix;
            private string _heldKey;

            internal HeldVariantSetStorage(string heldPrefix)
            {
                _heldPrefix = heldPrefix;
            }

            internal string HeldKey => Volatile.Read(ref _heldKey);

            internal bool HeldSetStarted => HeldKey != null;

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                return _inner.GetAsync(key, cancellationToken);
            }

            public async Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                if (key.StartsWith(_heldPrefix, StringComparison.Ordinal)
                    && !CacheInterceptor.IsVariantRecordKey(key)
                    && Interlocked.CompareExchange(ref _heldKey, key, null) == null)
                {
                    await _release.Task.ConfigureAwait(false);
                }

                await _inner.SetAsync(key, entry, cancellationToken).ConfigureAwait(false);
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                return _inner.RemoveAsync(key, cancellationToken);
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
            {
                return _inner.ClearAsync(cancellationToken);
            }

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
            {
                return _inner.GetCountAsync(cancellationToken);
            }

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
            {
                return _inner.GetSizeAsync(cancellationToken);
            }

            internal void ReleaseHeldSet()
            {
                _release.TrySetResult(null);
            }

            public void Dispose()
            {
                _release.TrySetResult(null);
                _inner.Dispose();
            }
        }

        [Test]
        public void CacheInterceptor_Lifecycle_DisposeReleasesStoreQueuedBehindPendingMutation()
        {
            Task.Run(async () =>
            {
                var storage = new DelayedSetCacheStorage();
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                var uri = new Uri("https://example.test/held");
                const string baseKey = "GET https://example.test/held";
                var responseHeaders = new HttpHeaders();
                responseHeaders.Set("Cache-Control", "max-age=60");

                var first = new SegmentedBuffer();
                first.Write(Encoding.UTF8.GetBytes("first"));
                var second = new SegmentedBuffer();
                second.Write(Encoding.UTF8.GetBytes("second"));

                middleware.QueueStoreResponse(HttpMethod.GET, uri, new HttpHeaders(), baseKey, 200, responseHeaders, first);
                await WaitUntilAsync(
                    () => Task.FromResult(storage.SetStarted.IsSet),
                    TimeSpan.FromSeconds(10),
                    "First store did not reach storage.");

                // Queued behind the held store of the same base key.
                middleware.QueueStoreResponse(HttpMethod.GET, uri, new HttpHeaders(), baseKey, 200, responseHeaders, second);
                var token = middleware.BackgroundWorkToken;

                middleware.Dispose();

                await WaitUntilAsync(
                    () => Task.FromResult(IsSegmentedBufferDisposed(first) && IsSegmentedBufferDisposed(second)),
                    TimeSpan.FromSeconds(10),
                    "A pooled store body was not returned after Dispose.");
                await WaitUntilAsync(
                    () => Task.FromResult(middleware.PendingMutationCount == 0),
                    TimeSpan.FromSeconds(10),
                    "Pending mutations did not drain after Dispose.");

                Assert.IsTrue(token.IsCancellationRequested);
                Assert.Throws<ObjectDisposedException>(() => { var _ = token.WaitHandle; });
                storage.Dispose();
            }).GetAwaiter().GetResult();
        }

        private static bool IsSegmentedBufferDisposed(SegmentedBuffer buffer)
        {
            try
            {
                buffer.AsSequence();
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }
    }
}
