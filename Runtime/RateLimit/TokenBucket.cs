using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// A token bucket without locks. The token count is not stored: <see cref="_fullAt"/> is the time at which the
    /// bucket is full again, and taking a token moves it one refill interval later by compare-exchange. Refill needs no
    /// writer, integer ticks cannot drift, and a clock that steps back yields fewer tokens, never more.
    /// </summary>
    /// <remarks>
    /// A waiter reserves nothing. It sleeps until the token at its place in the queue is due and then takes one like any
    /// other caller, so a cancelled wait has nothing to give back. The only trace of a waiter is <see cref="_waiters"/>.
    /// </remarks>
    internal sealed class TokenBucket
    {
        /// <summary>
        /// The end of a pause is waited out, even by a caller that may not wait, when it is at most this close. RetryInterceptor sleeps
        /// for the same Retry-After, but Task.Delay cuts it to whole milliseconds and the system timer can fire up to
        /// one period (about 16 ms on Windows) before the monotonic clock gets there.
        /// </summary>
        internal const long PauseEndToleranceTicks = 50 * TimeSpan.TicksPerMillisecond;

        private readonly RateLimitClock _clock;
        private readonly int _capacity;
        private readonly long _interval;
        private readonly long _burst;

        // Monotonic ticks. Read and written only through Interlocked: a plain 64-bit access can tear on 32-bit IL2CPP.
        // Both only ever grow.
        private long _fullAt;
        private long _pausedUntil;

        // Callers inside WaitAsync. Interlocked.
        private int _waiters;

        internal TokenBucket(int capacity, TimeSpan window, RateLimitClock clock)
        {
            _clock = clock;
            _capacity = capacity;
            // Rounded up to a whole tick, so the configured rate is never exceeded.
            _interval = capacity == 0 ? 0 : (window.Ticks + capacity - 1) / capacity;
            _burst = _interval * capacity;
            _fullAt = clock.Ticks;
            _pausedUntil = _fullAt;
        }

        private TokenBucket(TokenBucket source)
        {
            _clock = source._clock;
            _capacity = source._capacity;
            _interval = source._interval;
            _burst = source._burst;
            _fullAt = Interlocked.Read(ref source._fullAt);
            _pausedUntil = Interlocked.Read(ref source._pausedUntil);
        }

        /// <summary>A new bucket with the tokens and the pause this one has now.</summary>
        internal TokenBucket Copy() => new TokenBucket(this);

        /// <summary>Tokens in the bucket now, also while it is paused.</summary>
        internal int AvailableTokens
        {
            get
            {
                if (_capacity == 0)
                    return 0;

                long missing = Math.Max(0, Interlocked.Read(ref _fullAt) - _clock.Ticks);
                return (int)(Math.Max(0, _burst - missing) / _interval);
            }
        }

        internal int WaiterCount => Volatile.Read(ref _waiters);

        /// <summary>True when the bucket is full and not paused, i.e. in the same state as a new one.</summary>
        internal bool IsIdle
        {
            get
            {
                long now = _clock.Ticks;
                return Interlocked.Read(ref _fullAt) <= now && Interlocked.Read(ref _pausedUntil) <= now;
            }
        }

        /// <summary>
        /// Gives out no token for <paramref name="duration"/> from now. It never shortens a running pause. The bucket
        /// keeps refilling meanwhile.
        /// </summary>
        internal void Pause(TimeSpan duration)
        {
            long until = _clock.Ticks + duration.Ticks;
            long current = Interlocked.Read(ref _pausedUntil);
            while (current < until)
            {
                long seen = Interlocked.CompareExchange(ref _pausedUntil, until, current);
                if (seen == current)
                    return;
                current = seen;
            }
        }

        /// <summary>Takes a token when one is free now.</summary>
        internal bool TryAcquire() => TryAcquire(_clock.Ticks);

        private bool TryAcquire(long now)
        {
            if (_capacity == 0 || Interlocked.Read(ref _pausedUntil) > now)
                return false;

            long fullAt = Interlocked.Read(ref _fullAt);
            while (true)
            {
                long next = Math.Max(fullAt, now) + _interval;
                if (next - now > _burst)
                    return false;

                long seen = Interlocked.CompareExchange(ref _fullAt, next, fullAt);
                if (seen == fullAt)
                    return true;
                fullAt = seen;
            }
        }

        /// <summary>
        /// Takes a token now, or waits for one that is due within <paramref name="maxWait"/>, or refuses at once.
        /// Completes synchronously and without allocating unless it waits.
        /// </summary>
        /// <param name="maxWait">Longest wait; zero to refuse instead of waiting.</param>
        /// <param name="cancellationToken">Ends the wait.</param>
        /// <param name="shutdown">Ends the wait too; not looked at unless the call waits.</param>
        /// <param name="maxPauseWait">
        /// Longest wait for the end of a pause, when that is all the caller waits for: a token is there for it then.
        /// </param>
        internal ValueTask<TokenResult> AcquireAsync(
            TimeSpan maxWait,
            CancellationToken cancellationToken,
            CancellationToken shutdown = default,
            TimeSpan maxPauseWait = default)
        {
            if (_capacity == 0)
                return new ValueTask<TokenResult>(TokenResult.Never);

            int ahead = Volatile.Read(ref _waiters);
            while (true)
            {
                long now = _clock.Ticks;
                if (!TryAdmit(now, ahead, maxWait.Ticks, maxPauseWait.Ticks, out long wait))
                    return new ValueTask<TokenResult>(TokenResult.Refused(wait));
                if (wait == 0)
                    return new ValueTask<TokenResult>(TokenResult.Taken(waited: 0));

                // The place in the queue and the decision that it is worth waiting there belong together.
                int seen = Interlocked.CompareExchange(ref _waiters, ahead + 1, ahead);
                if (seen == ahead)
                    return WaitAsync(now, wait, maxWait.Ticks, maxPauseWait.Ticks, cancellationToken, shutdown);
                ahead = seen;
            }
        }

        // The caller has already counted this waiter.
        private async ValueTask<TokenResult> WaitAsync(
            long started,
            long wait,
            long maxWait,
            long maxPauseWait,
            CancellationToken cancellationToken,
            CancellationToken shutdown)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown);
                while (true)
                {
                    // Up to the next whole millisecond: Task.Delay would cut the fraction off and wake too early.
                    long milliseconds = (wait + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
                    await _clock.Delay(TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond), linked.Token)
                        .ConfigureAwait(false);

                    // Its turn has come. A new pause, an early timer or a lost race can still send it back to sleep.
                    long now = _clock.Ticks;
                    long waited = Math.Max(0, now - started);
                    if (!TryAdmit(now, 0, maxWait - waited, maxPauseWait - waited, out wait))
                        return TokenResult.Refused(wait);
                    if (wait == 0)
                        return TokenResult.Taken(waited);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _waiters);
            }
        }

        // True with wait 0: a token was taken. True with a wait: it is due then and that is soon enough. False: it is not.
        private bool TryAdmit(long now, int ahead, long maxWait, long maxPauseWait, out long wait)
        {
            while (true)
            {
                long pauseLeft = Interlocked.Read(ref _pausedUntil) - now;
                // Tokens are handed out from the end of the pause on, and the bucket holds at most _burst of them then.
                long fullLeft = Math.Max(Interlocked.Read(ref _fullAt) - now, Math.Max(pauseLeft, 0));
                long tokenLeft = fullLeft - _burst + ((ahead + 1L) * _interval);
                wait = Math.Max(pauseLeft, tokenLeft);
                if (wait > 0)
                {
                    return wait <= maxWait ||
                           (pauseLeft >= tokenLeft && wait <= Math.Max(maxPauseWait, PauseEndToleranceTicks));
                }

                wait = 0;
                if (TryAcquire(now))
                    return true;
                // Another caller took the token, or a pause began, since the reads above.
            }
        }

        /// <summary>The outcome of <see cref="AcquireAsync"/>.</summary>
        internal readonly struct TokenResult
        {
            private readonly long _ticks;

            private TokenResult(bool acquired, long ticks)
            {
                Acquired = acquired;
                _ticks = ticks;
            }

            internal static TokenResult Never => new TokenResult(false, -1);
            internal static TokenResult Taken(long waited) => new TokenResult(true, waited);
            internal static TokenResult Refused(long retryAfter) => new TokenResult(false, retryAfter);

            internal bool Acquired { get; }

            /// <summary>How long the caller waited for the token it took.</summary>
            internal TimeSpan Waited => Acquired ? TimeSpan.FromTicks(_ticks) : TimeSpan.Zero;

            /// <summary>When a refused caller can expect a token; null for never.</summary>
            internal TimeSpan? RetryAfter => Acquired || _ticks < 0 ? (TimeSpan?)null : TimeSpan.FromTicks(_ticks);
        }
    }
}
