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
        /// <summary>
        /// Bytes of a suppressed retryable body read to keep the connection reusable when the
        /// transport does not drain bodies itself (#514). A longer body, or one declaring a longer
        /// <see cref="IResponseBodySource.Length"/>, is aborted instead: a peer must not make a retry
        /// download an unbounded error body. Matches the HTTP/1.1 transport's keep-alive drain budget.
        /// </summary>
        internal const int SuppressedBodyDiscardBudgetBytes = 64 * 1024;

        private const int DiscardReadBufferBytes = 8 * 1024;

        private static readonly Func<DateTimeOffset> SystemUtcNow = () => DateTimeOffset.UtcNow;

        private readonly IHttpHandler _inner;
        private readonly CancellationToken _dispatchCancellationToken;
        private readonly TimeSpan _responseDiscardTimeout;
        private readonly TimeSpan _maxRetryAfter;
        private readonly RetryPolicy _policy;
        private readonly Func<DateTimeOffset> _utcNow;
        private bool _committed;
        private bool _forwardRequestStart;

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

        private async ValueTask DiscardBodyAsync(IResponseBodySource body, RequestContext context)
        {
            if (context != null && context.GetState(TransportBehaviorFlags.SelfDrainsResponseBody, false))
            {
                // #514: the transport bounds the drain on dispose (HTTP/1.1 drains at most 64 KiB
                // within 2 s for keep-alive, else closes the connection; HTTP/2 resets the stream),
                // so the body is handed straight back instead of being read to its end here.
                await DisposeSuppressedBodyAsync(body).ConfigureAwait(false);
                return;
            }

            // Any other transport: read at most the budget, then abort (#514).
            await ResponseBodyDiscardHelper
                .DiscardAsync(
                    new BudgetedDiscardBody(body, SuppressedBodyDiscardBudgetBytes),
                    _dispatchCancellationToken,
                    _responseDiscardTimeout)
                .ConfigureAwait(false);
        }

        private static async ValueTask DisposeSuppressedBodyAsync(IResponseBodySource body)
        {
            try
            {
                await body.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // A dispose that cannot complete releases the transport resources instead; the
                // suppressed body's failure is not the caller's (the request is retried).
                try
                {
                    body.Abort();
                }
                catch
                {
                }
            }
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

        private static bool TryParseHttpDate(string value, out DateTimeOffset date)
        {
            return DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out date);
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
        /// <summary>
        /// Wraps a suppressed body so <see cref="ResponseBodyDiscardHelper"/>'s drain reads at most
        /// <c>budgetBytes</c> (plus one byte that tells a body ending at the budget from a longer one)
        /// and aborts the rest (#514). Every other member forwards to the wrapped body, which the
        /// helper still disposes or aborts exactly once.
        /// </summary>
        private sealed class BudgetedDiscardBody : IResponseBodySource
        {
            private readonly IResponseBodySource _inner;
            private readonly long _budgetBytes;

            internal BudgetedDiscardBody(IResponseBodySource inner, long budgetBytes)
            {
                _inner = inner;
                _budgetBytes = budgetBytes;
            }

            public long? Length => _inner.Length;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data) => _inner.TryGetBufferedData(out data);

            public bool TryDetachBufferedBody(out DetachedBufferedBody body) => _inner.TryDetachBufferedBody(out body);

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => _inner.ReadAsync(destination, ct);

            public async ValueTask DrainAsync(CancellationToken ct)
            {
                var length = _inner.Length;
                if (length.HasValue && length.Value > _budgetBytes)
                {
                    _inner.Abort();
                    return;
                }

                var buffer = ByteArrayPool.Rent((int)Math.Min(DiscardReadBufferBytes, _budgetBytes + 1));
                try
                {
                    long total = 0;
                    while (true)
                    {
                        var toRead = (int)Math.Min(buffer.Length, _budgetBytes - total + 1);
                        var read = await _inner.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                        if (read <= 0)
                            return;

                        total += read;
                        if (total > _budgetBytes)
                        {
                            _inner.Abort();
                            return;
                        }
                    }
                }
                finally
                {
                    ByteArrayPool.Return(buffer);
                }
            }

            public void Abort() => _inner.Abort();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _inner.GetTrailersAsync(ct);

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }
}
