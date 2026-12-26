using System;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// Immutable settings of a <see cref="RateLimitInterceptor"/>: how many requests per time window, which requests
    /// share a token bucket, and what happens when the bucket is empty.
    /// </summary>
    /// <remarks>
    /// <para><b>Rate:</b> a bucket holds up to <see cref="MaxRequests"/> tokens, starts full and gets one token back
    /// every <see cref="TimeWindow"/> / <see cref="MaxRequests"/>. An idle bucket therefore lets a burst of
    /// <see cref="MaxRequests"/> requests through and then the steady rate, so a single window that begins with a full
    /// bucket can carry close to twice <see cref="MaxRequests"/>. For a server that counts fixed windows strictly,
    /// configure half of its limit.</para>
    /// <para><b>Scope:</b> one bucket per host by default. <c>perHost: false</c> without a <see cref="KeySelector"/>
    /// is one bucket for every request; a <see cref="KeySelector"/> gives each route its own bucket, on each host
    /// or, with <c>perHost: false</c>, across hosts.</para>
    /// </remarks>
    public sealed class RateLimitPolicy
    {
        // Every duration stays within what Task.Delay takes, which also keeps the tick arithmetic far from overflow.
        internal static readonly TimeSpan MaxDuration = TimeSpan.FromMilliseconds(int.MaxValue);

        private static readonly TimeSpan DefaultTimeWindow = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan DefaultMaxWaitTime = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan DefaultMaxRetryAfterPause = TimeSpan.FromMinutes(1);

        /// <summary>Creates a policy; the defaults are 60 requests per minute and host, rejecting above that.</summary>
        /// <param name="maxRequests">Requests per <paramref name="timeWindow"/>, and the largest burst. 0 rejects every request.</param>
        /// <param name="timeWindow">The time in which an empty bucket fills up again. Null is one minute.</param>
        /// <param name="perHost">True for separate buckets per host and port, false to share them across hosts.</param>
        /// <param name="behaviorWhenLimited">What happens to a request that finds no token.</param>
        /// <param name="maxWaitTime">Longest wait for a token with <see cref="RateLimitBehavior.Wait"/>. Null is 30 seconds.</param>
        /// <param name="maxRetryAfterPause">
        /// Longest pause a 429 response can impose with <c>Retry-After</c>. Null is one minute; <see cref="TimeSpan.Zero"/>
        /// ignores the header.
        /// </param>
        /// <param name="keySelector">Returns the route of a request, see <see cref="KeySelector"/>. Null for no routes.</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="maxRequests"/> is negative, <paramref name="timeWindow"/> is not positive, another duration is
        /// negative, a duration is longer than <see cref="int.MaxValue"/> milliseconds (about 24 days), or
        /// <paramref name="behaviorWhenLimited"/> is not a defined value.
        /// </exception>
        public RateLimitPolicy(
            int maxRequests = 60,
            TimeSpan? timeWindow = null,
            bool perHost = true,
            RateLimitBehavior behaviorWhenLimited = RateLimitBehavior.Reject,
            TimeSpan? maxWaitTime = null,
            TimeSpan? maxRetryAfterPause = null,
            Func<UHttpRequest, string> keySelector = null)
        {
            if (maxRequests < 0)
                throw new ArgumentOutOfRangeException(nameof(maxRequests), maxRequests, "Must not be negative.");
            if (behaviorWhenLimited != RateLimitBehavior.Reject && behaviorWhenLimited != RateLimitBehavior.Wait)
                throw new ArgumentOutOfRangeException(nameof(behaviorWhenLimited), behaviorWhenLimited, "Must be Reject or Wait.");

            MaxRequests = maxRequests;
            TimeWindow = Validate(timeWindow ?? DefaultTimeWindow, nameof(timeWindow));
            if (TimeWindow == TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeWindow), timeWindow, "Must be greater than zero.");
            PerHost = perHost;
            BehaviorWhenLimited = behaviorWhenLimited;
            MaxWaitTime = Validate(maxWaitTime ?? DefaultMaxWaitTime, nameof(maxWaitTime));
            MaxRetryAfterPause = Validate(maxRetryAfterPause ?? DefaultMaxRetryAfterPause, nameof(maxRetryAfterPause));
            KeySelector = keySelector;
        }

        /// <summary>Requests per <see cref="TimeWindow"/>, and the largest burst. 0 rejects every request.</summary>
        public int MaxRequests { get; }

        /// <summary>The time in which an empty bucket fills up again.</summary>
        public TimeSpan TimeWindow { get; }

        /// <summary>
        /// True when each host has its own buckets. A host is the URI's host with its port, where the default ports of
        /// <c>http</c> and <c>https</c> count as the same one.
        /// </summary>
        public bool PerHost { get; }

        /// <summary>What happens to a request that finds no token.</summary>
        public RateLimitBehavior BehaviorWhenLimited { get; }

        /// <summary>
        /// Longest wait for a token with <see cref="RateLimitBehavior.Wait"/>. A request with a shorter
        /// <see cref="UHttpRequest.Timeout"/> waits at most that long.
        /// </summary>
        public TimeSpan MaxWaitTime { get; }

        /// <summary>
        /// Longest pause that one 429 response can impose with <c>Retry-After</c> (RFC 9110 section 10.2.3);
        /// <see cref="TimeSpan.Zero"/> ignores the header.
        /// </summary>
        public TimeSpan MaxRetryAfterPause { get; }

        /// <summary>
        /// Returns the route of a request: requests with the same route (compared ordinally) share a bucket. Null when
        /// the policy has no routes. A selector that returns null exempts that request from the limit.
        /// </summary>
        /// <remarks>
        /// It runs for every attempt, on whatever thread sends it, so it must be thread-safe and quick, and an exception
        /// it throws fails the request. Return a small set of values (an endpoint name, not the full URL): beyond
        /// 1024 buckets in use at once, further routes share one bucket.
        /// </remarks>
        public Func<UHttpRequest, string> KeySelector { get; }

        private static TimeSpan Validate(TimeSpan value, string name)
        {
            if (value < TimeSpan.Zero || value > MaxDuration)
            {
                throw new ArgumentOutOfRangeException(
                    name, value, "Must not be negative or longer than int.MaxValue milliseconds (about 24 days).");
            }

            return value;
        }
    }
}
