using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>
    /// #509: the public <see cref="ConcurrencyLimiter.AcquireLeaseAsync(string, CancellationToken)"/>
    /// returns an idempotent lease that releases the host and the global permit exactly once, and a
    /// failed or cancelled acquire returns no lease and holds nothing.
    /// </summary>
    [TestFixture]
    public class ConcurrencyPublicLeaseTests
    {
        [Test]
        public void PublicLease_DisposeTwice_ReleasesHostAndGlobalPermitOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 2, maxTotalConnections: 3);
                using var cts = new CancellationTokenSource();
                var first = await limiter.AcquireLeaseAsync("a.test");
                var second = await limiter.AcquireLeaseAsync("A.TEST");

                first.Dispose();
                first.Dispose();

                Assert.AreEqual(2, limiter.AvailableGlobalPermits, "only one global permit comes back");
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 1, available: 1);

                // The host limit still holds: one more permit is free, the next acquire has to wait.
                var third = limiter.AcquireLeaseAsync("a.test");
                Assert.IsTrue(third.IsCompleted, "one host permit is free");
                var blocked = limiter.AcquireLeaseAsync("a.test", cts.Token);
                Assert.IsFalse(blocked.IsCompleted, "the per-host limit must still be enforced");

                cts.Cancel();
                await RequestQueueShutdownRaceTests.ExpectAsync<OperationCanceledException>(blocked);
                (await third).Dispose();
                second.Dispose();
                second.Dispose();

                Assert.AreEqual(3, limiter.AvailableGlobalPermits);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 0, available: 2);
            });
        }

        [Test]
        public void CancelledLeaseAcquire_ReturnsNoLease_AndLeavesCountsIntact()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 2);
                using var cts = new CancellationTokenSource();
                var holder = await limiter.AcquireLeaseAsync("a.test");

                var waiter = limiter.AcquireLeaseAsync("a.test", cts.Token);
                Assert.IsFalse(waiter.IsCompleted);
                cts.Cancel();
                await RequestQueueShutdownRaceTests.ExpectAsync<OperationCanceledException>(waiter);

                Assert.AreEqual(1, limiter.AvailableGlobalPermits, "the holder keeps its global permit");
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 1, available: 0);
                Assert.AreEqual(0, limiter.QueuedWaiters);

                holder.Dispose();
                Assert.AreEqual(2, limiter.AvailableGlobalPermits);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void PreCancelledLeaseAcquire_ThrowsAndHoldsNothing()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                await RequestQueueShutdownRaceTests.ExpectAsync<OperationCanceledException>(
                    limiter.AcquireLeaseAsync("a.test", cts.Token));

                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                using var lease = await limiter.AcquireLeaseAsync("a.test");
                Assert.AreEqual(0, limiter.AvailableGlobalPermits);
            });
        }

        [Test]
        public void RejectedLeaseAcquire_QueueFull_ReturnsNoLease_AndLeaksNoPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(1, 1, maxQueueLength: 1, maxWait: Timeout.InfiniteTimeSpan);
                using var cts = new CancellationTokenSource();
                var holder = await limiter.AcquireLeaseAsync("a.test");
                var queued = limiter.AcquireLeaseAsync("a.test", cts.Token);
                Assert.IsFalse(queued.IsCompleted);

                var rejected = limiter.AcquireLeaseAsync("b.test");
                Assert.IsTrue(rejected.IsCompleted, "a full queue must fail fast");
                UHttpException ex = null;
                try
                {
                    await rejected;
                }
                catch (UHttpException caught)
                {
                    ex = caught;
                }

                Assert.IsNotNull(ex, "expected UHttpException");
                Assert.AreEqual(UHttpErrorType.LimitExceeded, ex.HttpError.Type);

                cts.Cancel();
                await RequestQueueShutdownRaceTests.ExpectAsync<OperationCanceledException>(queued);
                holder.Dispose();

                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                Assert.AreEqual(0, limiter.QueuedWaiters);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 0, available: 1);
                ConcurrencyLeaseTests.AssertHost(limiter, "b.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void LeaseDispose_AfterLimiterDispose_DoesNotThrow()
        {
            AssertAsync.Run(async () =>
            {
                var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
                var lease = await limiter.AcquireLeaseAsync("a.test");

                limiter.Dispose();
                await RequestQueueShutdownRaceTests.ExpectAsync<ObjectDisposedException>(
                    limiter.AcquireLeaseAsync("a.test"));

                Assert.DoesNotThrow(() => lease.Dispose());
                Assert.DoesNotThrow(() => lease.Dispose());
            });
        }

        [Test]
        public void AcquireLease_NullHost_Throws()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter();
                await RequestQueueShutdownRaceTests.ExpectAsync<ArgumentNullException>(
                    limiter.AcquireLeaseAsync(null));
            });
        }
    }
}
