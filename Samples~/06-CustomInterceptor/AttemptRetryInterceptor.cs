using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Samples.CustomInterceptor
{
    /// <summary>
    /// Retries idempotent requests; each attempt gets its own timeout.
    /// Written with the public API only, as a starting point for your own interceptor. The built-in
    /// <c>RetryInterceptor</c> (TurboHTTP.Retry) covers the usual cases.
    /// Position: inside (after) redirect and cache interceptors, outside (before) a concurrency limiter.
    /// In a plugin it needs the capabilities MutateRequests, AllowRedispatch and MutateResponses.
    /// </summary>
    public sealed class AttemptRetryInterceptor : IHttpInterceptor, IInterceptorRole
    {
        private static readonly TimeSpan DiscardTimeout = TimeSpan.FromSeconds(2);

        private readonly int _maxAttempts;
        private readonly TimeSpan _attemptTimeout;
        private readonly TimeSpan _baseDelay;
        private readonly TimeSpan _maxDelay;

        public AttemptRetryInterceptor(int maxAttempts, TimeSpan attemptTimeout, TimeSpan baseDelay, TimeSpan maxDelay)
        {
            if (maxAttempts < 1)
                throw new ArgumentOutOfRangeException(nameof(maxAttempts));
            // Finite: Timeout.InfiniteTimeSpan is negative and is rejected too.
            if (attemptTimeout <= TimeSpan.Zero || attemptTimeout.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(attemptTimeout));
            if (baseDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(baseDelay));
            if (maxDelay < TimeSpan.Zero || maxDelay.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(maxDelay));

            _maxAttempts = maxAttempts;
            _attemptTimeout = attemptTimeout;
            _baseDelay = baseDelay;
            _maxDelay = maxDelay;
        }

        // Lets UHttpClient reject this interceptor inside a concurrency limiter.
        public InterceptorRole Role => InterceptorRole.Retry;

        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return (request, handler, context, cancellationToken) =>
                request.Method.IsIdempotent()
                && request.Content.Replayability != RequestBodyReplayability.NonReplayable
                    ? SendWithRetriesAsync(next, request, handler, context, cancellationToken)
                    : next(request, handler, context, cancellationToken);
        }

        private async Task SendWithRetriesAsync(
            DispatchFunc next, UHttpRequest request, IHttpHandler handler,
            RequestContext context, CancellationToken cancellationToken)
        {
            // Never longer than the caller asked for. InfiniteTimeSpan is -1 ms, so test it first.
            var timeout = request.Timeout == Timeout.InfiniteTimeSpan || request.Timeout > _attemptTimeout
                ? _attemptTimeout
                : request.Timeout;

            for (var attempt = 1; ; attempt++)
            {
                var attemptHandler = new AttemptHandler(
                    handler, request, attempt == 1, attempt < _maxAttempts, _maxDelay, cancellationToken);

                // A fresh copy per attempt: own headers, metadata and timeout, same body object.
                await context.DispatchDerivedAsync(
                    next, request, request.CreateDerived(timeout), attemptHandler, cancellationToken)
                    .ConfigureAwait(false);

                if (!attemptHandler.RetryRequested)
                    return;

                await Task.Delay(attemptHandler.RetryAfter ?? Backoff(attempt), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // Add random jitter in production, so that many clients do not retry at the same moment.
        private TimeSpan Backoff(int attempt)
        {
            // The exponent is capped: zero times infinity is NaN, which TimeSpan rejects.
            var ms = _baseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 30));
            return TimeSpan.FromMilliseconds(Math.Min(ms, _maxDelay.TotalMilliseconds));
        }

        private sealed class AttemptHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly UHttpRequest _callerRequest;
            private readonly bool _mayRetry;
            private readonly TimeSpan _maxDelay;
            private readonly CancellationToken _cancellationToken;
            private bool _forwardStart;
            private bool _committed;

            internal AttemptHandler(
                IHttpHandler inner, UHttpRequest callerRequest, bool forwardStart, bool mayRetry,
                TimeSpan maxDelay, CancellationToken cancellationToken)
            {
                _inner = inner;
                _callerRequest = callerRequest;
                _forwardStart = forwardStart;
                _mayRetry = mayRetry;
                _maxDelay = maxDelay;
                _cancellationToken = cancellationToken;
            }

            internal bool RetryRequested { get; private set; }
            internal TimeSpan? RetryAfter { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                // One start per send: a redirect interceptor inside this one reports every hop. Forward the
                // caller's request, not the derived one, so that the response refers to it.
                if (!_forwardStart)
                    return;

                _forwardStart = false;
                _inner.OnRequestStart(_callerRequest, context);
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                if (_mayRetry && IsRetryableStatus(statusCode))
                {
                    RetryAfter = ParseRetryAfter(headers);
                    // A longer pause than allowed: hand the response over instead of retrying early.
                    if (RetryAfter == null || RetryAfter <= _maxDelay)
                    {
                        RetryRequested = true;
                        await context.DiscardResponseBodyAsync(body, DiscardTimeout, _cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }
                }

                _committed = true;
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                if (_mayRetry && !_committed && error.HttpError.IsRetryable())
                {
                    RetryRequested = true;
                    return;
                }

                RetryRequested = false;
                _inner.OnResponseError(error, context);
            }

            private static bool IsRetryableStatus(int statusCode) =>
                statusCode == 500 || statusCode == 502 || statusCode == 503 || statusCode == 504;

            // RFC 9110 section 10.2.3: delay-seconds or an HTTP-date.
            private static TimeSpan? ParseRetryAfter(HttpHeaders headers)
            {
                var value = headers?.Get("Retry-After");
                if (string.IsNullOrEmpty(value))
                    return null;
                if (IsAllDigits(value))
                    return uint.TryParse(value, out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.MaxValue;
                if (!HttpHeaders.TryParseHttpDate(value, out var retryAt))
                    return null;

                // Measured against the origin's clock when the response has a valid Date.
                var now = HttpHeaders.TryParseHttpDate(headers.Get("Date"), out var date)
                    ? date
                    : DateTimeOffset.UtcNow;
                return retryAt > now ? retryAt - now : TimeSpan.Zero;
            }

            private static bool IsAllDigits(string value)
            {
                foreach (var c in value)
                {
                    if (c < '0' || c > '9')
                        return false;
                }

                return true;
            }
        }
    }
}
