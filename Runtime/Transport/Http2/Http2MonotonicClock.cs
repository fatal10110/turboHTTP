using System;
using System.Diagnostics;

namespace TurboHTTP.Transport.Http2
{
    internal static class Http2MonotonicClock
    {
        // Unity 2021.3's .NET Standard 2.1 profile does not expose Environment.TickCount64.
        // HTTP/2 stall detection only needs a monotonic clock and elapsed comparisons.
        private static readonly double TimestampTicksPerMillisecond =
            Stopwatch.Frequency / 1000d;

        internal static long GetTimestamp()
        {
            return Stopwatch.GetTimestamp();
        }

        internal static bool HasElapsedMilliseconds(
            long startTimestamp,
            long nowTimestamp,
            long timeoutMilliseconds)
        {
            if (timeoutMilliseconds <= 0)
                return true;

            long elapsedTimestampTicks = nowTimestamp - startTimestamp;
            if (elapsedTimestampTicks <= 0)
                return false;

            return elapsedTimestampTicks >= ToTimestampTicks(timeoutMilliseconds);
        }

        /// <summary>The timestamp ticks of a duration, rounded up: 0 only for zero or less.</summary>
        internal static long ToTimestampTicks(TimeSpan duration) => ToTimestampTicks(duration.TotalMilliseconds);

        /// <summary>
        /// The delay that covers <paramref name="timestampTicks"/> in whole milliseconds, rounded up: at least 1
        /// and at most what <c>Task.Delay</c> takes, so a longer wait needs another look.
        /// </summary>
        internal static TimeSpan ToDelay(long timestampTicks) => ToDelay(timestampTicks, TimestampTicksPerMillisecond);

        /// <summary><see cref="ToDelay(long)"/> at a given clock rate (tests: the rate differs per runtime).</summary>
        internal static TimeSpan ToDelay(long timestampTicks, double ticksPerMillisecond) =>
            TimeSpan.FromMilliseconds(Math.Min(int.MaxValue,
                Math.Max(1, Math.Ceiling(timestampTicks / ticksPerMillisecond))));

        private static long ToTimestampTicks(double milliseconds) =>
            ToTimestampTicks(milliseconds, TimestampTicksPerMillisecond);

        /// <summary><see cref="ToTimestampTicks(TimeSpan)"/> at a given clock rate (tests, as above).</summary>
        internal static long ToTimestampTicks(double milliseconds, double ticksPerMillisecond)
        {
            if (milliseconds <= 0)
                return 0;

            double timestampTicks = milliseconds * ticksPerMillisecond;
            if (timestampTicks >= long.MaxValue)
                return long.MaxValue;

            return (long)Math.Ceiling(timestampTicks);
        }
    }
}
