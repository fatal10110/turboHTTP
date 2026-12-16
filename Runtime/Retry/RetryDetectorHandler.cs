using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Retry
{
    internal sealed class RetryDetectorHandler : IHttpHandler
    {
        private readonly IHttpHandler _inner;
        private readonly CancellationToken _dispatchCancellationToken;
        private readonly TimeSpan _responseDiscardTimeout;
        private readonly TimeSpan _maxRetryAfter;
        private readonly RetryPolicy _policy;
        private bool _committed;
        private bool _forwardRequestStart;

        internal RetryDetectorHandler(
            IHttpHandler inner,
            CancellationToken dispatchCancellationToken,
            TimeSpan responseDiscardTimeout,
            RetryPolicy policy)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _dispatchCancellationToken = dispatchCancellationToken;
            if (responseDiscardTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(responseDiscardTimeout));

            _responseDiscardTimeout = responseDiscardTimeout;
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _maxRetryAfter = policy.MaxDelay;
        }

        internal bool WasRetryable { get; private set; }
        internal bool WasCommitted => _committed;
        internal bool DeliveredError { get; private set; }
        internal TimeSpan? RetryAfterDelay { get; private set; }

        /// <summary>
        /// True when the last response had a retryable status (<see cref="RetryPolicy.RetryableStatusCodes"/>) whose <c>Retry-After</c> exceeded the
        /// policy's <c>MaxDelay</c>; the response was then delivered to the caller instead of retried.
        /// </summary>
        internal bool RetryAfterExceededCap { get; private set; }

        internal void Reset(bool forwardRequestStart)
        {
            WasRetryable = false;
            _committed = false;
            DeliveredError = false;
            RetryAfterDelay = null;
            RetryAfterExceededCap = false;
            _forwardRequestStart = forwardRequestStart;
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            if (_forwardRequestStart)
            {
                _forwardRequestStart = false;
                _inner.OnRequestStart(request, context);
            }
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            // Only the policy's statuses are retried (default 500, 502, 503, 504; #513). Any other
            // status, including 501, 505 and 511, is committed to the caller below.
            if (_policy.IsRetryableStatus(statusCode))
            {
                var retryAfter = ParseRetryAfter(headers);
                if (retryAfter.HasValue && retryAfter.Value > _maxRetryAfter)
                {
                    // The server asked for a longer pause than the policy allows. Retrying earlier
                    // than asked would ignore Retry-After; waiting would let the server park the call.
                    // Deliver this response to the caller instead (fail fast, header intact).
                    RetryAfterExceededCap = true;
                    RetryAfterDelay = retryAfter;
                    _committed = true;
                    await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                    return;
                }

                // Retryable responses are suppressed so the outer interceptor can re-dispatch.
                WasRetryable = true;
                RetryAfterDelay = retryAfter;
                if (body != null)
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                return;
            }

            _committed = true;
            await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            if (_policy.IsRetryableError(error))
            {
                WasRetryable = true;
                if (_committed)
                {
                    DeliveredError = true;
                    _inner.OnResponseError(error, context);
                }

                return;
            }

            DeliveredError = true;
            _inner.OnResponseError(error, context);
        }

        private async ValueTask DiscardBodyAsync(IResponseBodySource body)
        {
            await ResponseBodyDiscardHelper
                .DiscardAsync(body, _dispatchCancellationToken, _responseDiscardTimeout)
                .ConfigureAwait(false);
        }

        private static TimeSpan? ParseRetryAfter(HttpHeaders headers)
        {
            if (headers == null)
                return null;

            var values = headers.GetValues("Retry-After");
            for (int i = 0; i < values.Count; i++)
            {
                string value = values[i];
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                if (TryParseDelaySeconds(value, out var delaySeconds))
                    return delaySeconds;

                if (DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var retryAt))
                {
                    var delay = retryAt - DateTimeOffset.UtcNow;
                    return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
                }
            }

            return null;
        }

        // Whole seconds TimeSpan can hold; a larger delay saturates to TimeSpan.MaxValue.
        private const long MaxDelaySeconds = long.MaxValue / TimeSpan.TicksPerSecond;

        /// <summary>
        /// Parses <c>delay-seconds = 1*DIGIT</c> (RFC 9110 section 10.2.3) of any length: a value too
        /// large for <see cref="TimeSpan"/> (including one beyond <see cref="long.MaxValue"/>) saturates
        /// to <see cref="TimeSpan.MaxValue"/> instead of being treated as absent (#515), so it stays
        /// above any <see cref="RetryPolicy.MaxDelay"/> and the response is returned to the caller.
        /// </summary>
        internal static bool TryParseDelaySeconds(string value, out TimeSpan delay)
        {
            delay = default;
            if (string.IsNullOrEmpty(value))
                return false;

            long seconds = 0;
            bool saturated = false;
            for (int i = 0; i < value.Length; i++)
            {
                int digit = value[i] - '0';
                if (digit < 0 || digit > 9)
                    return false;

                if (!saturated)
                {
                    if (seconds > (MaxDelaySeconds - digit) / 10)
                        saturated = true;
                    else
                        seconds = (seconds * 10) + digit;
                }
            }

            delay = saturated ? TimeSpan.MaxValue : TimeSpan.FromTicks(seconds * TimeSpan.TicksPerSecond);
            return true;
        }
    }
}
