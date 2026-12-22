#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using TurboHTTP.Core;

namespace TurboHTTP.Retry
{
    /// <summary>
    /// Configuration for retry behavior.
    /// Timeout semantics: request timeout is evaluated per attempt, not as a total retry budget.
    /// </summary>
    public class RetryPolicy
    {
        // RFC 9110 section 15.6: these can pass on a retry; 501, 505 and 511 do not (#513). The same set
        // UHttpError.IsRetryable uses (#512); Retry sees no Core internals (#76), so a test keeps the two
        // equal. The arrays are never mutated after assignment, so copies share them safely. They stay
        // above DefaultPolicy: static initializers run in textual order.
        private static readonly int[] DefaultRetryableStatusCodes = { 500, 502, 503, 504 };
        private static readonly ReadOnlyCollection<int> DefaultRetryableStatusCodesView =
            Array.AsReadOnly(DefaultRetryableStatusCodes);

        /// <summary>
        /// The longest delay <c>Task.Delay</c> accepts on every supported runtime: <see cref="int.MaxValue"/>
        /// milliseconds (about 24.8 days). <see cref="MaxDelay"/> is clamped to it (#1443).
        /// Above DefaultPolicy: static initializers run in textual order.
        /// </summary>
        internal static readonly TimeSpan MaxSupportedDelay = TimeSpan.FromTicks(int.MaxValue * TimeSpan.TicksPerMillisecond);

        private static readonly RetryPolicy DefaultPolicy = new RetryPolicy();
        private static readonly RetryPolicy NoRetryPolicy = new RetryPolicy { MaxRetries = 0 };

        private int _maxRetries = 3;
        private TimeSpan _initialDelay = TimeSpan.FromSeconds(1);
        private double _backoffMultiplier = 2.0;
        private TimeSpan _maxDelay = TimeSpan.FromSeconds(30);
        private int[] _retryableStatusCodes = DefaultRetryableStatusCodes;
        private ReadOnlyCollection<int> _retryableStatusCodesView = DefaultRetryableStatusCodesView;

        /// <summary>
        /// Initializes a new instance of the <see cref="RetryPolicy"/> class.
        /// </summary>
        public RetryPolicy()
        {
        }

        internal RetryPolicy(RetryPolicy source)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            _maxRetries = source._maxRetries;
            _initialDelay = source._initialDelay;
            _backoffMultiplier = source._backoffMultiplier;
            _maxDelay = source._maxDelay;
            _retryableStatusCodes = source._retryableStatusCodes;
            _retryableStatusCodesView = source._retryableStatusCodesView;
            OnlyRetryIdempotent = source.OnlyRetryIdempotent;
            UseJitter = source.UseJitter;
        }

        /// <summary>
        /// Maximum number of retry attempts after the initial request.
        /// Default: 3 (total of 4 attempts including the original).
        /// </summary>
        public int MaxRetries
        {
            get => _maxRetries;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(MaxRetries), "Max retries must be >= 0.");

