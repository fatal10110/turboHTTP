using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>Refill, waiting and pausing of <see cref="TokenBucket"/> on a clock the test moves (#118).</summary>
    public class TokenBucketTests
    {
        private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

        [Test]
        public void TryAcquire_GivesTheBurst_ThenOneTokenPerInterval()
        {
            var clock = new RateLimitTestClock();
            var bucket = new TokenBucket(3, TimeSpan.FromSeconds(3), clock);

            Assert.AreEqual(3, bucket.AvailableTokens);
            Assert.AreEqual(3, Drain(bucket));
            Assert.AreEqual(0, bucket.AvailableTokens);

            clock.Advance(OneSecond - TimeSpan.FromTicks(1));
            Assert.IsFalse(bucket.TryAcquire());
            clock.Advance(TimeSpan.FromTicks(1));
            Assert.AreEqual(1, Drain(bucket));

            // Refill stops at the capacity.
            clock.Advance(TimeSpan.FromHours(1));
            Assert.AreEqual(3, Drain(bucket));
        }

        [Test]
        public void SustainedLoad_NeverExceedsBurstPlusRate_WhenTheIntervalIsNotAWholeTick()
        {
            // 7 tokens per second is 1428571.43 ticks per token.
            var clock = new RateLimitTestClock();
            var bucket = new TokenBucket(7, OneSecond, clock);

            int taken = Drain(bucket);
            for (int i = 0; i < 100_000; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
                taken += Drain(bucket);
            }

            // 1000 s: 7 + 7000 at most, and rounding costs less than one token.
            Assert.That(taken, Is.InRange(7006, 7007));
        }

        [Test]
        public void ClockStepsBack_CreatesNoTokens()
        {
            var clock = new RateLimitTestClock();
            var bucket = new TokenBucket(2, TimeSpan.FromSeconds(2), clock);
            Assert.AreEqual(2, Drain(bucket));

            clock.Advance(TimeSpan.FromSeconds(-30));
            Assert.AreEqual(0, bucket.AvailableTokens);
            Assert.IsFalse(bucket.TryAcquire());

            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.AreEqual(1, Drain(bucket));
        }

        [Test]
        public void ZeroCapacity_RefusesForever_AlsoWhenItMayWait()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var bucket = new TokenBucket(0, OneSecond, clock);
                clock.Advance(TimeSpan.FromDays(1));

                Assert.IsFalse(bucket.TryAcquire());
                var result = await bucket.AcquireAsync(TimeSpan.FromDays(1), CancellationToken.None).ConfigureAwait(false);

                Assert.IsFalse(result.Acquired);
                Assert.IsNull(result.RetryAfter);
                Assert.IsEmpty(clock.Delays);
            });
        }

        [Test]
        public void Waiters_QueueForSuccessiveTokens()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var bucket = new TokenBucket(1, OneSecond, clock);
                Assert.AreEqual(1, Drain(bucket));

                var first = bucket.AcquireAsync(TimeSpan.FromSeconds(2), CancellationToken.None).AsTask();
                var second = bucket.AcquireAsync(TimeSpan.FromSeconds(2), CancellationToken.None).AsTask();
                CollectionAssert.AreEqual(new[] { OneSecond, TimeSpan.FromSeconds(2) }, clock.Delays);

                // The third token is due after three seconds: no use waiting for two.
                var third = await bucket.AcquireAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                Assert.IsFalse(third.Acquired);
                Assert.AreEqual(TimeSpan.FromSeconds(3), third.RetryAfter);

                clock.Advance(OneSecond);
                var result = await first.ConfigureAwait(false);
                Assert.IsTrue(result.Acquired);
                Assert.AreEqual(OneSecond, result.Waited);
                Assert.IsFalse(second.IsCompleted);

                clock.Advance(OneSecond);
                Assert.IsTrue((await second.ConfigureAwait(false)).Acquired);
                Assert.AreEqual(0, bucket.WaiterCount);
                Assert.IsFalse(bucket.TryAcquire(), "Two waiters took two tokens.");
            });
        }

        [Test]
        public void CancelledWaits_LeaveNoWaiterAndSpendNoToken()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var bucket = new TokenBucket(1, OneSecond, clock);
                Assert.AreEqual(1, Drain(bucket));

                using (var cts = new CancellationTokenSource())
                {
                    var waits = new Task[50];
                    for (int i = 0; i < waits.Length; i++)
                        waits[i] = bucket.AcquireAsync(TimeSpan.FromMinutes(10), cts.Token).AsTask();
                    Assert.AreEqual(waits.Length, bucket.WaiterCount);

                    cts.Cancel();
                    foreach (var wait in waits)
                        await ThrowsCancelledAsync(wait).ConfigureAwait(false);
                }

                Assert.AreEqual(0, bucket.WaiterCount);
                clock.Advance(OneSecond);
                Assert.IsTrue(bucket.TryAcquire());
            });
        }

        [Test]
        public void Pause_HoldsBackFreeTokens_AndIsNeverShortened()
        {
            var clock = new RateLimitTestClock();
            var bucket = new TokenBucket(5, TimeSpan.FromSeconds(5), clock);
            bucket.Pause(TimeSpan.FromSeconds(10));
            bucket.Pause(OneSecond);

            Assert.IsFalse(bucket.IsIdle);
            clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
            Assert.IsFalse(bucket.TryAcquire());
            clock.Advance(TimeSpan.FromTicks(1));
            Assert.IsTrue(bucket.IsIdle);
            Assert.AreEqual(5, Drain(bucket));
        }

        // The bucket has been full for an hour, but at the end of the pause it holds one token, not an hour of refill.
        [Test]
        public void CallersThatCannotBeServedAfterThePause_AreRefusedAtOnce()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var bucket = new TokenBucket(1, OneSecond, clock);
                clock.Advance(TimeSpan.FromHours(1));
                bucket.Pause(TimeSpan.FromSeconds(5));

                var calls = new Task<TokenBucket.TokenResult>[100];
                for (int i = 0; i < calls.Length; i++)
                    calls[i] = bucket.AcquireAsync(TimeSpan.FromSeconds(10), CancellationToken.None).AsTask();

                // Tokens come after 5, 6, ... 10 s.
                Assert.AreEqual(6, bucket.WaiterCount);
                for (int i = 6; i < calls.Length; i++)
                {
                    Assert.IsTrue(calls[i].IsCompleted, "call " + i);
                    Assert.AreEqual(TimeSpan.FromSeconds(11), (await calls[i].ConfigureAwait(false)).RetryAfter);
                }

                clock.Advance(TimeSpan.FromSeconds(4));
                for (int i = 0; i < 6; i++)
                {
                    clock.Advance(OneSecond);
                    var result = await calls[i].ConfigureAwait(false);
                    Assert.IsTrue(result.Acquired);
                    Assert.AreEqual(TimeSpan.FromSeconds(5 + i), result.Waited);
                }

                Assert.AreEqual(6, clock.Delays.Length);
            });
        }

        // Without a longest wait, the end of a pause is waited out only by callers that get a token then.
        [TestCase(40, 0)]
        [TestCase(5000, 5000)]
        public void EndOfAPause_IsWaitedOut_OnlyForAFreeToken(int pauseMs, int maxPauseWaitMs)
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var bucket = new TokenBucket(2, TimeSpan.FromSeconds(2), clock);
                clock.Advance(TimeSpan.FromHours(1));
                var pause = TimeSpan.FromMilliseconds(pauseMs);
                bucket.Pause(pause);

                Task<TokenBucket.TokenResult> Acquire() => bucket.AcquireAsync(
                    TimeSpan.Zero, CancellationToken.None, default, TimeSpan.FromMilliseconds(maxPauseWaitMs)).AsTask();

                var first = Acquire();
                var second = Acquire();
                var third = Acquire();

                Assert.IsTrue(third.IsCompleted);
                Assert.AreEqual(pause + OneSecond, (await third.ConfigureAwait(false)).RetryAfter);
                Assert.IsFalse(first.IsCompleted);
                clock.Advance(pause);
                Assert.IsTrue((await first.ConfigureAwait(false)).Acquired);
                Assert.IsTrue((await second.ConfigureAwait(false)).Acquired);
            });
        }

        [Test]
        public void PauseDuringAWait_SendsTheWaiterBackToSleep()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var bucket = new TokenBucket(1, OneSecond, clock);
                Assert.AreEqual(1, Drain(bucket));

                var patient = bucket.AcquireAsync(TimeSpan.FromSeconds(10), CancellationToken.None).AsTask();
                await clock.NextDelayAsync().ConfigureAwait(false);
                bucket.Pause(TimeSpan.FromSeconds(5));

                clock.Advance(OneSecond);
                await clock.NextDelayAsync().ConfigureAwait(false);
                Assert.IsFalse(patient.IsCompleted);

                clock.Advance(TimeSpan.FromSeconds(4));
                Assert.AreEqual(TimeSpan.FromSeconds(5), (await patient.ConfigureAwait(false)).Waited);
            });
        }

        [Test]
        public void PauseDuringAWait_BeyondTheLongestWait_RefusesTheWaiter()
        {
            AssertAsync.Run(async () =>
            {
                var clock = new RateLimitTestClock();
                var bucket = new TokenBucket(1, OneSecond, clock);
                Assert.AreEqual(1, Drain(bucket));

                var wait = bucket.AcquireAsync(TimeSpan.FromSeconds(2), CancellationToken.None).AsTask();
                bucket.Pause(TimeSpan.FromSeconds(5));
                clock.Advance(OneSecond);

                var result = await wait.ConfigureAwait(false);
                Assert.IsFalse(result.Acquired);
                Assert.AreEqual(TimeSpan.FromSeconds(4), result.RetryAfter);
                Assert.AreEqual(0, bucket.WaiterCount);
            });
        }

        [Test]
        public void ParallelWaiters_AllGetAToken_AndNoneComesEarly()
        {
            AssertAsync.Run(async () =>
            {
                const int Waiters = 50;
                var clock = new RateLimitTestClock();
                long start = clock.Ticks;
                var bucket = new TokenBucket(1, OneSecond, clock);
                Assert.AreEqual(1, Drain(bucket));

                int done = 0;
                var waits = new Task[Waiters];
                for (int i = 0; i < Waiters; i++)
                {
                    waits[i] = Task.Run(async () =>
                    {
                        var result = await bucket.AcquireAsync(TimeSpan.FromDays(100_000), CancellationToken.None).ConfigureAwait(false);
                        Assert.IsTrue(result.Acquired);
                        long elapsed = clock.Ticks - start;
                        Assert.LessOrEqual(Interlocked.Increment(ref done), elapsed / TimeSpan.TicksPerSecond);
                    });
                }

                // The virtual clock runs until everyone is through; a waiter that lost a race waits again.
                var all = Task.WhenAll(waits);
                while (!all.IsCompleted)
                {
                    clock.Advance(OneSecond);
                    await Task.Yield();
                }

                await all.ConfigureAwait(false);
                Assert.AreEqual(0, bucket.WaiterCount);
            });
        }

        [Test]
        public void ParallelTryAcquire_GivesExactlyTheCapacity()
        {
            const int Capacity = 1000;
            var bucket = new TokenBucket(Capacity, TimeSpan.FromMinutes(1), new RateLimitTestClock());
            int taken = 0;
            var threads = new Thread[8];
            using (var start = new ManualResetEventSlim())
            {
                for (int t = 0; t < threads.Length; t++)
                {
                    threads[t] = new Thread(() =>
                    {
                        start.Wait();
                        for (int i = 0; i < Capacity; i++)
                        {
                            if (bucket.TryAcquire())
                                Interlocked.Increment(ref taken);
                        }
                    });
                    threads[t].Start();
                }

                start.Set();
                foreach (var thread in threads)
                    thread.Join();
            }

            Assert.AreEqual(Capacity, taken);
        }

        internal static int Drain(TokenBucket bucket)
        {
            int taken = 0;
            while (bucket.TryAcquire())
                taken++;
            return taken;
        }

        internal static async Task ThrowsCancelledAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            throw new AssertionException("The task was not cancelled.");
        }
    }
}
