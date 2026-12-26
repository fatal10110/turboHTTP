using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Retry
{
    internal sealed class RetryDetectorHandler : IHttpHandler
    {
        private static readonly Func<DateTimeOffset> SystemUtcNow = () => DateTimeOffset.UtcNow;

        private readonly IHttpHandler _inner;
        private readonly CancellationToken _dispatchCancellationToken;
        private readonly TimeSpan _responseDiscardTimeout;
        private readonly TimeSpan _maxRetryAfter;
        private readonly RetryPolicy _policy;
        private readonly Func<DateTimeOffset> _utcNow;
        private bool _committed;
        private bool _forwardRequestStart;
        private bool _observeBody;

        internal RetryDetectorHandler(
            IHttpHandler inner,
            CancellationToken dispatchCancellationToken,
            TimeSpan responseDiscardTimeout,
            RetryPolicy policy,
            Func<DateTimeOffset> utcNow = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _dispatchCancellationToken = dispatchCancellationToken;
            if (responseDiscardTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(responseDiscardTimeout));

            _responseDiscardTimeout = responseDiscardTimeout;
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _maxRetryAfter = policy.MaxDelay;
            _utcNow = utcNow ?? SystemUtcNow;
        }

        internal bool WasRetryable { get; private set; }
        internal bool WasCommitted => _committed;
        internal bool DeliveredError { get; private set; }

        /// <summary>
        /// True when the body of the committed response failed before the response-start callback completed.
        /// Always false for the first attempt, which records no outcome.
        /// </summary>
        internal bool BodyFailed { get; private set; }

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
            BodyFailed = false;
            RetryAfterDelay = null;
            RetryAfterExceededCap = false;
            _forwardRequestStart = forwardRequestStart;
            // Only the first attempt forwards the request start, and it never reports RetrySucceeded.
            _observeBody = !forwardRequestStart;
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
                var retryAfter = ParseRetryAfter(headers, _utcNow);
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
                    await DiscardBodyAsync(body, context).ConfigureAwait(false);
                return;
            }

            _committed = true;
            if (_observeBody)
            {
                BodyFailed = await RetryObservedBodySource
                    .DeliverAsync(_inner, statusCode, headers, body, context)
                    .ConfigureAwait(false);
                return;
            }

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

        private ValueTask DiscardBodyAsync(IResponseBodySource body, RequestContext context)
        {
            // #514: the transport's bounded self-drain when it has one, else at most 64 KiB are read
            // before the body is aborted.
            return context.DiscardResponseBodyAsync(body, _responseDiscardTimeout, _dispatchCancellationToken);
        }

        /// <summary>
        /// Parses <c>Retry-After</c> (RFC 9110 section 10.2.3). An HTTP-date is absolute, so it is
        /// measured against the response's <c>Date</c> (section 6.6.1, the origin's clock), which
        /// cancels any skew between the origin's clock and <paramref name="utcNow"/>; the local clock
        /// is used only when <c>Date</c> is absent or invalid (#516). A date in the past is zero.
        /// </summary>
        internal static TimeSpan? ParseRetryAfter(HttpHeaders headers, Func<DateTimeOffset> utcNow)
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

                if (TryParseHttpDate(value, out var retryAt))
                {
                    var now = TryGetResponseDate(headers, out var responseDate)
                        ? responseDate
                        : (utcNow ?? SystemUtcNow)();
                    var delay = retryAt - now;
                    return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
                }
            }

            return null;
        }

        // Date is a singleton field (RFC 9110 section 5.3): more than one value is invalid.
        private static bool TryGetResponseDate(HttpHeaders headers, out DateTimeOffset date)
        {
            var values = headers.GetValues("Date");
            if (values.Count == 1 && TryParseHttpDate(values[0], out date))
                return true;

            date = default;
            return false;
        }

        // RFC 9110 Section 5.6.7 HTTP-date only (Core's parser, #460): a lenient format such as
        // "2030-01-01" is not a valid Retry-After and is ignored.
        private static bool TryParseHttpDate(string value, out DateTimeOffset date)
        {
            return HttpHeaders.TryParseHttpDate(value, out date);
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
