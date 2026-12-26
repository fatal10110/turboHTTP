using System;
using System.Globalization;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// Thrown by <see cref="RateLimitInterceptor"/> for a request it did not send, because no token was free or came in
    /// time. <see cref="UHttpException.HttpError"/> has the type <see cref="UHttpErrorType.LimitExceeded"/>, which is
    /// not retryable.
    /// </summary>
    public sealed class RateLimitExceededException : UHttpException
    {
        /// <summary>
        /// The time after which a token is expected, measured when the request was refused; other requests can take that
        /// token first. Null when the policy never admits a request (<see cref="RateLimitPolicy.MaxRequests"/> is 0).
        /// </summary>
        public TimeSpan? RetryAfter { get; }

        internal RateLimitExceededException(RateLimitPolicy policy, TimeSpan? retryAfter)
            : base(new UHttpError(UHttpErrorType.LimitExceeded, FormatMessage(policy, retryAfter)))
        {
            RetryAfter = retryAfter;
        }

        // Names neither the host nor the route key: a key selector may build keys from sensitive request data.
        private static string FormatMessage(RateLimitPolicy policy, TimeSpan? retryAfter)
        {
            var hint = retryAfter.HasValue
                ? "Retry after " + retryAfter.Value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s."
                : "The policy admits no requests.";
            return string.Format(
                CultureInfo.InvariantCulture,
                "The client-side rate limit ({0} requests per {1}) refused the request. {2}",
                policy.MaxRequests,
                policy.TimeWindow,
                hint);
        }
    }
}
