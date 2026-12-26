namespace TurboHTTP.RateLimit
{
    /// <summary>What <see cref="RateLimitInterceptor"/> does with a request that finds no free token.</summary>
    public enum RateLimitBehavior
    {
        /// <summary>
        /// The request fails at once with a <see cref="RateLimitExceededException"/>. The default. Only the end of a
        /// <c>Retry-After</c> pause is waited out, and only when a token is free then: the last 50 ms by any request, and
        /// all of it by the retry of a request whose own 429 paused the bucket, at most
        /// <see cref="RateLimitPolicy.MaxRetryAfterPause"/> and its own
        /// <see cref="TurboHTTP.Core.UHttpRequest.Timeout"/>. Such a retry is not refused because its timer fired a
        /// little early or because the 429 of another request extended the pause.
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
