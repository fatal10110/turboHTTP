using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.RateLimit
{
    /// <summary>The time source of the rate limiter; tests replace it.</summary>
    internal abstract class RateLimitClock
    {
        internal static readonly RateLimitClock System = new SystemClock();

        /// <summary>Monotonic time in <see cref="TimeSpan"/> ticks. The origin is arbitrary.</summary>
        internal abstract long Ticks { get; }

        /// <summary>Wall-clock time, only for an HTTP-date <c>Retry-After</c> on a response without a valid <c>Date</c>.</summary>
        internal abstract DateTimeOffset UtcNow { get; }

        internal abstract Task Delay(TimeSpan delay, CancellationToken cancellationToken);

        private sealed class SystemClock : RateLimitClock
        {
            internal override long Ticks
            {
                get
                {
                    // Whole seconds and the rest apart, so the product cannot overflow with a 1 GHz counter.
                    long timestamp = Stopwatch.GetTimestamp();
                    long frequency = Stopwatch.Frequency;
                    return (timestamp / frequency * TimeSpan.TicksPerSecond) +
                           (timestamp % frequency * TimeSpan.TicksPerSecond / frequency);
                }
            }

            internal override DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

            internal override Task Delay(TimeSpan delay, CancellationToken cancellationToken)
            {
                return Task.Delay(delay, cancellationToken);
            }
        }
    }
}
