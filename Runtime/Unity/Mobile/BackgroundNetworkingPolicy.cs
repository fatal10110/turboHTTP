using System;
using System.Threading;

namespace TurboHTTP.Unity.Mobile
{
    public sealed class BackgroundRequestQueuedException : OperationCanceledException
    {
        public BackgroundRequestQueuedException(
            string replayDedupeKey,
            string scopeId,
            CancellationToken cancellationToken)
            : base(
                "Request was canceled after background expiration and queued for deferred replay.",
                cancellationToken)
        {
            ReplayDedupeKey = replayDedupeKey;
            ScopeId = scopeId;
        }

        public string ReplayDedupeKey { get; }
        public string ScopeId { get; }
    }

    /// <summary>
    /// Data of <see cref="BackgroundNetworkingInterceptor.RequestQueued"/>: an expired request was
    /// copied into the replay queue.
    /// </summary>
    /// <remarks>
    /// <see cref="ReplayDedupeKey"/> defaults to <c>"METHOD:uri"</c>, so it can carry query
    /// parameters; do not log it unredacted.
    /// </remarks>
    public sealed class BackgroundRequestQueuedEventArgs : EventArgs
    {
        /// <summary>Creates the event data.</summary>
        /// <param name="replayDedupeKey">Replay dedupe key of the queued request.</param>
        /// <param name="scopeId">Identifier of the background scope that expired, or <see langword="null"/>.</param>
        public BackgroundRequestQueuedEventArgs(string replayDedupeKey, string scopeId)
        {
            ReplayDedupeKey = replayDedupeKey;
            ScopeId = scopeId;
        }

        /// <summary>
        /// Replay dedupe key: <see cref="TurboHTTP.Core.RequestMetadataKeys.BackgroundReplayDedupeKey"/> when the
        /// request set it, otherwise <c>"METHOD:uri"</c>. Deferred background work is keyed by it.
        /// </summary>
        public string ReplayDedupeKey { get; }

        /// <summary>Identifier of the background scope that expired, or <see langword="null"/>.</summary>
        public string ScopeId { get; }
    }

    public sealed class BackgroundNetworkingPolicy
    {
        public bool Enable { get; set; }
        public int MaxQueuedRequests { get; set; } = 256;
        public TimeSpan GracePeriodBeforeQueue { get; set; } = TimeSpan.FromSeconds(2);
        public bool QueueOnAppPause { get; set; } = true;
        public bool RequireReplayableBodyForQueue { get; set; } = true;

        public BackgroundNetworkingPolicy Clone()
        {
            return new BackgroundNetworkingPolicy
            {
                Enable = Enable,
                MaxQueuedRequests = MaxQueuedRequests,
                GracePeriodBeforeQueue = GracePeriodBeforeQueue,
                QueueOnAppPause = QueueOnAppPause,
                RequireReplayableBodyForQueue = RequireReplayableBodyForQueue
            };
        }
    }
}
