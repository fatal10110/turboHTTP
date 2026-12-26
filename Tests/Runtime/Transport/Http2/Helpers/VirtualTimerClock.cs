using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// A virtual clock for the maintenance and keep-alive loops of an <see cref="Http2Connection"/> (#690): a delay
    /// ends only when <see cref="Advance"/> reaches its due time, so a test never waits for wall-clock time. The
    /// timestamps are real ones plus the time advanced, so they compare with those the connection takes itself.
    /// </summary>
    internal sealed class VirtualTimerClock
    {
        private readonly object _gate = new object();
        private readonly List<PendingDelay> _pending = new List<PendingDelay>();
        private TimeSpan _now;
        private int _delaysStarted;

        /// <summary>Delays requested so far: one that does not grow means no loop runs, on any thread.</summary>
        internal int DelaysStarted => Volatile.Read(ref _delaysStarted);

        /// <summary>Delays not due yet, whatever their length.</summary>
        internal int PendingDelays
        {
            get
            {
                lock (_gate)
                    return _pending.Count;
            }
        }

        /// <summary>
        /// Limits that run on this clock. The stall timeout is far longer than what a test advances before it
        /// means to pass it: a frame write is stamped with real time, so one that is in flight at a tick looks as
        /// old as all the time advanced so far.
        /// </summary>
        internal Http2Connection.TestTuning Tune() => new Http2Connection.TestTuning
        {
            TimerDelay = DelayAsync,
            TimerClock = GetTimestamp,
            StallTimeoutMilliseconds = 600000
        };

        /// <summary>Delays of length <paramref name="interval"/> not due yet.</summary>
        internal int Pending(TimeSpan interval)
        {
            lock (_gate)
            {
                int count = 0;
                for (int i = 0; i < _pending.Count; i++)
                {
                    if (_pending[i].Interval == interval)
                        count++;
                }

                return count;
            }
        }

        /// <summary>
        /// Moves time forward and ends every delay that falls due, in due order. A loop resumes inside this call
        /// where the runtime allows it, so what a tick allocates is allocated on the calling thread.
        /// </summary>
        internal void Advance(TimeSpan by)
        {
            TimeSpan target;
            lock (_gate)
                target = _now + by;

            while (true)
            {
                PendingDelay due = null;
                lock (_gate)
                {
                    for (int i = 0; i < _pending.Count; i++)
                    {
                        if (_pending[i].DueAt <= target && (due == null || _pending[i].DueAt < due.DueAt))
                            due = _pending[i];
                    }

                    if (due == null)
                    {
                        _now = target;
                        return;
                    }

                    _pending.Remove(due);
                    _now = due.DueAt;
                }

                due.Complete();
            }
        }

        private long GetTimestamp()
        {
            lock (_gate)
                return Http2MonotonicClock.GetTimestamp() + Http2MonotonicClock.ToTimestampTicks(_now);
        }

        private Task DelayAsync(TimeSpan interval, CancellationToken ct)
        {
            Interlocked.Increment(ref _delaysStarted);
            lock (_gate)
            {
                var delay = new PendingDelay(interval, _now + interval);
                // Registered before the delay becomes visible (#1941): a test that sees it and cancels finds it gone
                // when Cancel returns. A Cancel on another thread waits in Remove until the delay was added; a token
                // that is already cancelled runs the callback here, and the delay is never added.
                delay.CancelWith(ct, Remove);
                if (!delay.Task.IsCompleted)
                    _pending.Add(delay);
                return delay.Task;
            }
        }

        private void Remove(PendingDelay delay)
        {
            lock (_gate)
                _pending.Remove(delay);
        }

        private sealed class PendingDelay
        {
            private readonly TaskCompletionSource<bool> _source = new TaskCompletionSource<bool>();
            private CancellationTokenRegistration _registration;

            internal PendingDelay(TimeSpan interval, TimeSpan dueAt)
            {
                Interval = interval;
                DueAt = dueAt;
            }

            internal TimeSpan Interval { get; }
            internal TimeSpan DueAt { get; }
            internal Task Task => _source.Task;

            internal void CancelWith(CancellationToken ct, Action<PendingDelay> remove)
            {
                _registration = ct.Register(() =>
                {
                    remove(this);
                    _source.TrySetCanceled(ct);
                });
            }

            internal void Complete()
            {
                _registration.Dispose();
                _source.TrySetResult(true);
            }
        }
    }
}
