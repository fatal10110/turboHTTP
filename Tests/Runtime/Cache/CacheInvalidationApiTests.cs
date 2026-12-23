using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// #498: <see cref="CacheInterceptor.InvalidateAsync"/> and <see cref="CacheInterceptor.ClearAsync"/>, ordered with
    /// the stores of the interceptor.
    /// </summary>
    [TestFixture]
    public sealed class CacheInvalidationApiTests
    {
        private const string Profile = "https://example.test/profile";
        private const string Other = "https://example.test/other";
        private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(10);

        [Test]
        public void InvalidateAsync_RemovesEveryVariantOfTheUri_AndLeavesOtherUris()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new Fixture(new CachePolicy { CacheHeadRequests = true });
                await fixture.SendAsync(Profile, "gzip");
                await fixture.SendAsync(Profile, "br");
                await fixture.SendAsync(Profile, "gzip", HttpMethod.HEAD);
                await fixture.SendAsync(Other, "gzip");
                await fixture.SendAsync(Profile + "?tab=1", "gzip");
                Assert.AreEqual(5, fixture.OriginCalls);

                await fixture.Cache.InvalidateAsync(new Uri("HTTPS://EXAMPLE.test:443/profile#top"));

                Assert.AreEqual(4, await fixture.Storage.GetCountAsync(), "A variant and a record for each other URI.");
                await fixture.SendAsync(Other, "gzip");
                await fixture.SendAsync(Profile + "?tab=1", "gzip");
                Assert.AreEqual(5, fixture.OriginCalls, "The other URIs are still cached.");
                await fixture.SendAsync(Profile, "gzip");
                await fixture.SendAsync(Profile, "br");
                await fixture.SendAsync(Profile, "gzip", HttpMethod.HEAD);
                Assert.AreEqual(8, fixture.OriginCalls, "No variant of the URI is left.");
                await fixture.SendAsync(Profile, "br");
                Assert.AreEqual(8, fixture.OriginCalls, "A response requested after the invalidation is stored.");
            });
        }

        [Test]
        public void InvalidateAsync_AfterARestart_RemovesTheRecordedVariants()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var first = new Fixture(new CachePolicy { Storage = storage });
                await first.SendAsync(Profile, "gzip");
                await first.SendAsync(Profile, "br");
                await first.Cache.DisposeAsync();

                var second = new Fixture(new CachePolicy { Storage = storage });
                await second.Cache.InvalidateAsync(new Uri(Profile));

                Assert.AreEqual(0, await storage.GetCountAsync());
            });
        }

        [Test]
        public void InvalidateAsync_CoversEveryPartition()
        {
            AssertAsync.Run(async () =>
            {
                string user = null;
                var fixture = new Fixture(new CachePolicy { PartitionKeyProvider = _ => user });
                foreach (var name in new[] { null, "alice", "bob" })
                {
                    user = name;
                    await fixture.SendAsync(Profile, "gzip");
                    await fixture.SendAsync(Other, "gzip");
                }

                await fixture.Cache.InvalidateAsync(new Uri(Profile));

                foreach (var name in new[] { null, "alice", "bob" })
                {
                    user = name;
                    var calls = fixture.OriginCalls;
                    await fixture.SendAsync(Other, "gzip");
                    Assert.AreEqual(calls, fixture.OriginCalls, "Other URIs stay cached.");
                    await fixture.SendAsync(Profile, "gzip");
                    Assert.AreEqual(calls + 1, fixture.OriginCalls, "Partition " + (name ?? "(shared)") + " kept its entry.");
                }
            });
        }

        // The index is bounded: the bucket of the oldest URI is gone, its unvaried entry is still in the storage.
        [Test]
        public void InvalidateAsync_CoversAPartitionedEntryWhoseIndexBucketWasEvicted()
        {
            AssertAsync.Run(async () =>
            {
                var policy = new CachePolicy { PartitionKeyProvider = _ => "alice", VariantIndexCapacity = 2 };
                var fixture = new Fixture(policy) { Vary = null };
                await fixture.SendAsync(Profile, "gzip");
                for (int i = 0; i < 3; i++)
                    await fixture.SendAsync(Other + i, "gzip");
                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(4, fixture.OriginCalls, "The entry is served without its bucket.");

                await fixture.Cache.InvalidateAsync(new Uri(Profile));

                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(5, fixture.OriginCalls, "The invalidated entry was served.");
                await fixture.SendAsync(Profile, "gzip");
                await fixture.SendAsync(Other + 0, "gzip");
                Assert.AreEqual(5, fixture.OriginCalls, "The new response and the other URIs are cached.");
            });
        }

        [TestCase(null)]
        [TestCase("Accept-Encoding")]
        public void InvalidateAsync_CoversAPartitionedEntryServedAfterARestart(string vary)
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                await StoreWithEarlierInterceptorAsync(storage, vary);
                var fixture = new Fixture(Partitioned(storage)) { Vary = vary };
                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(0, fixture.OriginCalls);

                await fixture.Cache.InvalidateAsync(new Uri(Profile));

                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(1, fixture.OriginCalls, "The invalidated entry was served.");
                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(1, fixture.OriginCalls, "The new response is cached.");
            });
        }

        [Test]
        public void InvalidateAsync_LateNotModified_DoesNotBringAPartitionedEntryBack()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                await StoreWithEarlierInterceptorAsync(storage, vary: null, cacheControl: "no-cache");
                var fixture = new Fixture(Partitioned(storage))
                {
                    Vary = null,
                    CacheControl = "no-cache",
                    HoldOrigin = NewSignal()
                };
                var revalidation = fixture.SendAsync(Profile, "gzip");
                await WithinBoundAsync(fixture.OriginReached.Task);

                await fixture.Cache.InvalidateAsync(new Uri(Profile));
                fixture.HoldOrigin.SetResult(null);
                await WithinBoundAsync(revalidation);

                Assert.AreEqual(1, fixture.ConditionalCalls);
                Assert.AreEqual(0, await storage.GetCountAsync(), "The 304 refreshed the invalidated entry.");
                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(1, fixture.ConditionalCalls, "The invalidated entry was used again.");
            });
        }

        // The table of invalidation times is bounded; unsafe requests to other URIs overflow it.
        [Test]
        public void InvalidateAsync_OutlivesATableOverflow_WhichKeepsOtherPartitionedEntries()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                await StoreWithEarlierInterceptorAsync(storage, vary: null);
                var fixture = new Fixture(Partitioned(storage)) { Vary = null };
                await fixture.Cache.InvalidateAsync(new Uri(Profile));
                await fixture.SendAsync(Other, "gzip");

                // Each records GET and HEAD in the shared and in alice's partition.
                for (int i = 0; i <= CacheInterceptor.MaxTrackedInvalidations / 4; i++)
                    await fixture.SendAsync(Other + i, "gzip", HttpMethod.POST);

                await fixture.Cache.InvalidateAsync(new Uri(Other + 0));

                var calls = fixture.OriginCalls;
                await fixture.SendAsync(Other, "gzip");
                Assert.AreEqual(calls, fixture.OriginCalls, "Unsafe requests to other URIs dropped the entry.");
                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(calls + 1, fixture.OriginCalls, "The invalidated entry was served.");
            });
        }

        [TestCase(false, false, TestName = "InvalidateAsync_DropsTheStoreOfAnEarlierRequest")]
        [TestCase(false, true, TestName = "InvalidateAsync_DropsTheStoreOfAnEarlierRequestOfAnUnseenPartition")]
        [TestCase(true, false, TestName = "ClearAsync_DropsTheStoreOfAnEarlierRequest")]
        public void RequestInFlight(bool clear, bool partitioned)
        {
            AssertAsync.Run(async () =>
            {
                var policy = new CachePolicy();
                if (partitioned)
                    policy.PartitionKeyProvider = _ => "alice";
                var fixture = new Fixture(policy) { HoldOrigin = NewSignal() };
                var inFlight = fixture.SendAsync(Profile, "gzip");
                await WithinBoundAsync(fixture.OriginReached.Task);

                await (clear ? fixture.Cache.ClearAsync() : fixture.Cache.InvalidateAsync(new Uri(Profile)));
                fixture.HoldOrigin.SetResult(null);
                await WithinBoundAsync(inFlight);

                Assert.AreEqual(0, await fixture.Storage.GetCountAsync(), "An older response came back into the cache.");
                await fixture.SendAsync(Profile, "gzip");
                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(2, fixture.OriginCalls, "A later response is stored.");
            });
        }

        [Test]
        public void ClearAsync_RemovesEverything_AndTheCacheKeepsWorking()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new Fixture(new CachePolicy());
                await fixture.SendAsync(Profile, "gzip");
                await fixture.SendAsync(Other, "br");

                await fixture.Cache.ClearAsync();

                Assert.AreEqual(0, await fixture.Storage.GetCountAsync());
                Assert.AreEqual(0, fixture.Cache.VariantIndexCount);
                Assert.AreEqual(0, fixture.Cache.PendingMutationCount);
                await fixture.SendAsync(Profile, "gzip");
                await fixture.SendAsync(Profile, "gzip");
                Assert.AreEqual(3, fixture.OriginCalls);
                Assert.AreEqual(2, await fixture.Storage.GetCountAsync(), "The variant and its record.");
            });
        }

        [Test]
        public void ClearAsync_WaitsForARunningStore_AndLaterRequestsWaitForTheClear()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new GatedStorage { HoldSet = NewSignal(), HoldClear = NewSignal() };
                var fixture = new Fixture(new CachePolicy { Storage = storage }) { DrainAfterSend = false };
                await fixture.SendAsync(Profile, "gzip");
                await WithinBoundAsync(storage.SetReached.Task);

                var clear = fixture.Cache.ClearAsync();
                Assert.IsFalse(storage.ClearReached.Task.IsCompleted, "The store in progress would survive the clear.");
                storage.HoldSet.SetResult(null);
                await WithinBoundAsync(storage.ClearReached.Task);

                var laterSame = fixture.SendAsync(Profile, "gzip");
                var laterOther = fixture.SendAsync(Other, "gzip");
                Assert.AreEqual(1, fixture.OriginCalls, "A lookup did not wait for the clear.");
                Assert.IsFalse(clear.IsCompleted);
                storage.HoldClear.SetResult(null);
                await WithinBoundAsync(clear);
                await WithinBoundAsync(Task.WhenAll(laterSame, laterOther));
                await fixture.DrainAsync();

                Assert.AreEqual(3, fixture.OriginCalls);
                Assert.AreEqual(4, await storage.GetCountAsync(), "Only the two later responses, each with its record.");
            });
        }

        [Test]
        public void CancelledWait_StillInvalidates()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new GatedStorage { HoldClear = NewSignal() };
                var fixture = new Fixture(new CachePolicy { Storage = storage });
                await fixture.SendAsync(Profile, "gzip");
                using var cancellation = new CancellationTokenSource();

                var clear = fixture.Cache.ClearAsync(cancellation.Token);
                cancellation.Cancel();
                Assert.IsInstanceOf<OperationCanceledException>(await CatchAsync(WithinBoundAsync(clear)));
                storage.HoldClear.SetResult(null);
                await fixture.DrainAsync();

                Assert.AreEqual(0, await storage.GetCountAsync());
            });
        }

        [Test]
        public void StorageFailure_ReachesTheCaller_AfterEveryRemovalWasAttempted()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new GatedStorage();
                var fixture = new Fixture(new CachePolicy { Storage = storage });
                await fixture.SendAsync(Profile, "gzip");
                await fixture.SendAsync(Profile, "br");

                storage.FailuresLeft = 1;
                Assert.IsInstanceOf<InvalidOperationException>(
                    await CatchAsync(fixture.Cache.InvalidateAsync(new Uri(Profile))));
                Assert.AreEqual(0, await storage.GetCountAsync(), "Only the first removal, of the unvaried key, failed.");

                storage.FailuresLeft = 1;
                Assert.IsInstanceOf<InvalidOperationException>(await CatchAsync(fixture.Cache.ClearAsync()));
                await fixture.Cache.ClearAsync();
                Assert.AreEqual(0, fixture.Cache.PendingMutationCount, "A failed clear does not block the cache.");
            });
        }

        [Test]
        public void InvalidArguments_AndDisposedInterceptor_Throw()
        {
            var cache = new CacheInterceptor(new CachePolicy());
            Assert.Throws<ArgumentNullException>(() => cache.InvalidateAsync(null));
            Assert.Throws<ArgumentException>(() => cache.InvalidateAsync(new Uri("/profile", UriKind.Relative)));
            var cancelled = new CancellationToken(true);
            Assert.IsTrue(cache.InvalidateAsync(new Uri(Profile), cancelled).IsCanceled);
            Assert.IsTrue(cache.ClearAsync(cancelled).IsCanceled);

            cache.Dispose();
            Assert.Throws<ObjectDisposedException>(() => cache.InvalidateAsync(new Uri(Profile)));
            Assert.Throws<ObjectDisposedException>(() => cache.ClearAsync());
        }

        private static CachePolicy Partitioned(ICacheStorage storage)
        {
            return new CachePolicy { Storage = storage, PartitionKeyProvider = _ => "alice" };
        }

        private static async Task StoreWithEarlierInterceptorAsync(
            ICacheStorage storage,
            string vary,
            string cacheControl = "max-age=600")
        {
            var earlier = new Fixture(Partitioned(storage)) { Vary = vary, CacheControl = cacheControl };
            await earlier.SendAsync(Profile, "gzip");
            await earlier.Cache.DisposeAsync();
            Assert.AreEqual(vary == null ? 1 : 2, await storage.GetCountAsync());
        }

        private static TaskCompletionSource<object> NewSignal()
        {
            return new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static async Task<Exception> CatchAsync(Task task)
        {
            try
            {
                await task;
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static async Task WithinBoundAsync(Task task)
        {
            var first = await Task.WhenAny(task, Task.Delay(WaitBound));
            Assert.AreSame(task, first, "The operation did not finish.");
            await task;
        }

        /// <summary>
        /// A cache in front of a counting origin that answers with an ETag and, unless changed, Vary: Accept-Encoding.
        /// The clock, shared by all fixtures, moves with every read, so a request sent after an invalidation is never
        /// stamped in the same tick.
        /// </summary>
        private sealed class Fixture
        {
            private static long s_ticks = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            private readonly TestInterceptorPipeline _pipeline;
            private int _originCalls;
            private int _conditionalCalls;

            internal Fixture(CachePolicy policy)
            {
                Storage = policy.Storage;
                Cache = new CacheInterceptor(policy)
                {
                    UtcNowProvider = () => new DateTime(
                        Interlocked.Add(ref s_ticks, TimeSpan.TicksPerMillisecond), DateTimeKind.Utc)
                };
                var transport = new MockTransport(async (request, context, cancellationToken) =>
                {
                    Interlocked.Increment(ref _originCalls);
                    OriginReached.TrySetResult(null);
                    if (HoldOrigin != null)
                        await HoldOrigin.Task;
                    var headers = new HttpHeaders();
                    headers.Set("Cache-Control", CacheControl);
                    headers.Set("ETag", "\"v1\"");
                    if (Vary != null)
                        headers.Set("Vary", Vary);
                    if (request.Headers.Contains("If-None-Match"))
                    {
                        Interlocked.Increment(ref _conditionalCalls);
                        return new UHttpResponse(
                            HttpStatusCode.NotModified, headers, Array.Empty<byte>(), TimeSpan.Zero, request);
                    }

                    return new UHttpResponse(
                        HttpStatusCode.OK, headers, Encoding.ASCII.GetBytes("body"), TimeSpan.Zero, request);
                });
                _pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { Cache }, transport);
            }

            internal CacheInterceptor Cache { get; }

            internal ICacheStorage Storage { get; }

            internal int OriginCalls => Volatile.Read(ref _originCalls);

            internal int ConditionalCalls => Volatile.Read(ref _conditionalCalls);

            internal string Vary { get; set; } = "Accept-Encoding";

            internal string CacheControl { get; set; } = "max-age=600";

            internal TaskCompletionSource<object> OriginReached { get; } = NewSignal();

            internal TaskCompletionSource<object> HoldOrigin { get; set; }

            internal bool DrainAfterSend { get; set; } = true;

            internal async Task SendAsync(string uri, string acceptEncoding, HttpMethod method = HttpMethod.GET)
            {
                using var request = new UHttpRequest(method, new Uri(uri));
                request.Headers.Set("Accept-Encoding", acceptEncoding);
                using (await _pipeline.ExecuteAsync(request, new RequestContext(request)))
                {
                }

                if (DrainAfterSend)
                    await DrainAsync();
            }

            internal async Task DrainAsync()
            {
                var deadline = DateTime.UtcNow + WaitBound;
                while (Cache.PendingMutationCount != 0)
                {
                    if (DateTime.UtcNow > deadline)
                        Assert.Fail("Cache mutations did not finish.");
                    await Task.Yield();
                }
            }
        }

        /// <summary>A storage whose first SetAsync and every ClearAsync wait for the test, and whose removals can fail.</summary>
        private sealed class GatedStorage : ICacheStorage
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage();
            private int _failuresLeft;

            internal TaskCompletionSource<object> HoldSet { get; set; }

            internal TaskCompletionSource<object> HoldClear { get; set; }

            internal TaskCompletionSource<object> SetReached { get; } = NewSignal();

            internal TaskCompletionSource<object> ClearReached { get; } = NewSignal();

            internal int FailuresLeft
            {
                set => Volatile.Write(ref _failuresLeft, value);
            }

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
                => _inner.GetAsync(key, cancellationToken);

            public async Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                SetReached.TrySetResult(null);
                if (HoldSet != null)
                    await HoldSet.Task;
                await _inner.SetAsync(key, entry, cancellationToken);
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                FailIfAsked();
                return _inner.RemoveAsync(key, cancellationToken);
            }

            public async Task ClearAsync(CancellationToken cancellationToken = default)
            {
                FailIfAsked();
                ClearReached.TrySetResult(null);
                if (HoldClear != null)
                    await HoldClear.Task;
                await _inner.ClearAsync(cancellationToken);
            }

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);

            private void FailIfAsked()
            {
                if (Volatile.Read(ref _failuresLeft) > 0 && Interlocked.Decrement(ref _failuresLeft) >= 0)
                    throw new InvalidOperationException("Injected storage fault.");
            }
        }
    }
}
