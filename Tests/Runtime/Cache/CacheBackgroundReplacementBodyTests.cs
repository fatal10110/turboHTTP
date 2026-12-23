using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// #464: a stale-while-revalidate revalidation reads the answer's body only while the cache collects it. Any other
    /// body is disposed unread, so the transport returns the connection or closes it.
    /// </summary>
    [TestFixture]
    public sealed class CacheBackgroundReplacementBodyTests
    {
        private const long BodyLimit = 64 * 1024;
        private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(10);

        [TestCase(200, "no-store", null, long.MaxValue, TestName = "NoStoreReplacement_IsNotRead")]
        [TestCase(200, "no-store", 1000L, long.MaxValue, TestName = "NoStoreReplacementWithLength_IsNotRead")]
        [TestCase(503, "max-age=60", null, long.MaxValue, TestName = "ServerErrorBody_IsNotRead")]
        [TestCase(404, "no-store", null, long.MaxValue, TestName = "NoStoreNotFoundBody_IsNotRead")]
        [TestCase(200, "max-age=60", BodyLimit + 1, long.MaxValue, TestName = "ReplacementAbovePolicyLimit_IsNotRead")]
        [TestCase(200, "max-age=60", 101L, 100L, TestName = "ReplacementAboveStorageLimit_IsNotRead")]
        public void UnstoredAnswer(int statusCode, string cacheControl, long? length, long storageLimit)
        {
            AssertAsync.Run(async () =>
            {
                var body = new EndlessBody(length);
                await RevalidateInBackgroundAsync(statusCode, cacheControl, body, storageLimit);

                Assert.AreEqual(0, body.ReadCount, "A body nobody stores was downloaded.");
                Assert.AreEqual(1, body.DisposeCount);
                Assert.AreEqual(0, body.AbortCount, "The transport decides whether the connection can be reused.");
            });
        }

        [TestCase(long.MaxValue, BodyLimit, TestName = "ReplacementGrowingPastPolicyLimit_IsAbortedThere")]
        [TestCase(20 * 1024L, 20 * 1024L, TestName = "ReplacementGrowingPastStorageLimit_IsAbortedThere")]
        public void ReplacementOfUnknownLength(long storageLimit, long effectiveLimit)
        {
            AssertAsync.Run(async () =>
            {
                var body = new EndlessBody(null);
                await RevalidateInBackgroundAsync(200, "max-age=60", body, storageLimit);

                Assert.Greater(body.BytesRead, effectiveLimit);
                Assert.LessOrEqual(body.BytesRead, effectiveLimit + body.LargestRead, "Reading went on past the limit.");
                Assert.AreEqual(1, body.AbortCount);
            });
        }

        private static async Task RevalidateInBackgroundAsync(
            int statusCode,
            string cacheControl,
            EndlessBody body,
            long storageLimit)
        {
            using var cache = new CacheInterceptor(new CachePolicy
            {
                Storage = new LimitedCacheStorage(storageLimit),
                MaxCacheableResponseBodyBytes = BodyLimit
            });
            int calls = 0;
            DispatchFunc transport = async (request, handler, context, cancellationToken) =>
            {
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                handler.OnRequestStart(request, context);
                if (Interlocked.Increment(ref calls) == 1)
                {
                    headers.Set("Cache-Control", "max-age=0, stale-while-revalidate=60");
                    await handler.OnResponseStartAsync(200, headers, new MockResponseBodySource(new byte[5]), context);
                    return;
                }

                headers.Set("Cache-Control", cacheControl);
                await handler.OnResponseStartAsync(statusCode, headers, body, context);
            };

            var pipeline = cache.Wrap(transport);
            for (int i = 0; i < 2; i++)
            {
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/background-body"));
                var consumer = new CacheStorePathConsumer();
                await pipeline(request, consumer, new RequestContext(request), CancellationToken.None);
                Assert.AreEqual(5, consumer.BytesRead, "Both requests get the stored body.");
                await WaitForBackgroundWorkAsync(cache);
            }

            Assert.AreEqual(2, calls, "The second request started a background revalidation.");
        }

        private static async Task WaitForBackgroundWorkAsync(CacheInterceptor cache)
        {
            var deadline = DateTime.UtcNow + WaitBound;
            while (cache.BackgroundRevalidationCount != 0 || cache.BackgroundWorkCount != 0)
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail("Background work did not finish.");
                await Task.Yield();
            }
        }

        /// <summary>A streamed body that never ends: only its consumer can stop the download.</summary>
        private sealed class EndlessBody : IResponseBodySource
        {
            private int _readCount;
            private int _disposeCount;
            private int _abortCount;
            private long _bytesRead;
            private int _largestRead;

            internal EndlessBody(long? length)
            {
                Length = length;
            }

            internal int ReadCount => Volatile.Read(ref _readCount);

            internal int DisposeCount => Volatile.Read(ref _disposeCount);

            internal int AbortCount => Volatile.Read(ref _abortCount);

            internal long BytesRead => Interlocked.Read(ref _bytesRead);

            internal int LargestRead => Volatile.Read(ref _largestRead);

            public long? Length { get; }

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                if (Volatile.Read(ref _abortCount) != 0)
                    throw new ObjectDisposedException(nameof(EndlessBody));

                Interlocked.Increment(ref _readCount);
                Interlocked.Add(ref _bytesRead, destination.Length);
                Volatile.Write(ref _largestRead, Math.Max(LargestRead, destination.Length));
                return new ValueTask<int>(destination.Length);
            }

            public ValueTask DrainAsync(CancellationToken ct) => throw new NotSupportedException();

            public void Abort() => Interlocked.Increment(ref _abortCount);

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
                => new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposeCount);
                return default;
            }
        }
    }
}
