using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Applies request timeout adaptation from recent network quality samples.
    /// </summary>
    /// <remarks>
    /// The request is sent as it is: <see cref="UHttpRequest.Timeout"/> keeps the caller's value, also for the
    /// interceptors behind this one, and the transport and the built-in interceptors use the adapted timeout for this
    /// send. An interceptor behind this one that sets a timeout itself, for example with
    /// <see cref="UHttpRequest.CreateDerived(TimeSpan)"/>, replaces the adapted one for that dispatch.
    /// </remarks>
    public sealed class AdaptiveInterceptor : IHttpInterceptor
    {
        private static readonly TimeSpan MaxCancelAfter = TimeSpan.FromMilliseconds(int.MaxValue);

        // The values of the "adaptive.*" context state, boxed once; the qualities are indexed by their value.
        private static readonly QualityValues[] Qualities = CreateQualityValues();

        private readonly AdaptivePolicy _policy;
        private readonly NetworkQualityDetector _detector;

        // The last override and the last boxed sample count, reused while the next request needs the same ones: the
        // timeout, the quality and the count of a full window rarely change. One instance serves concurrent requests:
        // both objects are immutable, go through Volatile, and are used only when their value matches.
        private TimeoutOverride _lastOverride;
        private object _lastSampleCount;

        /// <summary>
        /// Creates the interceptor.
        /// </summary>
        /// <param name="policy">
        /// The policy. It is not copied: the interceptor reads it for every request.
        /// </param>
        /// <param name="detector">
        /// The detector that supplies the quality and receives at most one sample per request; it may be shared.
        /// </param>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        public AdaptiveInterceptor(AdaptivePolicy policy, NetworkQualityDetector detector)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        }

        /// <summary>
        /// Returns a dispatch that adapts the timeout, calls <paramref name="next"/> and records a sample when the
        /// response head, a timeout or a network error arrives. While <see cref="AdaptivePolicy.Enable"/> is
        /// <see langword="false"/> it only calls <paramref name="next"/>.
        /// </summary>
        /// <param name="next">The rest of the pipeline.</param>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return (request, handler, context, cancellationToken) =>
            {
                if (!_policy.Enable)
                    return next(request, handler, context, cancellationToken);

                return InvokeAdaptiveAsync(next, request, handler, context, cancellationToken);
            };
        }

        private async Task InvokeAdaptiveAsync(
            DispatchFunc next,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            var snapshot = _detector.GetSnapshot();
            var explicitTimeout = request.MetadataView.TryGetValue(RequestMetadataKeys.ExplicitTimeout, out var explicitTimeoutFlag)
                && explicitTimeoutFlag is bool value
                && value;

            var quality = Qualities[(int)snapshot.Quality];

            // The value of an interceptor outside this one, put back below.
            var outerOverride = context.TimeoutOverride;
            var timeoutOverride = outerOverride;
            if (!explicitTimeout)
            {
                var timeout = context.GetEffectiveTimeout(request);
                var adaptedTimeout = AdaptTimeout(timeout, quality.Multiplier, _policy.MinTimeout, _policy.MaxTimeout);
                if (adaptedTimeout != timeout)
                    timeoutOverride = GetOverride(request, adaptedTimeout);
            }

            context.SetState("adaptive.quality", quality.BoxedQuality);
            context.SetState("adaptive.timeout_multiplier", quality.BoxedMultiplier);
            context.SetState("adaptive.sample_count", GetBoxedSampleCount(snapshot.SampleCount));
            context.RecordEvent("adaptive.applied");

            var adaptiveHandler = new AdaptiveHandler(handler, _detector, request.Content.Length ?? 0, context.Elapsed);

            // The caller's request is sent as it is; the adapted timeout is on the context only while next() runs, so
            // another attempt on this context starts from the request's own timeout again (#979).
            context.TimeoutOverride = timeoutOverride;
            try
            {
                await next(request, adaptiveHandler, context, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                context.TimeoutOverride = outerOverride;
            }
        }

        private TimeoutOverride GetOverride(UHttpRequest request, TimeSpan adaptedTimeout)
        {
            var last = Volatile.Read(ref _lastOverride);
            if (last != null && last.Timeout == adaptedTimeout && last.AppliesTo(request))
                return last;

            var created = new TimeoutOverride(request, adaptedTimeout);
            Volatile.Write(ref _lastOverride, created);
            return created;
        }

        private object GetBoxedSampleCount(int sampleCount)
        {
            var last = Volatile.Read(ref _lastSampleCount);
            if (last is int count && count == sampleCount)
                return last;

            object boxed = sampleCount;
            Volatile.Write(ref _lastSampleCount, boxed);
            return boxed;
        }

        /// <summary>
        /// Scales <paramref name="timeout"/> by <paramref name="multiplier"/> within bounds relative to
        /// the timeout itself: <paramref name="maxTimeout"/> caps a lengthened timeout but never
        /// shortens one (a non-positive value means no fixed cap), and <paramref name="minTimeout"/>
        /// floors a shortened timeout but never lengthens one. So a multiplier &gt;= 1 never returns
        /// less than <paramref name="timeout"/>, and a positive timeout never becomes zero, which is not
        /// a valid request timeout. Infinite (<see cref="Timeout.InfiniteTimeSpan"/>)
        /// and other non-positive timeouts are returned unchanged.
        /// </summary>
        internal static TimeSpan AdaptTimeout(TimeSpan timeout, double multiplier, TimeSpan minTimeout, TimeSpan maxTimeout)
        {
            if (timeout <= TimeSpan.Zero)
                return timeout;

            var upper = maxTimeout <= TimeSpan.Zero
                ? TimeSpan.MaxValue
                : (maxTimeout > timeout ? maxTimeout : timeout);
            var lower = minTimeout < timeout ? minTimeout : timeout;

            // The transport's CancellationTokenSource.CancelAfter accepts at most int.MaxValue ms:
            // lengthening never pushes a valid timeout past it (one already above it is left as is).
            var ceiling = timeout > MaxCancelAfter ? timeout : MaxCancelAfter;
            if (upper > ceiling)
                upper = ceiling;

            // In ticks as a double so a large timeout times the multiplier cannot overflow TimeSpan.
            var scaledTicks = timeout.Ticks * multiplier;
            if (scaledTicks >= upper.Ticks)
                return upper;
            if (scaledTicks <= lower.Ticks)
                return lower;

            // Truncating less than one tick gives zero when minTimeout is not positive.
            return TimeSpan.FromTicks(Math.Max(1L, (long)scaledTicks));
        }

        private static QualityValues[] CreateQualityValues()
        {
            var values = new QualityValues[(int)NetworkQuality.Poor + 1];
            for (int i = 0; i < values.Length; i++)
                values[i] = new QualityValues((NetworkQuality)i, GetTimeoutMultiplier((NetworkQuality)i));

            return values;
        }

        private static double GetTimeoutMultiplier(NetworkQuality quality)
        {
            switch (quality)
            {
                case NetworkQuality.Excellent:
                    return 0.8;
                case NetworkQuality.Good:
                    return 1.0;
                case NetworkQuality.Fair:
                    return 1.5;
                case NetworkQuality.Poor:
                default:
                    return 2.0;
            }
        }

        private readonly struct QualityValues
        {
            internal QualityValues(NetworkQuality quality, double multiplier)
            {
                Multiplier = multiplier;
                BoxedQuality = quality;
                BoxedMultiplier = multiplier;
            }

            internal double Multiplier { get; }
            internal object BoxedQuality { get; }
            internal object BoxedMultiplier { get; }
        }
    }
}
