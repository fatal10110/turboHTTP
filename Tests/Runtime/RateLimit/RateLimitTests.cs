using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>
    /// #511: RequestQueue.Enqueue cannot strand an item behind Shutdown, and DequeueAsync hands out
    /// queued items before it honours the shutdown token.
    /// </summary>
    [TestFixture]
    public class RequestQueueShutdownRaceTests
    {
        [Test]
        public void Enqueue_WhenShutdownRunsAfterTheShutdownCheck_IsRejectedAndStrandsNothing()
        {
            AssertAsync.Run(async () =>
            {
                using var queue = new RequestQueue<string>();

                // Shutdown lands in the window between Enqueue's shutdown check and its enqueue.
                queue.AfterEnqueueShutdownCheckForTest = () => queue.Shutdown();

                Assert.Throws<InvalidOperationException>(() => queue.Enqueue("late"));
                Assert.AreEqual(0, queue.Count, "a rejected item must not be counted");
                Assert.IsFalse(queue.TryDequeue(out _), "nothing may be left behind the shutdown");

                await ExpectAsync<OperationCanceledException>(queue.DequeueAsync());
            });
        }

        [Test]
        public void Enqueue_BeforeShutdown_IsDrainedByDequeueAsync_ThenWaitersEnd()
        {
            AssertAsync.Run(async () =>
            {
                using var queue = new RequestQueue<string>();
                queue.Enqueue("a");

                // Shutdown waits for the enqueue that passed its check; the item stays reachable.
                queue.AfterEnqueueShutdownCheckForTest = null;
                queue.Enqueue("b", RequestPriority.High);
                queue.Shutdown();

                Assert.AreEqual("b", await queue.DequeueAsync());
                Assert.AreEqual("a", await queue.DequeueAsync());
                await ExpectAsync<OperationCanceledException>(queue.DequeueAsync());
            });
        }

        [Test]
        public void DequeueAsync_ReturnsQueuedItems_EvenWhenTheShutdownTokenIsAlreadyCancelled()
        {
            AssertAsync.Run(async () =>
            {
                using var queue = new RequestQueue<string>();
                queue.Enqueue("a");
                queue.Enqueue("b");
                queue.Shutdown();

                // The state a lost Enqueue/Shutdown race leaves: shutdown token cancelled, items queued.
                var ctsField = typeof(RequestQueue<string>).GetField(
                    "_shutdownCts", BindingFlags.NonPublic | BindingFlags.Instance);
                ((CancellationTokenSource)ctsField.GetValue(queue)).Cancel();

                Assert.AreEqual("a", await queue.DequeueAsync());
                Assert.AreEqual("b", await queue.DequeueAsync());
                await ExpectAsync<OperationCanceledException>(queue.DequeueAsync());
            });
        }

        [Test]
        public void ForceShutdown_CancelsDequeueAsync_EvenWithItemsLeft()
        {
            AssertAsync.Run(async () =>
            {
                using var queue = new RequestQueue<string>();
                queue.Enqueue("a");
                queue.ForceShutdown();

                await ExpectAsync<OperationCanceledException>(queue.DequeueAsync());
                Assert.AreEqual(1, queue.Count);
            });
        }

        [Test]
        public void PendingDequeueAsync_EndsWhenGracefulShutdownFindsTheQueueEmpty()
        {
            AssertAsync.Run(async () =>
            {
                using var queue = new RequestQueue<string>();
                var waiter = queue.DequeueAsync();
                Assert.IsFalse(waiter.IsCompleted);

                queue.Shutdown();
                await ExpectAsync<OperationCanceledException>(waiter);
            });
        }

        internal static async Task ExpectAsync<T>(Task task) where T : Exception
        {
            try
            {
                await task;
            }
            catch (T)
            {
                return;
            }

            Assert.Fail("Expected " + typeof(T).Name);
        }
    }

    /// <summary>
    /// #509: a release without a matching held permit is a no-op, and the lease releases exactly once,
    /// so the configured limits and the host pin count never drift.
    /// </summary>
    [TestFixture]
    public class ConcurrencyLeaseTests
    {
        // The next three tests cover the obsolete AcquireAsync/Release(string) pair, which ships until the
        // breaking part of #1492.
#pragma warning disable CS0618
        [Test]
        public void DoubleRelease_IsNoOp_AndLimitsStayAtTheirConfiguredValues()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 2);
                await limiter.AcquireAsync("a.test");

                limiter.Release("a.test");
                Assert.DoesNotThrow(() => limiter.Release("a.test"));

                Assert.AreEqual(2, limiter.AvailableGlobalPermits);
                AssertHost(limiter, "a.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void UnmatchedRelease_ForAnotherHost_DoesNotFreeAGlobalPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
                await limiter.AcquireAsync("a.test");

                Assert.DoesNotThrow(() => limiter.Release("never-acquired.test"));
                Assert.AreEqual(0, limiter.AvailableGlobalPermits, "a.test still holds the only global permit");

                var blocked = limiter.AcquireAsync("b.test");
                Assert.IsFalse(blocked.IsCompleted, "the global limit must still be enforced");

                limiter.Release("a.test");
                await blocked;
                limiter.Release("b.test");

                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                AssertHost(limiter, "a.test", refCount: 0, available: 1);
                AssertHost(limiter, "b.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void ReleaseAfterCancelledAcquire_LeavesNoPermitToRelease()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
                using var cts = new CancellationTokenSource();
                await limiter.AcquireAsync("a.test");

                var waiter = limiter.AcquireAsync("a.test", cts.Token);
                Assert.IsFalse(waiter.IsCompleted);
                cts.Cancel();
                await RequestQueueShutdownRaceTests.ExpectAsync<OperationCanceledException>(waiter);

                limiter.Release("a.test"); // the holder
                limiter.Release("a.test"); // the cancelled acquirer, by mistake

                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                AssertHost(limiter, "a.test", refCount: 0, available: 1);
            });
        }
