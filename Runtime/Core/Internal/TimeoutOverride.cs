using System;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// A timeout that replaces the one of a request while it is dispatched, without a copy of the request (#979).
    /// An interceptor puts it on <see cref="RequestContext.TimeoutOverride"/>, and the stages behind it read
    /// <see cref="RequestContext.GetEffectiveTimeout"/>. Immutable and without a reference to the request, so one
    /// instance can serve many requests and threads.
    /// </summary>
    internal sealed class TimeoutOverride
    {
        private readonly TimeSpan _replacedTimeout;
        private readonly int _replacedRevision;

        /// <summary>Replaces the timeout <paramref name="request"/> has now with <paramref name="timeout"/>.</summary>
        internal TimeoutOverride(UHttpRequest request, TimeSpan timeout)
        {
            _replacedTimeout = request.Timeout;
            _replacedRevision = request.TimeoutRevision;
            Timeout = timeout;
        }

        /// <summary>The timeout to use instead.</summary>
        internal TimeSpan Timeout { get; }

        /// <summary>
        /// True for the request this override was made for and for copies that kept its timeout. False once a stage
        /// behind the override gave the request or a copy a timeout of its own (a redirect budget,
        /// <see cref="UHttpRequest.CreateDerived(TimeSpan)"/>), even one of the same length: that timeout is used.
        /// </summary>
        internal bool AppliesTo(UHttpRequest request)
        {
            return request.TimeoutRevision == _replacedRevision && request.Timeout == _replacedTimeout;
        }
    }
}
