#if NETCOREAPP
using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// Managed bytes one 2xx response costs through <see cref="CacheStoringHandler"/> (#492), the background store
    /// included: counted across threads by <see cref="FlowAllocations"/>, because the store runs on the thread pool
    /// (#1854).
    /// </summary>
    [TestFixture]
    public sealed class CacheStorePathAllocationTests
    {
        private const int BodyBytes = 1024 * 1024;
        private const int WarmupRuns = 5;
        private const int Rounds = 15;
        private static readonly byte[] s_body = new byte[BodyBytes];

        [TestCase(null, false, TestName = "NotStorable_NoFreshness_Streamed_AllocatesNoBody")]
        [TestCase(null, true, TestName = "NotStorable_NoFreshness_Buffered_AllocatesNoBody")]
        [TestCase("no-store", false, TestName = "NotStorable_NoStore_Streamed_AllocatesNoBody")]
        [TestCase("no-store", true, TestName = "NotStorable_NoStore_Buffered_AllocatesNoBody")]
        public void NotStorable_AllocatesNoBody(string cacheControl, bool buffered)
        {
            var bytes = Measure(cacheControl, buffered);

            Assert.Less(bytes, 16 * 1024, "A response the headers rule out paid for a copy of its body.");
        }

        [TestCase(false, TestName = "Storable_KnownLength_Streamed_AllocatesOneBody")]
        [TestCase(true, TestName = "Storable_KnownLength_Buffered_AllocatesOneBody")]
        public void Storable_AllocatesOneBody(bool buffered)
        {
            var bytes = Measure("max-age=60", buffered);

            Assert.GreaterOrEqual(bytes, BodyBytes, "The stored entry owns its body.");
            Assert.Less(bytes, BodyBytes + 32 * 1024, "The stored body is one exact-size array.");
        }

        // A peer may announce any length up to the storage limit: nothing is allocated for it before a byte arrives.
        [Test]
        public void AnnouncedLength_AllocatesNothingBeforeTheFirstByte()
        {
            using var cache = new CacheInterceptor(new CachePolicy { Storage = new MemoryCacheStorage() });

            var bytes = ThreadAllocations.PerRun(() =>
            {
                using var accumulator = cache.CreateStreamingAccumulator(BodyBytes);
                accumulator.Write(ReadOnlySpan<byte>.Empty);
            });

            Assert.Less(bytes, 256);
        }

        private static long Measure(string cacheControl, bool buffered)
        {
            var smallest = long.MaxValue;
            AssertAsync.Run(async () =>
            {
                var flow = FlowAllocations.Start();
                using var cache = new CacheInterceptor(new CachePolicy { Storage = new MemoryCacheStorage() });
                for (var run = 0; run < WarmupRuns + Rounds; run++)
                {
                    var bytes = await RunOnceAsync(flow, cache, cacheControl, buffered);
                    if (run >= WarmupRuns)
                        smallest = Math.Min(smallest, bytes);
                }
            });
            TestContext.Out.WriteLine(
                "cache_store_path cache-control=" + (cacheControl ?? "(none)") +
                " body=" + (buffered ? "buffered" : "streamed") +
                " body_bytes=" + BodyBytes + " managed_bytes=" + smallest);
            return smallest;
        }

        private static async Task<long> RunOnceAsync(
            FlowAllocations flow, CacheInterceptor cache, string cacheControl, bool buffered)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "application/json");
            if (cacheControl != null)
                headers.Set("Cache-Control", cacheControl);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/allocations"));
            var context = new RequestContext(request);
            var body = new MockResponseBodySource(
                new[] { (ReadOnlyMemory<byte>)s_body },
                BodyBytes,
                HttpHeaders.Empty,
                exposeBufferedData: buffered);
            var consumer = new CacheStorePathConsumer(16 * 1024) { Record = false };

            var start = flow.Read();
            var handler = new CacheStoringHandler(consumer, cache, request, "GET https://example.test/allocations");
            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(200, headers, body, context);
            CacheStorePathConsumer.WaitForStores(cache);
            var allocated = flow.Read() - start;

            Assert.AreEqual(BodyBytes, consumer.BytesRead);
            return allocated;
        }
    }
}
#endif
