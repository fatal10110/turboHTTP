using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #73: host entries are pinned while a permit is held or awaited, so eviction under host
    /// churn never orphans a semaphore (no SemaphoreFullException, no doubled per-host limit).
    /// </summary>
    public class ConcurrencyLimiterEvictionTests
    {
        private const int ChurnHosts = ConcurrencyLimiter.MaxHostSemaphoreEntries + 200;

        [Test]
        public void HeldPermit_SurvivesHostChurn_AndStillBlocksTheSameHost()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 4096);

                var holder = await limiter.AcquireLeaseAsync("victim");
                var waiter = limiter.AcquireLeaseAsync("victim");
                Assert.IsFalse(waiter.IsCompleted, "second acquire must wait for the held permit");

                for (int i = 0; i < ChurnHosts; i++)
                {
                    (await limiter.AcquireLeaseAsync($"churn-{i}")).Dispose();
                }

                // The waiter is still queued on the original semaphore, not on a fresh one.
                Assert.IsFalse(waiter.IsCompleted, "eviction created a second semaphore for a pinned host");
                var third = limiter.AcquireLeaseAsync("victim");
                Assert.IsFalse(third.IsCompleted, "per-host limit of 1 exceeded after churn");

                holder.Dispose();
                var second = await waiter;
                Assert.IsFalse(third.IsCompleted);
                second.Dispose();
                var last = await third;
                Assert.DoesNotThrow(() => last.Dispose());

                Assert.LessOrEqual(limiter.HostEntryCount, ConcurrencyLimiter.MaxHostSemaphoreEntries);
            });
        }

        [Test]
        public void CancelledWaiter_UnpinsItsEntry_SoChurnCanEvictIt()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 4096);

                var holder = await limiter.AcquireLeaseAsync("victim");
                using (var cts = new CancellationTokenSource())
                {
                    var waiter = limiter.AcquireLeaseAsync("victim", cts.Token);
                    cts.Cancel();
                    try
                    {
                        await waiter;
                        Assert.Fail("cancelled waiter acquired a permit");
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                holder.Dispose();

                for (int i = 0; i < ChurnHosts; i++)
                {
                    (await limiter.AcquireLeaseAsync($"churn-{i}")).Dispose();
                }

                Assert.LessOrEqual(limiter.HostEntryCount, ConcurrencyLimiter.MaxHostSemaphoreEntries);

                // A fresh entry for the evicted host still enforces the limit.
                var fresh = await limiter.AcquireLeaseAsync("victim");
                var blocked = limiter.AcquireLeaseAsync("victim");
                Assert.IsFalse(blocked.IsCompleted);
                fresh.Dispose();
                (await blocked).Dispose();
            });
        }

        [Test]
        public void HostChurnStress_NeverThrowsSemaphoreFull_AndNeverExceedsPerHostLimit()
        {
            AssertAsync.Run(async () =>
            {
                const int perHost = 2;
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: perHost, maxTotalConnections: 4096);
                var hotHosts = new[] { "hot-a", "hot-b", "hot-c" };
                var inFlight = new int[hotHosts.Length];
                var violations = new int[hotHosts.Length];
                var workers = new List<Task>();

                // Hot workers keep a few hosts busy while churn workers push the cache over its cap,
                // so eviction runs on (almost) every release while hot permits are held and awaited.
                for (int w = 0; w < 8; w++)
                {
                    int hostIndex = w % hotHosts.Length;
                    workers.Add(Task.Run(async () =>
                    {
                        for (int j = 0; j < 400; j++)
                        {
                            using (await limiter.AcquireLeaseAsync(hotHosts[hostIndex]).ConfigureAwait(false))
                            {
                                int now = Interlocked.Increment(ref inFlight[hostIndex]);
                                if (now > perHost)
                                    Interlocked.Increment(ref violations[hostIndex]);

                                await Task.Yield();
                                Interlocked.Decrement(ref inFlight[hostIndex]);
                            }
                        }
                    }));
                }

                for (int w = 0; w < 4; w++)
                {
                    int worker = w;
                    workers.Add(Task.Run(async () =>
                    {
                        for (int j = 0; j < ChurnHosts; j++)
                        {
                            var lease = await limiter.AcquireLeaseAsync($"churn-{worker}-{j}").ConfigureAwait(false);
                            lease.Dispose();
                        }
                    }));
                }

                await Task.WhenAll(workers);

                for (int i = 0; i < hotHosts.Length; i++)
                    Assert.AreEqual(0, violations[i], $"{hotHosts[i]} exceeded its per-host limit");
                Assert.LessOrEqual(limiter.HostEntryCount, ConcurrencyLimiter.MaxHostSemaphoreEntries);
            });
        }
    }
}
