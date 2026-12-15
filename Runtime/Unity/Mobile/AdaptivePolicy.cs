using System;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Options for <see cref="AdaptiveInterceptor"/>. Adaptation is timeout-only: when enabled,
    /// a request without an explicit timeout (its timeout comes from
    /// <c>UHttpClientOptions.DefaultTimeout</c>) gets that timeout scaled by the current
    /// <see cref="NetworkQuality"/> (x0.8 Excellent, x1 Good, x1.5 Fair, x2 Poor). The bounds are
    /// relative to the request's own timeout: <see cref="MaxTimeout"/> caps a lengthened timeout but
    /// never shortens the configured one, and <see cref="MinTimeout"/> floors a shortened timeout but
    /// never lengthens it. Infinite and non-positive timeouts are left unchanged.
    /// Concurrency and retry policies are not adapted.
    /// </summary>
    public sealed class AdaptivePolicy
    {
        /// <summary>Turns timeout adaptation on. Off by default.</summary>
        public bool Enable { get; set; }

        /// <summary>
        /// Lower bound of a shortened timeout (Excellent quality). A request whose own timeout is
        /// already below it keeps its own timeout. Default 2 seconds.
        /// </summary>
        public TimeSpan MinTimeout { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Upper bound of a lengthened timeout (Fair or Poor quality). It never shortens a request's
        /// own timeout: a request whose timeout is already above it keeps that timeout. Default
        /// <see cref="TimeSpan.Zero"/>, which (like any non-positive value) sets no fixed cap, so the
        /// adapted timeout is bounded relative to the request's timeout by the quality multiplier
        /// (at most twice <c>UHttpClientOptions.DefaultTimeout</c>).
        /// </summary>
        public TimeSpan MaxTimeout { get; set; } = TimeSpan.Zero;

        /// <summary>Returns an independent copy of this policy.</summary>
        public AdaptivePolicy Clone()
        {
            return new AdaptivePolicy
            {
                Enable = Enable,
                MinTimeout = MinTimeout,
                MaxTimeout = MaxTimeout
            };
        }
    }
}
