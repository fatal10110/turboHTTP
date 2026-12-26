using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>The cancellation of a <see cref="VirtualTimerClock"/> delay (#1941).</summary>
    public class VirtualTimerClockTests
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Another thread starts each delay, as a connection's loops do, and this one cancels as soon as it sees it.
        /// A correct clock passes whatever the timing; many rounds make a wrong one fail.
        /// </summary>
        [Test]
        public void Delay_CancelledAsSoonAsItIsPending_IsGoneWhenCancelReturns()
        {
            AssertAsync.Run(async () =>
            {
                using var watchdog = new CancellationTokenSource(30000);
                var clock = new VirtualTimerClock();
                var startDelay = clock.Tune().TimerDelay;
                for (int i = 0; i < 2000; i++)
                {
                    using var cts = new CancellationTokenSource();
                    var token = cts.Token;
                    var delay = Task.Run(() => startDelay(Interval, token));
                    while (clock.PendingDelays == 0)
                    {
                        watchdog.Token.ThrowIfCancellationRequested();
                        Thread.Yield();
                    }

                    cts.Cancel();
                    Assert.AreEqual(0, clock.PendingDelays, "round " + i);
                    await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(() => delay);
                }
            });
        }

        [Test]
        public void Delay_TokenAlreadyCancelled_IsNeverPending()
        {
            var clock = new VirtualTimerClock();
            var delay = clock.Tune().TimerDelay(Interval, new CancellationToken(canceled: true));
            Assert.IsTrue(delay.IsCanceled);
            Assert.AreEqual(0, clock.PendingDelays);
        }
    }
}
