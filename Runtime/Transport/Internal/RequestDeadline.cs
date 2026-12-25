using System;
using System.Diagnostics;
using System.Threading;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// The one token source and the one timer of a dispatched request (#823). <see cref="Token"/> fires for the
    /// caller's cancel, the transport's dispose, the request deadline, and for the first-byte bound of a reused
    /// HTTP/1.1 connection (#47), which borrows the timer while the request waits for that byte.
    /// <para>
    /// An expired first-byte bound does not end the request: it is <see cref="FirstByteExpired"/>, which is neither a
    /// timeout nor a cancellation, until <see cref="RenewAfterFirstByteExpiry"/> gives the retry a new token under the
    /// same deadline. That is the only path that makes a second source: a cancelled one cannot be used again.
    /// </para>
    /// <para>
    /// Only the dispatch flow calls the members; the timer callback runs beside it. The lock on this instance guards
    /// every mutable field. A timer callback that was already queued when the flow moved the timer finds
    /// <c>_dueAt</c> in the future and arms the timer again, so it never cancels for a bound that no longer
    /// applies; <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> cannot tell the two apart.
    /// </para>
    /// </summary>
    internal sealed class RequestDeadline : IDisposable
    {
        private const long Never = long.MaxValue;

        private static readonly TimerCallback s_onTimer = static state => ((RequestDeadline)state).OnTimer();

        private readonly CancellationToken _callerToken;
        private readonly CancellationToken _transportLifetimeToken;
        private readonly long _deadlineAt;

        private CancellationTokenSource _source;
        private Timer _timer;
        private long _dueAt = Never;
        private FirstBytePhase _firstByte;
        private bool _disposed;

        /// <param name="timeout">
        /// The request timeout, at most <see cref="int.MaxValue"/> milliseconds, or
        /// <see cref="Timeout.InfiniteTimeSpan"/> for none. It starts now.
        /// </param>
        /// <param name="callerToken">The caller's cancellation.</param>
        /// <param name="transportLifetimeToken">Cancelled by the transport's Dispose (#858).</param>
        internal RequestDeadline(
            TimeSpan timeout, CancellationToken callerToken, CancellationToken transportLifetimeToken)
        {
            _callerToken = callerToken;
            _transportLifetimeToken = transportLifetimeToken;
            _deadlineAt = timeout == Timeout.InfiniteTimeSpan ? Never : TimestampAfter(timeout);
            _source = CancellationTokenSource.CreateLinkedTokenSource(callerToken, transportLifetimeToken);
            lock (this)
                Arm(_deadlineAt);
        }

        private enum FirstBytePhase
        {
            NotWaiting,
            Waiting,
            Expired
        }

        /// <summary>
        /// The request's source. Cancelled while neither the caller nor the transport cancelled means the deadline
        /// passed, unless <see cref="FirstByteExpired"/>.
        /// </summary>
        internal CancellationTokenSource Source => _source;

        /// <summary>The request's token. <see cref="RenewAfterFirstByteExpiry"/> replaces it: read it again after a retry.</summary>
        internal CancellationToken Token => _source.Token;

        /// <summary>True from the expiry of the first-byte bound until <see cref="RenewAfterFirstByteExpiry"/>.</summary>
        internal bool FirstByteExpired
        {
            get
            {
                lock (this)
                    return _firstByte == FirstBytePhase.Expired;
            }
        }

        /// <summary>True once the caller cancelled or the transport was disposed.</summary>
        internal bool IsCancelledByCallerOrTransport =>
            _callerToken.IsCancellationRequested || _transportLifetimeToken.IsCancellationRequested;

        /// <summary>
        /// Bounds the wait for the first response byte. A bound at or past the request deadline changes nothing: the
        /// deadline fires first and is a timeout.
        /// </summary>
        internal void BeginFirstByteWait(TimeSpan bound)
        {
            lock (this)
            {
                long firstByteAt = TimestampAfter(bound);
                if (_disposed || firstByteAt >= _deadlineAt)
                    return;

                _firstByte = FirstBytePhase.Waiting;
                Arm(firstByteAt);
            }
        }

        /// <summary>
        /// Ends the wait and gives the timer back to the request deadline. False when the bound expired first: the
        /// connection is closed, or about to be, whatever the read returned.
        /// </summary>
        internal bool EndFirstByteWait()
        {
            lock (this)
            {
                if (_firstByte == FirstBytePhase.Expired)
                    return false;

                if (_firstByte == FirstBytePhase.Waiting)
                {
                    _firstByte = FirstBytePhase.NotWaiting;
                    Arm(_deadlineAt);
                }

                return true;
            }
        }

        /// <summary>
        /// Replaces the source the first-byte bound cancelled, for the retry on a new connection. The deadline stays
        /// the one of the first attempt. Call it when nothing uses the old token anymore.
        /// </summary>
        internal void RenewAfterFirstByteExpiry()
        {
            // Linked to both causes again, so a cancel that came meanwhile cancels the new source at once.
            var renewed = CancellationTokenSource.CreateLinkedTokenSource(_callerToken, _transportLifetimeToken);
            CancellationTokenSource expired;
            lock (this)
            {
                expired = _source;
                _source = renewed;
                _firstByte = FirstBytePhase.NotWaiting;
                Arm(_deadlineAt);
            }

            expired.Dispose();
        }

        /// <summary>The timer callback; tests call it to replay one that was queued before the timer moved.</summary>
        internal void OnTimer()
        {
            CancellationTokenSource expired;
            lock (this)
            {
                if (_disposed || _dueAt == Never)
                    return;

                if (Stopwatch.GetTimestamp() < _dueAt)
                {
                    Arm(_dueAt);
                    return;
                }

                _dueAt = Never;
                if (_firstByte == FirstBytePhase.Waiting)
                    _firstByte = FirstBytePhase.Expired;
                expired = _source;
            }

            // Outside the lock: it runs the callbacks registered on the token.
            try
            {
                expired.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The dispatch ended, or renewed the source, at the same moment.
            }
        }

        public void Dispose()
        {
            lock (this)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _timer?.Dispose();
            }

            _source.Dispose();
        }

        // Under the lock.
        private void Arm(long dueAt)
        {
            _dueAt = dueAt;
            if (dueAt == Never)
            {
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            // Rounded up: a timer that fires early only arms itself again.
            double remainingMs = (dueAt - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
            long dueMs = Math.Max(0L, (long)Math.Ceiling(remainingMs));
            if (_timer == null)
                _timer = new Timer(s_onTimer, this, dueMs, Timeout.Infinite);
            else
                _timer.Change(dueMs, Timeout.Infinite);
        }

        private static long TimestampAfter(TimeSpan delay) =>
            Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);
    }
}
