using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.RateLimit;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Performance
{
    public class ConcurrencyLimiterTests
    {
        [Test]
        public void Constructor_ThrowsOnInvalidArgs()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ConcurrencyLimiter(maxConnectionsPerHost: 0));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ConcurrencyLimiter(maxTotalConnections: 0));
        }

        [Test]
        public void AcquireLease_ThrowsOnNullHost()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter();

                try
                {
                    await limiter.AcquireLeaseAsync(null);
                    Assert.Fail("Expected ArgumentNullException");
                }
                catch (ArgumentNullException)
                {
                    // Expected
                }
            });
        }

        [Test]
        public void Release_ThrowsOnNullHost()
        {
            using var limiter = new ConcurrencyLimiter();
#pragma warning disable CS0618 // The obsolete Release(string) itself is under test.
            Assert.Throws<ArgumentNullException>(() => limiter.Release(null));
#pragma warning restore CS0618
        }

        [Test]
        public void AcquireAndRelease_BasicFlow()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 2);

                var first = await limiter.AcquireLeaseAsync("host1");
                var second = await limiter.AcquireLeaseAsync("host1");

                first.Dispose();
                second.Dispose();

                // Should be able to acquire again after releasing
                (await limiter.AcquireLeaseAsync("host1")).Dispose();
            });
        }

        [Test]
        public void AcquireLease_EnforcesPerHostLimit()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 2, maxTotalConnections: 100);

                var first = await limiter.AcquireLeaseAsync("host1");
                var second = await limiter.AcquireLeaseAsync("host1");

                // Third acquire should block - test with a short timeout
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

                try
                {
                    await limiter.AcquireLeaseAsync("host1", cts.Token);
                    Assert.Fail("Expected OperationCanceledException");
                }
                catch (OperationCanceledException)
                {
                    // Expected - per-host limit enforced
                }

                first.Dispose();
                second.Dispose();
            });
        }

        [Test]
        public void AcquireLease_EnforcesGlobalLimit()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 10, maxTotalConnections: 3);

                var first = await limiter.AcquireLeaseAsync("host1");
                var second = await limiter.AcquireLeaseAsync("host2");
                var third = await limiter.AcquireLeaseAsync("host3");

                // Fourth acquire should block (global limit = 3)
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

                try
                {
                    await limiter.AcquireLeaseAsync("host4", cts.Token);
                    Assert.Fail("Expected OperationCanceledException");
                }
                catch (OperationCanceledException)
                {
                    // Expected - global limit enforced
                }

                first.Dispose();
                second.Dispose();
                third.Dispose();
            });
        }

        [Test]
        public void AcquireLease_Cancellation_DoesNotLeakPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);

                // Fill the limiter
                var original = await limiter.AcquireLeaseAsync("host1");

                // Cancel a waiting acquire
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
                try
                {
                    await limiter.AcquireLeaseAsync("host1", cts.Token);
                }
                catch (OperationCanceledException) { }

                // Release the original
                original.Dispose();

                // Should be able to acquire again (no leaked permit)
                using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                (await limiter.AcquireLeaseAsync("host1", cts2.Token)).Dispose();
            });
        }

        [Test]
        public void Dispose_IsIdempotent()
        {
            var limiter = new ConcurrencyLimiter();
            limiter.Dispose();
            Assert.DoesNotThrow(() => limiter.Dispose());
        }

        [Test]
        public void Dispose_DoesNotBreakInFlightRelease()
        {
            AssertAsync.Run(async () =>
            {
                var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);

                var lease = await limiter.AcquireLeaseAsync("host1");
                Assert.DoesNotThrow(() => limiter.Dispose());
                Assert.DoesNotThrow(() => lease.Dispose());
                Assert.DoesNotThrow(() => limiter.Dispose());
            });
        }

        [Test]
        public void Dispose_CancelsWaitingAcquire_WithObjectDisposedException()
        {
            AssertAsync.Run(async () =>
            {
                var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
                var holder = await limiter.AcquireLeaseAsync("host1");

                var waitingAcquire = limiter.AcquireLeaseAsync("host1");
                await Task.Delay(25);

                limiter.Dispose();

                try
                {
                    await waitingAcquire;
                    Assert.Fail("Expected ObjectDisposedException");
                }
                catch (ObjectDisposedException)
                {
                    // Expected.
                }

                Assert.DoesNotThrow(() => holder.Dispose());
                Assert.DoesNotThrow(() => limiter.Dispose());
            });
        }

        [Test]
        public void AcquireLease_ThrowsAfterDispose()
        {
            AssertAsync.Run(async () =>
            {
                var limiter = new ConcurrencyLimiter();
                limiter.Dispose();

                try
                {
                    await limiter.AcquireLeaseAsync("host1");
                    Assert.Fail("Expected ObjectDisposedException");
                }
                catch (ObjectDisposedException)
                {
                    // Expected
                }
            });
        }

        [UnityTest]
        public IEnumerator Dispose_AfterSuccessfulAcquireRelease_Finalizes()
        {
            var task = RunAsync();
            yield return new UnityEngine.WaitUntil(() => task.IsCompleted);
            RethrowIfFaulted(task);

            async Task RunAsync()
            {
                var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);

                (await limiter.AcquireLeaseAsync("host1")).Dispose();
                limiter.Dispose();

                var disposedField = typeof(ConcurrencyLimiter).GetField(
                    "_disposed", BindingFlags.NonPublic | BindingFlags.Instance);
                var disposedValue = (int)disposedField.GetValue(limiter);

                Assert.AreEqual(1, disposedValue);
            }
        }

        [Test]
        public void AcquireRelease_ManyHosts_EvictsIdleHostEntriesBeyondCap()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 2048);

                for (int i = 0; i < 1100; i++)
                {
                    (await limiter.AcquireLeaseAsync($"host-{i}")).Dispose();
                }

                Assert.LessOrEqual(limiter.HostEntryCount, ConcurrencyLimiter.MaxHostSemaphoreEntries);
            });
        }

        [Test]
        public void ConcurrentAcquireRelease_IsThreadSafe()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 4, maxTotalConnections: 16);
                var tasks = new List<Task>();

                for (int i = 0; i < 50; i++)
                {
                    var host = $"host{i % 5}";
                    tasks.Add(Task.Run(async () =>
                    {
                        for (int j = 0; j < 20; j++)
                        {
                            using (await limiter.AcquireLeaseAsync(host))
                                await Task.Yield();
                        }
                    }));
                }

                await Task.WhenAll(tasks);
                // If we get here without deadlock or exception, the test passes
            });
        }

        private static void RethrowIfFaulted(Task task)
        {
            if (!task.IsFaulted)
                return;

            throw task.Exception?.GetBaseException() ?? new Exception("Task failed without an exception.");
        }
    }
}
