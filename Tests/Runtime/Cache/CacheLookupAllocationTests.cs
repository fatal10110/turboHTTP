#if NETCOREAPP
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
    /// <summary>
    /// Managed bytes of a cache lookup (#468), of a hit and of a stored miss (#488). Header costs are read as the
    /// difference between a response with many fields and one with few, divided by what one copy of the same fields
    /// costs, so everything that does not depend on the headers cancels out.
    /// </summary>
    [TestFixture]
    public sealed class CacheLookupAllocationTests
    {
        private const string BaseKey = "GET https://example.test/allocations";
        private const int FewFields = 3;
        private const int ManyFields = 15;
        private static readonly TimeSpan HoldBound = TimeSpan.FromSeconds(10);
        private static readonly Uri Resource = new Uri("https://example.test/allocations");
        private static readonly DateTime Now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        [TestCase(null, TestName = "SignatureLookup_UnvariedEntry_AllocatesNothing")]
        [TestCase("Accept", TestName = "SignatureLookup_VaryEntry_AllocatesNothing")]
        public void SignatureLookup_AllocatesNothing(string vary)
        {
            using var cache = CreateCache();
            Store(cache, vary, FewFields);
            Assert.AreEqual(1, cache.GetSignatureSnapshot(BaseKey, out _).Length);

            var bytes = ThreadAllocations.PerRun(() => cache.GetSignatureSnapshot(BaseKey, out _));

            TestContext.Out.WriteLine(
                "cache_signature_lookup vary=" + (vary ?? "(none)") + " managed_bytes=" + bytes);
            Assert.AreEqual(0, bytes);
        }

        [Test]
        public void Hit_CopiesTheStoredHeadersOnce()
        {
            var few = MeasureHit(FewFields);
            var many = MeasureHit(ManyFields);
            var copies = (double)(many - few) / HeaderCopyDifference();

            TestContext.Out.WriteLine(
                "cache_hit fields=" + ManyFields + " managed_bytes=" + many + " fields=" + FewFields +
                " managed_bytes=" + few + " header_copies=" + copies.ToString("F2"));
            Assert.Less(copies, 1.5, "A hit copied the stored headers more than once.");
        }

        // The copies a store needs: one the decision strips (#492), one taken before the consumer sees the headers
        // (#61), which becomes the entry's, and the storage's own.
        [TestCase(false, TestName = "StoredMiss_Streamed_CopiesTheHeadersThreeTimes")]
        [TestCase(true, TestName = "StoredMiss_Buffered_CopiesTheHeadersThreeTimes")]
        public void StoredMiss_CopiesTheHeadersThreeTimes(bool buffered)
        {
            var few = MeasureStoredMiss(FewFields, buffered);
            var many = MeasureStoredMiss(ManyFields, buffered);
            var copies = (double)(many - few) / HeaderCopyDifference();

            TestContext.Out.WriteLine(
                "cache_stored_miss body=" + (buffered ? "buffered" : "streamed") + " fields=" + ManyFields +
                " managed_bytes=" + many + " fields=" + FewFields + " managed_bytes=" + few +
                " header_copies=" + copies.ToString("F2"));
            Assert.Less(copies, 3.5, "A stored response paid for redundant header copies.");
        }

        private static long MeasureHit(int fields)
        {
            using var cache = CreateCache();
            Store(cache, vary: null, fields);
            var request = new UHttpRequest(HttpMethod.GET, Resource);
            var consumer = new HeadersOnlyConsumer();
            var dispatch = cache.Wrap(static (_, _, _, _) => throw new AssertionException("The lookup missed."));

            return ThreadAllocations.PerRun(() =>
            {
                var hit = dispatch(request, consumer, new RequestContext(request), CancellationToken.None);
                if (!hit.IsCompletedSuccessfully)
                    throw new AssertionException("The hit did not complete synchronously: " + hit.Exception);
            });
        }

        private static long MeasureStoredMiss(int fields, bool buffered)
        {
            var smallest = long.MaxValue;
            AssertAsync.Run(async () =>
            {
                var flow = FlowAllocations.Start(); // the store runs on the thread pool (#1854)
                // #1733: a store that finished before the interceptor checked it takes a cheaper path (no
                // background-work tracking), so every run holds its store until the response callback has returned.
                using var storage = new HeldSetStorage();
                using var cache = CreateCache(storage);
                for (var run = 0; run < 40; run++)
                {
                    var headers = Fields(vary: null, fields);
                    var request = new UHttpRequest(HttpMethod.GET, Resource);
                    var context = new RequestContext(request);
                    var body = new MockResponseBodySource(
                        new[] { (ReadOnlyMemory<byte>)new byte[4] },
                        4,
                        HttpHeaders.Empty,
                        exposeBufferedData: buffered);
                    var consumer = new CacheStorePathConsumer { Record = false };
                    storage.Hold();

                    var start = flow.Read();
                    var handler = new CacheStoringHandler(consumer, cache, request, BaseKey);
                    handler.OnRequestStart(request, context);
                    await handler.OnResponseStartAsync(200, headers, body, context);
                    var inFlight = cache.PendingMutationCount;
                    storage.Release();
                    CacheStorePathConsumer.WaitForStores(cache);
                    var allocated = flow.Read() - start;

                    Assert.AreEqual(1, inFlight, "The store was not held until the response callback returned.");
                    if (run >= 10)
                        smallest = Math.Min(smallest, allocated);
                }
            });
            return smallest;
        }

        private static long HeaderCopyDifference()
        {
            var few = Fields(vary: null, FewFields);
            var many = Fields(vary: null, ManyFields);
            return CopyBytes(many) - CopyBytes(few);
        }

        private static long CopyBytes(HttpHeaders source)
        {
            return ThreadAllocations.PerRun(() => source.Clone());
        }

        private static CacheInterceptor CreateCache(ICacheStorage storage = null)
        {
            var policy = new CachePolicy { Storage = storage ?? new MemoryCacheStorage(), AddXCacheHeader = false };
            return new CacheInterceptor(policy)
            {
                UtcNowProvider = static () => Now
            };
        }

        private static void Store(CacheInterceptor cache, string vary, int fields)
        {
            var body = new SegmentedBuffer();
            body.Write(Encoding.UTF8.GetBytes("payload"));
            cache.QueueStoreResponse(
                HttpMethod.GET,
                Resource,
                new HttpHeaders(),
                BaseKey,
                (int)HttpStatusCode.OK,
                Fields(vary, fields),
                body);
            CacheStorePathConsumer.WaitForStores(cache);
        }

        private static HttpHeaders Fields(string vary, int count)
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", "max-age=3600");
            headers.Set("Date", Now.ToString("r"));
            headers.Set("Age", "0");
            if (vary != null)
                headers.Set("Vary", vary);
            for (var i = headers.Count; i < count; i++)
                headers.Set("X-Field-" + i, "value-" + i);
            return headers;
        }

        /// <summary>
        /// A <see cref="MemoryCacheStorage"/> whose store cannot finish between <see cref="Hold"/> and
        /// <see cref="Release"/>. It blocks the store's thread-pool thread rather than returning a pending task: a
        /// pending task would allocate differently when the release came before the store awaited it.
        /// </summary>
        private sealed class HeldSetStorage : ICacheStorage, IDisposable
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage();
            private readonly ManualResetEventSlim _released = new ManualResetEventSlim(initialState: true);

            internal void Hold()
            {
                _released.Reset();
            }

            internal void Release()
            {
                _released.Set();
            }

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                return _released.Wait(HoldBound)
                    ? _inner.SetAsync(key, entry, cancellationToken)
                    : Task.FromException(new TimeoutException("The held store was not released."));
            }

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                return _inner.GetAsync(key, cancellationToken);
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

            public void Dispose()
            {
                // A run that failed before its release must not leave the store's thread blocked.
                _released.Set();
                _released.Dispose();
                _inner.Dispose();
            }
        }

        private sealed class HeadersOnlyConsumer : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                throw error;
            }
        }
    }
}
#endif
