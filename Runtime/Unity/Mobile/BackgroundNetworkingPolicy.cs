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

        /// <summary>
        /// Replay dedupe key of the queued request: the value set with
        /// <see cref="BackgroundRequestBuilderExtensions.WithBackgroundReplayKey"/> when the request
        /// has one, otherwise <c>"sha256:"</c> and the hex SHA-256 of the method and URL. The default
        /// never contains the URL, its query or its userinfo.
        /// </summary>
        public string ReplayDedupeKey { get; }
        public string ScopeId { get; }
    }

    /// <summary>
    /// Data of <see cref="BackgroundNetworkingInterceptor.RequestQueued"/>: an expired request was
    /// copied into the replay queue.
    /// </summary>
    /// <remarks>
    /// <see cref="ReplayDedupeKey"/> defaults to <c>"sha256:"</c> and the hex SHA-256 of the method
    /// and URL, so it never carries the URL, its query or its userinfo. A key set with
    /// <see cref="BackgroundRequestBuilderExtensions.WithBackgroundReplayKey"/> is used as given.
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
        /// request set it, otherwise <c>"sha256:"</c> and the hex SHA-256 of the method and URL.
        /// Deferred background work is keyed by it.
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
