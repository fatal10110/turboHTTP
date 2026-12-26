using System;
using System.Collections.Generic;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>Adds client-side rate limiting to <see cref="UHttpClientOptions"/>.</summary>
    public static class RateLimitOptionsExtensions
    {
        /// <summary>
        /// Adds a <see cref="RateLimitInterceptor"/> before the first interceptor with the role
        /// <see cref="InterceptorRole.Concurrency"/>, or at the end of <see cref="UHttpClientOptions.Interceptors"/> when
        /// there is none.
        /// </summary>
        /// <remarks>
        /// Call it after <c>RetryInterceptor</c> was added: every attempt has to pass the limiter. The interceptor is
        /// disposed with the client only when <see cref="UHttpClientOptions.DisposeInterceptors"/> is set; without that it
        /// needs no disposal, since it holds managed memory only.
        /// </remarks>
        /// <param name="options">The options to change.</param>
        /// <param name="policy">The limit.</param>
        /// <returns><paramref name="options"/>, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="policy"/> is null.</exception>
        public static UHttpClientOptions WithRateLimit(this UHttpClientOptions options, RateLimitPolicy policy)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            if (policy == null)
                throw new ArgumentNullException(nameof(policy));

            var interceptors = options.Interceptors ??= new List<IHttpInterceptor>();
            int index = interceptors.FindIndex(i => InterceptorOrdering.GetRole(i) == InterceptorRole.Concurrency);
            interceptors.Insert(index < 0 ? interceptors.Count : index, new RateLimitInterceptor(policy));
            return options;
        }

        /// <summary>
        /// Adds a limit of <paramref name="maxRequests"/> per <paramref name="timeWindow"/> and host that rejects requests
        /// above it, see <see cref="WithRateLimit(UHttpClientOptions, RateLimitPolicy)"/>.
        /// </summary>
        /// <param name="options">The options to change.</param>
        /// <param name="maxRequests">Requests per window, and the largest burst.</param>
        /// <param name="timeWindow">The time in which an empty bucket fills up again.</param>
        /// <returns><paramref name="options"/>, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A value is outside the range <see cref="RateLimitPolicy"/> takes.</exception>
        public static UHttpClientOptions WithRateLimit(this UHttpClientOptions options, int maxRequests, TimeSpan timeWindow)
        {
            return options.WithRateLimit(new RateLimitPolicy(maxRequests, timeWindow));
        }
    }
}
