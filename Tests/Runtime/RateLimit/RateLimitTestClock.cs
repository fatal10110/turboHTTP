using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>A clock that moves only when a test says so; a delay ends when the clock reaches its end.</summary>
    internal sealed class RateLimitTestClock : RateLimitClock
    {
        private readonly object _gate = new object();
        private readonly List<PendingDelay> _pending = new List<PendingDelay>();
        private readonly List<TimeSpan> _started = new List<TimeSpan>();
        private readonly SemaphoreSlim _delayStarted = new SemaphoreSlim(0);

        private long _ticks = TimeSpan.FromDays(1).Ticks;
        private long _utcTicks = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        internal override long Ticks => Interlocked.Read(ref _ticks);

        internal override DateTimeOffset UtcNow => new DateTimeOffset(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        /// <summary>The length of every delay asked for so far.</summary>
        internal TimeSpan[] Delays
        {
            get
            {
                lock (_gate)
                    return _started.ToArray();
            }
        }

        /// <summary>Completes once per started delay, also for delays started before the call.</summary>
        internal Task NextDelayAsync() => _delayStarted.WaitAsync();

        internal override Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            var pending = new PendingDelay(Ticks + delay.Ticks);
            lock (_gate)
            {
                _started.Add(delay);
                _pending.Add(pending);
            }

            cancellationToken.Register(() => pending.Source.TrySetCanceled(cancellationToken));
            _delayStarted.Release();
            return pending.Source.Task;
        }

        /// <summary>Moves both clocks; a negative time models a clock that steps back.</summary>
        internal void Advance(TimeSpan time)
        {
            Interlocked.Add(ref _utcTicks, time.Ticks);
            long now = Interlocked.Add(ref _ticks, time.Ticks);
            var due = new List<PendingDelay>();
            lock (_gate)
            {
                for (int i = _pending.Count - 1; i >= 0; i--)
                {
                    if (_pending[i].EndTicks > now)
                        continue;
                    due.Add(_pending[i]);
                    _pending.RemoveAt(i);
                }
            }

            foreach (var delay in due)
                delay.Source.TrySetResult(true);
        }

        private sealed class PendingDelay
        {
            internal readonly long EndTicks;

            internal readonly TaskCompletionSource<bool> Source =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal PendingDelay(long endTicks)
            {
                EndTicks = endTicks;
            }
        }
    }
}
