using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Retry
{
    /// <summary>
    /// Interceptor that retries retryable requests with exponential backoff.
    /// </summary>
    public sealed class RetryInterceptor : IHttpInterceptor, IInterceptorRole
    {
        // Pipeline ordering role, checked by UHttpClient (#55).
        InterceptorRole IInterceptorRole.Role => InterceptorRole.Retry;

        private const string AttemptStateKey = "RetryAttempt";

        private static readonly TimeSpan ResponseDiscardTimeout = TimeSpan.FromSeconds(2);

        private readonly Action<string> _log;
        private readonly RetryPolicy _policy;
        private readonly Func<DateTimeOffset> _utcNow;

        /// <summary>
        /// Creates a retry interceptor.
        /// </summary>
        /// <param name="policy">The retry policy; null uses <see cref="RetryPolicy.Default"/>. The policy is copied.</param>
        /// <param name="log">Receives one-line retry diagnostics (attempt number, delay); null disables logging.</param>
        public RetryInterceptor(RetryPolicy policy = null, Action<string> log = null)
            : this(policy, log, null)
        {
        }

        // utcNow is the local clock for an HTTP-date Retry-After on a response without a valid Date
        // header (#516); null uses DateTimeOffset.UtcNow. Tests inject a skewed clock.
        internal RetryInterceptor(RetryPolicy policy, Action<string> log, Func<DateTimeOffset> utcNow)
        {
            _policy = policy != null ? new RetryPolicy(policy) : RetryPolicy.Default;
            _log = log ?? (_ => { });
            _utcNow = utcNow;
        }

        /// <summary>
        /// Wraps <paramref name="next"/> with retries per the policy. Requests are not retried when the policy allows zero retries, the body is
        /// non-replayable, or the method is not idempotent and the policy retries only idempotent methods.
        /// </summary>
        /// <remarks>
        /// From the second attempt on, the attempt number is in the context state <c>RetryAttempt</c> and in the
        /// <c>attempt</c> data of a <c>RetryAttempt</c> timeline event; the first attempt records neither.
        /// <c>RetryExhausted</c> is in the timeline before the last attempt's error or response reaches the caller.
        /// <c>RetrySucceeded</c> and <c>RetryAfterExceedsMaxDelay</c> are recorded when the dispatch ends: before a
        /// buffered response is returned, but possibly after a streamed one is (over HTTP/2 the dispatch lasts until
        /// the request body is sent), so a timeline read right after a streamed response arrives may lack them.
        /// <c>RetrySucceeded</c> is not recorded when the body of a buffered response fails while it is read. For a
        /// streamed response it says only that a retried attempt got a response, not that its body was read; it may
        /// be missing when that body fails or is dropped before the response-start callback returns.
        /// </remarks>
        /// <param name="next">The next pipeline stage.</param>
        /// <returns>The retrying dispatch delegate.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return async (request, handler, context, cancellationToken) =>
            {
                if (!ShouldAttemptRetry(request))
                {
                    await next(request, handler, context, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var attempt = 0;
                var detector = new RetryDetectorHandler(
                    handler,
                    cancellationToken,
                    ResponseDiscardTimeout,
                    _policy,
                    _utcNow);

                while (true)
                {
                    attempt++;
                    ReportAttempt(context, attempt);

                    var isLastAttempt = attempt > _policy.MaxRetries;
                    if (isLastAttempt)
                    {
                        // Never the first attempt: zero retries returned above.
                        // It records RetryExhausted itself, before the caller sees the failure.
                        var terminalObserver = new RetryTerminalObserverHandler(handler, _policy, context, attempt);
                        await next(request, terminalObserver, context, cancellationToken).ConfigureAwait(false);
                        if (terminalObserver.WasCommitted &&
                            !terminalObserver.WasRetryableFailure &&
                            !terminalObserver.BodyFailed &&
                            !terminalObserver.DeliveredError)
                        {
                            RecordAttemptCountEvent(context, "RetrySucceeded", attempt);
                        }

                        return;
                    }

                    detector.Reset(forwardRequestStart: attempt == 1);
                    await next(request, detector, context, cancellationToken).ConfigureAwait(false);

                    if (detector.DeliveredError)
                        return;

                    if (detector.RetryAfterExceededCap)
                    {
                        var retryAfterMs = detector.RetryAfterDelay.GetValueOrDefault().TotalMilliseconds;
                        context.RecordEvent("RetryAfterExceedsMaxDelay", new Dictionary<string, object>
                        {
                            { "attempt", attempt },
                            { "retryAfterMs", retryAfterMs },
                            { "maxDelayMs", _policy.MaxDelay.TotalMilliseconds }
                        });
                        _log($"[RetryInterceptor] Attempt {attempt} failed with Retry-After {retryAfterMs / 1000d:F1}s above MaxDelay; returning the response without retrying.");
                        return;
                    }

                    if (!detector.WasRetryable)
                    {
                        if (attempt > 1 && detector.WasCommitted && !detector.BodyFailed)
                            RecordAttemptCountEvent(context, "RetrySucceeded", attempt);

                        return;
                    }

                    var delay = _policy.ComputeDelay(attempt, detector.RetryAfterDelay);
                    context.RecordEvent("RetryScheduled", new Dictionary<string, object>
                    {
                        { "attempt", attempt },
                        { "delayMs", delay.TotalMilliseconds }
                    });
                    _log($"[RetryInterceptor] Attempt {attempt} failed, retrying in {delay.TotalSeconds:F1}s...");

                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            };
        }

        private bool ShouldAttemptRetry(UHttpRequest request)
        {
            if (_policy.MaxRetries == 0)
                return false;

            if (request == null)
                return false;

            if (request.Content.Replayability == RequestBodyReplayability.NonReplayable)
                return false;

            if (_policy.OnlyRetryIdempotent && !request.Method.IsIdempotent())
                return false;

            return true;
        }

        // The first attempt reports nothing, so a request that never retries pays nothing (#517). Only a context an
        // earlier dispatch retried on (a redirect hop shares it) has its attempt number set back to 1.
        private static void ReportAttempt(RequestContext context, int attempt)
        {
            if (attempt == 1)
            {
                if (context.GetState(AttemptStateKey, 1) != 1)
                    context.SetState(AttemptStateKey, 1);

                return;
            }

            context.SetState(AttemptStateKey, attempt);
            context.RecordEvent("RetryAttempt", new Dictionary<string, object>
            {
                { "attempt", attempt }
            });
        }

        private static void RecordAttemptCountEvent(RequestContext context, string eventName, int attemptCount)
        {
            context.RecordEvent(eventName, new Dictionary<string, object>
            {
                { "attempts", attemptCount }
            });
        }

        // Observes the last allowed attempt. The handler callback may resume the caller on another thread, so
        // RetryExhausted goes into the timeline before the callback is forwarded (#1723).
        private sealed class RetryTerminalObserverHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly RetryPolicy _policy;
            private readonly RequestContext _context;
            private readonly int _attempt;

            internal RetryTerminalObserverHandler(
                IHttpHandler inner,
                RetryPolicy policy,
                RequestContext context,
                int attempt)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _policy = policy ?? throw new ArgumentNullException(nameof(policy));
                _context = context;
                _attempt = attempt;
            }

            internal bool WasRetryableFailure { get; private set; }
            internal bool WasCommitted { get; private set; }
            internal bool DeliveredError { get; private set; }
            internal bool BodyFailed { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                // The detector forwarded the request start on the first attempt.
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                WasCommitted = true;
                if (_policy.IsRetryableStatus(statusCode))
                {
                    ReportExhausted();
                    await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                    return;
                }

                BodyFailed = await RetryObservedBodySource
                    .DeliverAsync(_inner, statusCode, headers, body, context)
                    .ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                DeliveredError = true;
                if (_policy.IsRetryableError(error))
                    ReportExhausted();
                _inner.OnResponseError(error, context);
            }

            // Once per attempt: an error can follow a response start that already reported it.
            private void ReportExhausted()
            {
                if (WasRetryableFailure)
                    return;

                WasRetryableFailure = true;
                RecordAttemptCountEvent(_context, "RetryExhausted", _attempt);
            }
        }
    }
}
