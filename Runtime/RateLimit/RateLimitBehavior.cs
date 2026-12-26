namespace TurboHTTP.RateLimit
{
    /// <summary>What <see cref="RateLimitInterceptor"/> does with a request that finds no free token.</summary>
    public enum RateLimitBehavior
    {
        /// <summary>
        /// The request fails at once with a <see cref="RateLimitExceededException"/>. The default. Only the last 50 ms of a
        /// <c>Retry-After</c> pause are waited out, so a retry that slept for the same header is not refused because its
        /// timer fired a little early.
        /// </summary>
        Reject = 0,

        /// <summary>
        /// The request waits for a token, at most <see cref="RateLimitPolicy.MaxWaitTime"/> and at most its own
        /// <see cref="TurboHTTP.Core.UHttpRequest.Timeout"/>. A request whose token comes later than that fails at
        /// once with a <see cref="RateLimitExceededException"/> instead of waiting in vain.
        /// </summary>
        Wait = 1
    }
}
