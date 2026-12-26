using System;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// Reads <c>Retry-After</c> (RFC 9110 section 10.2.3) the way <c>RetryInterceptor</c> does: a pause that disagreed
    /// with its delay would refuse the retry it waited for. The two modules do not reference each other;
    /// <c>RateLimitRetryAfterTests</c> compares them.
    /// </summary>
    internal static class RetryAfterField
    {
        private const long MaxDelaySeconds = long.MaxValue / TimeSpan.TicksPerSecond;

        /// <summary>
        /// The delay the first valid value asks for: zero for a date in the past, null without a valid value. An
        /// HTTP-date is measured against the response's <c>Date</c>, which cancels clock skew, and against
        /// <paramref name="clock"/> only when that is absent or invalid.
        /// </summary>
        internal static TimeSpan? Parse(HttpHeaders headers, RateLimitClock clock)
        {
            if (headers == null)
                return null;

            var values = headers.GetValues("Retry-After");
            for (int i = 0; i < values.Count; i++)
            {
                string value = values[i];
                if (TryParseSeconds(value, out var delay))
                    return delay;

                if (HttpHeaders.TryParseHttpDate(value, out var retryAt))
                {
                    delay = retryAt - ResponseTime(headers, clock);
                    return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
                }
            }

            return null;
        }

        // Date is a singleton field (RFC 9110 section 5.3): more than one value is invalid.
        private static DateTimeOffset ResponseTime(HttpHeaders headers, RateLimitClock clock)
        {
            var values = headers.GetValues("Date");
            return values.Count == 1 && HttpHeaders.TryParseHttpDate(values[0], out var date) ? date : clock.UtcNow;
        }

        // delay-seconds = 1*DIGIT, of any length: a value TimeSpan cannot hold saturates instead of being ignored.
        private static bool TryParseSeconds(string value, out TimeSpan delay)
        {
            delay = default;
            if (string.IsNullOrEmpty(value))
                return false;

            long seconds = 0;
            for (int i = 0; i < value.Length; i++)
            {
                int digit = value[i] - '0';
                if (digit < 0 || digit > 9)
                    return false;
                if (seconds <= MaxDelaySeconds)
                    seconds = (seconds * 10) + digit;
            }

            delay = seconds > MaxDelaySeconds ? TimeSpan.MaxValue : TimeSpan.FromTicks(seconds * TimeSpan.TicksPerSecond);
            return true;
        }
    }
}