                _maxRetries = value;
            }
        }

        /// <summary>
        /// Initial delay before the first retry. Subsequent delays are
        /// multiplied by BackoffMultiplier.
        /// </summary>
        public TimeSpan InitialDelay
        {
            get => _initialDelay;
            set
            {
                if (value < TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(InitialDelay), "Initial delay must be >= 0.");

                _initialDelay = value;
            }
        }

        /// <summary>
        /// Multiplier applied to delay after each retry attempt.
        /// Default: 2.0 (exponential backoff: 1s, 2s, 4s, ...).
        /// </summary>
        public double BackoffMultiplier
        {
            get => _backoffMultiplier;
            set
            {
                if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0d)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(BackoffMultiplier),
                        "Backoff multiplier must be a finite value greater than zero.");
                }

                _backoffMultiplier = value;
            }
        }

        /// <summary>
        /// Maximum delay between retries. Prevents unbounded growth
        /// with high BackoffMultiplier or MaxRetries values.
        /// Default: 30 seconds.
        /// <para>Also bounds a server-provided <c>Retry-After</c>: a value up to <see cref="MaxDelay"/>
        /// raises the computed delay to the server's value; a value greater than <see cref="MaxDelay"/>
        /// is not waited for: the retryable response (with its <c>Retry-After</c> header) is returned
        /// to the caller immediately, so the caller decides whether to wait that long.</para>
        /// <para>A value above <see cref="int.MaxValue"/> milliseconds (about 24.8 days), the longest
        /// delay <c>Task.Delay</c> accepts on Mono and IL2CPP, is clamped to that limit: the property
        /// then returns the limit, and no computed retry delay exceeds it.</para>
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
        public TimeSpan MaxDelay
        {
            get => _maxDelay;
            set
            {
                if (value <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(MaxDelay), "Max delay must be > 0.");

                // #1443: clamped rather than rejected, so a value accepted before stays accepted.
                _maxDelay = value > MaxSupportedDelay ? MaxSupportedDelay : value;
            }
        }

        /// <summary>
        /// Response status codes that are retried. Default: 500, 502, 503 and 504. 501 Not Implemented,
        /// 505 HTTP Version Not Supported and 511 Network Authentication Required are not retried by
        /// default: they do not change on a retry (RFC 9110 section 15.6).
        /// <para>Each code must be 408 Request Timeout, 429 Too Many Requests (RFC 6585 section 4; a
        /// <c>Retry-After</c> header is honoured as for a 503) or in the range 500-599; 408 and 429 are
        /// not in the default set. Duplicates are ignored, and an empty collection
        /// turns status-based retries off (network errors and timeouts are still retried). The setter
        /// copies the values, so later changes to the source collection have no effect. The set also
        /// applies to an <see cref="UHttpErrorType.HttpError"/> failure that carries a
        /// status code, such as a proxy's 5xx reply to CONNECT.</para>
        /// </summary>
        /// <exception cref="ArgumentNullException">The value is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A code is not 408, 429 or in 500-599.</exception>
        public IReadOnlyCollection<int> RetryableStatusCodes
        {
            get => _retryableStatusCodesView;
            set
            {
                if (value == null)
                    throw new ArgumentNullException(nameof(RetryableStatusCodes));

                var codes = new List<int>(value.Count);
                foreach (var code in value)
                {
                    if (!IsAllowedRetryableStatus(code))
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(RetryableStatusCodes),
                            code,
                            "Retryable status codes must be 408, 429 or in the range 500-599.");
                    }

                    if (!codes.Contains(code))
                        codes.Add(code);
                }

                var snapshot = codes.ToArray();
                _retryableStatusCodes = snapshot;
                _retryableStatusCodesView = Array.AsReadOnly(snapshot);
            }
        }

        /// <summary>
        /// When true, only retry idempotent methods (GET, HEAD, PUT, DELETE, OPTIONS).
        /// POST and PATCH are not retried to prevent duplicate side effects.
        /// </summary>
        public bool OnlyRetryIdempotent { get; set; } = true;

        /// <summary>
        /// When true, the computed retry delay is randomized to reduce synchronized retry storms.
        /// </summary>
        public bool UseJitter { get; set; } = true;

        /// <summary>
        /// Default retry policy: 3 retries, 1s initial delay, 2x backoff, idempotent only.
        /// </summary>
        public static RetryPolicy Default => new RetryPolicy(DefaultPolicy);

        /// <summary>
        /// No retry policy: disables all retries.
        /// </summary>
        public static RetryPolicy NoRetry => new RetryPolicy(NoRetryPolicy);

        // 408 (RFC 9110 section 15.5.9) and 429 (RFC 6585 section 4) invite a later attempt; any 5xx
        // may be listed. Other 1xx-4xx codes describe the request itself and are never retried (#512).
        private static bool IsAllowedRetryableStatus(int code)
        {
            return code == 408 || code == 429 || (code >= 500 && code <= 599);
        }

        /// <summary>True when a response with <paramref name="statusCode"/> is retried under this policy.</summary>
        internal bool IsRetryableStatus(int statusCode)
        {
            var codes = _retryableStatusCodes;
            for (int i = 0; i < codes.Length; i++)
            {
                if (codes[i] == statusCode)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when <paramref name="error"/> is retried under this policy: an
        /// <see cref="UHttpErrorType.HttpError"/> with a status code follows
        /// <see cref="RetryableStatusCodes"/>; every other error follows
        /// <see cref="UHttpError.IsRetryable"/>.
        /// </summary>
        internal bool IsRetryableError(UHttpException error)
        {
            var httpError = error?.HttpError;
            if (httpError == null)
                return false;

            if (httpError.Type == UHttpErrorType.HttpError && httpError.StatusCode.HasValue)
                return IsRetryableStatus((int)httpError.StatusCode.Value);

            return httpError.IsRetryable();
        }

        internal TimeSpan ComputeDelay(int attempt, TimeSpan? minimumDelayOverride = null)
        {
            if (attempt < 1)
                throw new ArgumentOutOfRangeException(nameof(attempt), "Attempt must be >= 1.");

            double delayMs = InitialDelay.TotalMilliseconds;
            if (attempt > 1 && delayMs > 0d)
            {
                double power = Math.Pow(BackoffMultiplier, attempt - 1);
                delayMs *= power;
            }

            double maxDelayMs = MaxDelay.TotalMilliseconds;
            if (delayMs > maxDelayMs)
                delayMs = maxDelayMs;

            if (UseJitter && delayMs > 0d)
            {
                double halfDelayMs = delayMs / 2d;
                delayMs = halfDelayMs + (RetryJitter.NextDouble() * halfDelayMs);
            }

            if (minimumDelayOverride.HasValue && minimumDelayOverride.Value > TimeSpan.Zero)
            {
                // A server-provided Retry-After raises the delay but never above MaxDelay: a hostile
                // or misconfigured server must not be able to park the call (RFC 9110 section 10.2.3
                // leaves the follow-up timing to the client). RetryInterceptor does not retry at all
                // when Retry-After exceeds MaxDelay; this clamp keeps ComputeDelay bounded for
                // every caller.
                double overrideDelayMs = minimumDelayOverride.Value.TotalMilliseconds;
                if (overrideDelayMs > maxDelayMs)
                    overrideDelayMs = maxDelayMs;
                if (overrideDelayMs > delayMs)
                    delayMs = overrideDelayMs;
            }

            // MaxDelay itself when the delay reached it: no double round trip can then exceed the
            // Task.Delay limit MaxDelay is clamped to (#1443). Below it the conversion is tick precise:
            // TimeSpan.FromMilliseconds(double) rounds to whole milliseconds on Unity's Mono runtime (#1557).
            return delayMs >= maxDelayMs
                ? MaxDelay
                : TimeSpan.FromTicks((long)(delayMs * TimeSpan.TicksPerMillisecond));
        }
    }
}
