using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// Interceptor that limits how many requests are sent per time window, with one token bucket per host, per route or
    /// for all requests (<see cref="RateLimitPolicy"/>). For a limit on requests in flight use
    /// <see cref="ConcurrencyInterceptor"/>.
    /// </summary>
    /// <remarks>
    /// <para><b>Position:</b> inside (after) <c>RetryInterceptor</c> and outside (before)
    /// <see cref="ConcurrencyInterceptor"/>. Every attempt then spends a token, and a request that waits for one holds no
    /// concurrency permit. Inside <c>CacheInterceptor</c>, cache hits spend none. The client does not check the
    /// position; <see cref="RateLimitOptionsExtensions.WithRateLimit(UHttpClientOptions, RateLimitPolicy)"/> inserts the
    /// interceptor before the first concurrency interceptor.</para>
    /// <para><b>Refusal:</b> a request that gets no token is not sent and fails with a
    /// <see cref="RateLimitExceededException"/>, which <c>RetryInterceptor</c> does not retry.</para>
    /// <para><b>Waiting:</b> with <see cref="RateLimitBehavior.Wait"/> a request waits at most
    /// <see cref="RateLimitPolicy.MaxWaitTime"/> and at most its own <see cref="UHttpRequest.Timeout"/>. That timeout
    /// itself starts in the transport, after the wait.</para>
    /// <para><b>429 responses:</b> <c>Retry-After</c> pauses the bucket of the request, at most
    /// <see cref="RateLimitPolicy.MaxRetryAfterPause"/>. The response reaches the caller unchanged. When
    /// <c>RetryInterceptor</c> retries the 429 after the same <c>Retry-After</c>, the retry finds the pause over, but it
    /// still needs a token. When the 429 of another request has extended the pause meanwhile, the retry waits for its
    /// end, also with <see cref="RateLimitBehavior.Reject"/>: at most <see cref="RateLimitPolicy.MaxRetryAfterPause"/>
    /// and its own timeout.</para>
    /// <para><b>Timeline:</b> <c>RateLimitAcquired</c>; before it <c>RateLimitWaited</c> (<c>waitedMs</c>) when the
    /// request waited; <c>RateLimitRejected</c> (<c>retryAfterMs</c>, absent when no token will ever come).</para>
    /// <para>Clients that share an instance share its buckets.</para>
    /// </remarks>
    public sealed class RateLimitInterceptor : IHttpInterceptor, IDisposable
    {
        /// <summary>
        /// Request metadata key, <see cref="bool"/>: <c>true</c> sends the request without a token, and a 429 answer to
        /// it pauses nothing. Set it with <see cref="UHttpRequest.WithMetadata(string, object)"/>.
        /// </summary>
        public const string ExemptMetadataKey = "turbohttp.ratelimit.exempt";

        private const int TooManyRequests = 429;

        private static int s_nextInstanceId;

        private readonly RateLimitPolicy _policy;
        private readonly RateLimitClock _clock;
        private readonly TokenBucketStore _buckets;

        // Context state: the TokenBucketStore.Key whose bucket a 429 to this request paused. Per instance, because
        // another limiter in the pipeline has its own buckets.
        private readonly string _pausedKeyStateKey;

        // Cancelled by Dispose and never disposed: it has no timer, and a request may link to its token at any time.
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private int _disposed;

        /// <summary>Creates an interceptor with its own buckets.</summary>
        /// <param name="policy">The limit; null uses the defaults of <see cref="RateLimitPolicy"/>.</param>
        public RateLimitInterceptor(RateLimitPolicy policy = null)
            : this(policy, RateLimitClock.System)
        {
        }

        internal RateLimitInterceptor(
            RateLimitPolicy policy,
            RateLimitClock clock,
            int maxTrackedBuckets = TokenBucketStore.MaxTrackedBuckets)
        {
            _policy = policy ?? new RateLimitPolicy();
            _clock = clock;
            _buckets = new TokenBucketStore(_policy, clock, maxTrackedBuckets);
            _pausedKeyStateKey = "TurboHTTP.RateLimit.PausedKey." +
                                 Interlocked.Increment(ref s_nextInstanceId).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Wraps <paramref name="next"/> so each request takes a token before it is sent.</summary>
        /// <param name="next">The next pipeline stage.</param>
        /// <returns>The limiting dispatch delegate.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return async (request, handler, context, cancellationToken) =>
            {
                ThrowIfDisposed();

                if (!IsExempt(request) && TokenBucketStore.Key.TryCreate(_policy, request, out var key))
                {
                    cancellationToken.ThrowIfCancellationRequested(); // A cancelled request spends no token.
                    var result = await AcquireAsync(
                            key,
                            MaxWait(request, context),
                            MaxPauseWait(key, request, context),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!result.Acquired)
                        throw Refuse(result, context);

                    if (result.Waited > TimeSpan.Zero)
                        context.RecordEvent("RateLimitWaited", Milliseconds("waitedMs", result.Waited));
                    context.RecordEvent("RateLimitAcquired");

                    if (_policy.MaxRetryAfterPause > TimeSpan.Zero)
                        handler = new TooManyRequestsHandler(handler, this, key);
                }

                await next(request, handler, context, cancellationToken).ConfigureAwait(false);
            };
        }

        /// <summary>
        /// Drops the buckets, and fails pending waits and later requests with an <see cref="ObjectDisposedException"/>
        /// (the inner exception of the <see cref="UHttpException"/> the caller gets). Requests that already have a token
        /// finish normally.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _shutdown.Cancel();
            _buckets.Clear();
        }

        private async ValueTask<TokenBucket.TokenResult> AcquireAsync(
            TokenBucketStore.Key key,
            TimeSpan maxWait,
            TimeSpan maxPauseWait,
            CancellationToken cancellationToken)
        {
            var entry = _buckets.Pin(key);
            try
            {
                return await entry.Bucket.AcquireAsync(maxWait, cancellationToken, _shutdown.Token, maxPauseWait)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The wait ran on a token linked from both; report the caller's own, or the disposal.
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                throw;
            }
            finally
            {
                _buckets.Unpin(entry);
            }
        }

        private TimeSpan MaxWait(UHttpRequest request, RequestContext context)
        {
            return _policy.BehaviorWhenLimited == RateLimitBehavior.Reject
                ? TimeSpan.Zero
                : WithinTimeout(_policy.MaxWaitTime, request, context);
        }

        // A request that got a 429 slept for its own Retry-After. A 429 to another request may have paused the bucket for
        // longer since; the retry then waits for that too, or every burst of 429s would end in refusals.
        private TimeSpan MaxPauseWait(in TokenBucketStore.Key key, UHttpRequest request, RequestContext context)
        {
            // Only for the bucket of that 429: a redirect hop to another host shares the context.
            return context.GetState<object>(_pausedKeyStateKey) is TokenBucketStore.Key pausedKey &&
                   TokenBucketStore.KeyComparer.Instance.Equals(pausedKey, key)
                ? WithinTimeout(_policy.MaxRetryAfterPause, request, context)
                : TimeSpan.Zero;
        }

        private static TimeSpan WithinTimeout(TimeSpan limit, UHttpRequest request, RequestContext context)
        {
            var timeout = context.GetEffectiveTimeout(request);
            return timeout > TimeSpan.Zero && timeout < limit ? timeout : limit;
        }

        private RateLimitExceededException Refuse(TokenBucket.TokenResult result, RequestContext context)
        {
            var retryAfter = result.RetryAfter;
            context.RecordEvent(
                "RateLimitRejected",
                retryAfter.HasValue ? Milliseconds("retryAfterMs", retryAfter.Value) : null);
            return new RateLimitExceededException(_policy, retryAfter);
        }

        // By key, not by the bucket the request took its token from: that one may have been evicted since.
        private void PauseBucket(in TokenBucketStore.Key key, HttpHeaders headers, RequestContext context)
        {
            var retryAfter = RetryAfterField.Parse(headers, _clock);
            if (retryAfter.GetValueOrDefault() <= TimeSpan.Zero || Volatile.Read(ref _disposed) != 0)
                return;

            var pause = retryAfter.Value < _policy.MaxRetryAfterPause ? retryAfter.Value : _policy.MaxRetryAfterPause;
            var entry = _buckets.Pin(key);
            entry.Bucket.Pause(pause);
            _buckets.Unpin(entry);
            context.SetState(_pausedKeyStateKey, key);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(RateLimitInterceptor));
        }

        private static bool IsExempt(UHttpRequest request)
        {
            return request.MetadataView.TryGetValue(ExemptMetadataKey, out var value) && value is bool exempt && exempt;
        }

        private static Dictionary<string, object> Milliseconds(string name, TimeSpan value)
        {
            return new Dictionary<string, object> { { name, value.TotalMilliseconds } };
        }

        /// <summary>Pauses the bucket before a 429 goes on, so an outer retry starts its delay after the pause.</summary>
        private sealed class TooManyRequestsHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly RateLimitInterceptor _owner;
            private readonly TokenBucketStore.Key _key;

            internal TooManyRequestsHandler(IHttpHandler inner, RateLimitInterceptor owner, in TokenBucketStore.Key key)
            {
                _inner = inner;
                _owner = owner;
                _key = key;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                _inner.OnRequestStart(request, context);
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                if (statusCode == TooManyRequests)
                    _owner.PauseBucket(_key, headers, context);

                return _inner.OnResponseStartAsync(statusCode, headers, body, context);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                _inner.OnResponseError(error, context);
            }
        }
    }
}