#pragma warning restore CS0618

        [Test]
        public void Lease_DisposeTwice_ReleasesOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 2, maxTotalConnections: 2);
                var first = await limiter.AcquireLeaseAsync("a.test", Timeout.InfiniteTimeSpan, CancellationToken.None);
                var second = await limiter.AcquireLeaseAsync("a.test", Timeout.InfiniteTimeSpan, CancellationToken.None);

                first.Dispose();
                first.Dispose();

                Assert.AreEqual(1, limiter.AvailableGlobalPermits, "the second lease still holds its permit");
                AssertHost(limiter, "a.test", refCount: 1, available: 1);

                second.Dispose();
                Assert.AreEqual(2, limiter.AvailableGlobalPermits);
                AssertHost(limiter, "a.test", refCount: 0, available: 2);
            });
        }

        internal static void AssertHost(ConcurrencyLimiter limiter, string host, int refCount, int available)
        {
            limiter.GetHostStateForTest(host, out int actualRefCount, out int actualAvailable);
            Assert.AreEqual(refCount, actualRefCount, host + " pin count");
            Assert.AreEqual(available, actualAvailable, host + " free permits");
        }
    }

    /// <summary>
    /// #506: the permit wait can be bounded by queue length and by time, fails with a documented
    /// UHttpError, leaks no permit, and through the interceptor ends at the request Timeout.
    /// </summary>
    [TestFixture]
    public class ConcurrencyWaitBoundTests
    {
        [Test]
        public void SaturatedHost_QueueFull_FailsFastWithLimitExceeded()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(1, 1, maxQueueLength: 1, maxWait: Timeout.InfiniteTimeSpan);
                using var cts = new CancellationTokenSource();
                var holder = await limiter.AcquireLeaseAsync("a.test");

                var queued = limiter.AcquireLeaseAsync("a.test", cts.Token);
                Assert.IsFalse(queued.IsCompleted);
                Assert.AreEqual(1, limiter.QueuedWaiters);

                var rejected = limiter.AcquireLeaseAsync("a.test");
                Assert.IsTrue(rejected.IsCompleted, "a full queue must fail fast");
                var ex = await ExpectUHttpAsync(rejected);
                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);

                // The global wait queues too: another host is rejected while the queue is full.
                var otherHost = limiter.AcquireLeaseAsync("b.test");
                ex = await ExpectUHttpAsync(otherHost);
                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);
                AssertHostAfterReject(limiter);

                cts.Cancel();
                await RequestQueueShutdownRaceTests.ExpectAsync<OperationCanceledException>(queued);
                holder.Dispose();

                Assert.AreEqual(0, limiter.QueuedWaiters);
                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void MaxWait_Elapsed_FailsWithTimeout_AndLeaksNoPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(1, 1, maxQueueLength: 0, maxWait: TimeSpan.FromMilliseconds(20));
                var holder = await limiter.AcquireLeaseAsync("a.test");

                // Waits on the host semaphore.
                var ex = await ExpectUHttpAsync(limiter.AcquireLeaseAsync("a.test"));
                Assert.AreEqual(UHttpErrorType.Timeout, ex.HttpError.Type);

                // Takes b.test's host permit, then waits on the global one: the host permit comes back.
                ex = await ExpectUHttpAsync(limiter.AcquireLeaseAsync("b.test"));
                Assert.AreEqual(UHttpErrorType.Timeout, ex.HttpError.Type);

                Assert.AreEqual(0, limiter.QueuedWaiters);
                ConcurrencyLeaseTests.AssertHost(limiter, "b.test", refCount: 0, available: 1);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 1, available: 0);

                holder.Dispose();
                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void Interceptor_PermitWait_EndsAtTheRequestTimeout()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(1, 1, maxQueueLength: 0, maxWait: TimeSpan.FromMinutes(10));
                var transport = new CountingTransport();
                var options = new UHttpClientOptions { Transport = transport, FollowRedirects = false };
                options.Interceptors.Add(new ConcurrencyInterceptor(limiter));
                using var client = new UHttpClient(options);

                var holder = await limiter.AcquireLeaseAsync("example.test");

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/x"),
                    timeout: TimeSpan.FromMilliseconds(20));
                var ex = await ExpectUHttpAsync(client.SendBufferedAsync(request));
                Assert.AreEqual(UHttpErrorType.Timeout, ex.HttpError.Type);
                Assert.AreEqual(0, transport.Dispatches, "the request must not reach the transport");

                holder.Dispose();
                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                ConcurrencyLeaseTests.AssertHost(limiter, "example.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void BoundedConstructor_RejectsInvalidArguments()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrencyLimiter(1, 1, -1, Timeout.InfiniteTimeSpan));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrencyLimiter(1, 1, 0, TimeSpan.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrencyLimiter(1, 1, 0, TimeSpan.FromDays(30)));

            using var unbounded = new ConcurrencyLimiter(1, 1);
            Assert.AreEqual(0, unbounded.MaxQueueLength);
            Assert.AreEqual(Timeout.InfiniteTimeSpan, unbounded.MaxWait);
        }

        private static void AssertHostAfterReject(ConcurrencyLimiter limiter)
        {
            // The rejected b.test acquire took b.test's host permit on the synchronous path and gave it back.
            ConcurrencyLeaseTests.AssertHost(limiter, "b.test", refCount: 0, available: 1);
            Assert.AreEqual(1, limiter.QueuedWaiters);
        }

        private static async Task<UHttpException> ExpectUHttpAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (UHttpException ex)
            {
                return ex;
            }

            Assert.Fail("Expected UHttpException");
            return null;
        }

        private sealed class CountingTransport : IHttpTransport
        {
            public int Dispatches;

            public Task DispatchAsync(UHttpRequest request, IHttpHandler handler, RequestContext context,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref Dispatches);
                throw new InvalidOperationException("the permit wait should have failed first");
            }

            public ValueTask<UHttpResponse> SendAsync(UHttpRequest request, RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
            }
        }
    }
}
