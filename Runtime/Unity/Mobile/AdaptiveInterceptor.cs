using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Applies request timeout adaptation from recent network quality samples.
    /// </summary>
    public sealed class AdaptiveInterceptor : IHttpInterceptor
    {
        private static readonly TimeSpan MaxCancelAfter = TimeSpan.FromMilliseconds(int.MaxValue);

        private readonly AdaptivePolicy _policy;
        private readonly NetworkQualityDetector _detector;

        public AdaptiveInterceptor(AdaptivePolicy policy, NetworkQualityDetector detector)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        }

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
            var explicitTimeout = request.Metadata.TryGetValue(RequestMetadataKeys.ExplicitTimeout, out var explicitTimeoutFlag)
                && explicitTimeoutFlag is bool value
                && value;

            var timeoutMultiplier = GetTimeoutMultiplier(snapshot.Quality);
            var requestForNext = request;

            if (!explicitTimeout)
            {
                var adaptedTimeout = AdaptTimeout(request.Timeout, timeoutMultiplier, _policy.MinTimeout, _policy.MaxTimeout);
                if (adaptedTimeout != request.Timeout)
                {
                    requestForNext = request.CopyWithSharedContent();
                    requestForNext.SetTimeoutInternal(adaptedTimeout);
                    context.UpdateRequest(requestForNext);
                }
            }

            context.SetState("adaptive.quality", snapshot.Quality);
            context.SetState("adaptive.timeout_multiplier", timeoutMultiplier);
            context.SetState("adaptive.sample_count", snapshot.SampleCount);
            context.RecordEvent("adaptive.applied");

            Task dispatchTask;
            try
            {
                dispatchTask = next(
                    requestForNext,
                    new AdaptiveHandler(handler, _detector, requestForNext.Content.Length ?? 0, context.Elapsed),
                    context,
                    cancellationToken);
            }
            catch
            {
                if (!ReferenceEquals(requestForNext, request))
                {
                    context.UpdateRequest(request);
                    requestForNext.Dispose();
                }

                throw;
            }

            await dispatchTask.ConfigureAwait(false);
        }

        /// <summary>
        /// Scales <paramref name="timeout"/> by <paramref name="multiplier"/> within bounds relative to
        /// the timeout itself: <paramref name="maxTimeout"/> caps a lengthened timeout but never
        /// shortens one (a non-positive value means no fixed cap), and <paramref name="minTimeout"/>
        /// floors a shortened timeout but never lengthens one. So a multiplier &gt;= 1 never returns
        /// less than <paramref name="timeout"/>. Infinite (<see cref="Timeout.InfiniteTimeSpan"/>)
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
            return TimeSpan.FromTicks((long)scaledTicks);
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
    }
}
