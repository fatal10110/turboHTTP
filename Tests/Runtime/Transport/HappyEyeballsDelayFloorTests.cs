using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Connection;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #519, #810: RFC 8305 section 5, "a subsequent connection MUST NOT be started within 10
    /// milliseconds of the previous attempt". Zero configured delays used to start every due attempt
    /// back to back.
    /// </summary>
    /// <remarks>
    /// Deterministic: the connector reads its clock after the dialer was invoked and does not start
    /// the next attempt before that reading plus 10 ms, so the dialer's own timestamps (same
    /// monotonic Stopwatch source) are at least 10 ms apart whatever the scheduling. One tick of
    /// tolerance covers the Stopwatch-to-TimeSpan truncation.
    /// </remarks>
    [TestFixture]
    public class HappyEyeballsDelayFloorTests
    {
        private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(20);
        private static readonly long MinGapTicks = TimeSpan.FromMilliseconds(10).Ticks - 1;

        private static readonly IPAddress V6A = IPAddress.Parse("2001:db8::a");
        private static readonly IPAddress V6B = IPAddress.Parse("2001:db8::b");
        private static readonly IPAddress V4A = IPAddress.Parse("192.0.2.1");
        private static readonly IPAddress V4B = IPAddress.Parse("192.0.2.2");

        [Test]
        public void ZeroDelays_EveryAttemptFailsAtOnce_StartsAreAtLeast10msApart()
        {
            // Nothing is in flight when the next address is due (the #815 early-start path).
            var dialer = new TimingDialer(pending: null);

            RaceUntilAllFail(dialer, maxConcurrentAttempts: 2);

            AssertStartsAtLeast10msApart(dialer, expectedAttempts: 4);
        }

        [Test]
        public void ZeroDelays_FreeSlotWhileAnAttemptIsInFlight_StartsAreAtLeast10msApart()
        {
            // The first attempt stays in flight, so every later due address has a free slot next to it:
            // before the fix the first two attempts started in the same loop pass.
            var dialer = new TimingDialer(pending: V6A);

            RaceUntilAllFail(dialer, maxConcurrentAttempts: 2);

            AssertStartsAtLeast10msApart(dialer, expectedAttempts: 4);
        }

        [Test]
        public void ZeroDelays_SingleSlot_StartsAreAtLeast10msApart()
        {
            var dialer = new TimingDialer(pending: null);

            RaceUntilAllFail(dialer, maxConcurrentAttempts: 1);

            AssertStartsAtLeast10msApart(dialer, expectedAttempts: 4);
        }

        private static void RaceUntilAllFail(TimingDialer dialer, int maxConcurrentAttempts)
        {
            var options = new HappyEyeballsOptions
            {
                FamilyStaggerDelay = TimeSpan.Zero,
                AttemptSpacingDelay = TimeSpan.Zero,
                MaxConcurrentAttempts = maxConcurrentAttempts,
            };

            AssertAsync.ThrowsAsync<AggregateException>(async () =>
            {
                using var watchdog = new CancellationTokenSource(Watchdog);
                using var _ = await HappyEyeballsConnector.ConnectAsync(
                    new[] { V6A, V4A, V6B, V4B },
                    443,
                    TimeSpan.FromSeconds(10),
                    options,
                    watchdog.Token,
                    dialer.DialAsync);
            });
        }

        private static void AssertStartsAtLeast10msApart(TimingDialer dialer, int expectedAttempts)
        {
            var starts = dialer.Starts;
            Assert.AreEqual(expectedAttempts, starts.Length, "every address is dialled once");
            for (int i = 1; i < starts.Length; i++)
            {
                long gap = starts[i].Ticks - starts[i - 1].Ticks;
                Assert.GreaterOrEqual(
                    gap,
                    MinGapTicks,
                    $"attempt {i} started {TimeSpan.FromTicks(gap).TotalMilliseconds:F3} ms after attempt {i - 1}");
            }
        }

        /// <summary>
        /// Records when each dial starts. Every address fails at once, except <c>pending</c>, which stays
        /// in flight until the last address was dialled and then fails.
        /// </summary>
        private sealed class TimingDialer
        {
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly List<TimeSpan> _starts = new List<TimeSpan>();
            private readonly IPAddress _pending;
            private readonly TaskCompletionSource<Socket> _pendingResult =
                new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);

            public TimingDialer(IPAddress pending)
            {
                _pending = pending;
            }

            public TimeSpan[] Starts
            {
                get
                {
                    lock (_starts)
                        return _starts.ToArray();
                }
            }

            public Task<Socket> DialAsync(IPAddress address, int port, CancellationToken ct)
            {
                int count;
                lock (_starts)
                {
                    _starts.Add(_clock.Elapsed);
                    count = _starts.Count;
                }

                if (address.Equals(_pending))
                {
                    ct.Register(() => _pendingResult.TrySetCanceled());
                    return _pendingResult.Task;
                }

                if (_pending != null && count == 4)
                    _pendingResult.TrySetException(new SocketException((int)SocketError.HostUnreachable));

                return Task.FromException<Socket>(new SocketException((int)SocketError.HostUnreachable));
            }
        }
    }
}
