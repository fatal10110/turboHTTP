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

        /// <summary>
        /// How close to the end of the platform's background budget a running request is cancelled
        /// and queued for replay, before the platform expires its background scope. Default 2 seconds.
        /// </summary>
        /// <remarks>
        /// <para>Applies only when <see cref="QueueOnAppPause"/> is <see langword="true"/>. While a
        /// request runs, the interceptor reads the scope's
        /// <see cref="IBackgroundExecutionScope.RemainingBudget"/> on the thread pool when the request
        /// starts and then every half grace period (at least every 100 ms, at most every second); once the budget is
        /// above zero and below this value, it cancels the request and queues it as an expired one
        /// (counted in <see cref="BackgroundNetworkingInterceptor.Expired"/>). An unknown budget
        /// (<see cref="TimeSpan.MaxValue"/>, the iOS foreground reading) or a failed read never
        /// triggers it. Zero or a negative value turns it off: only the platform expiry then queues a
        /// request.</para>
        /// <para>A request whose scope the platform expired is queued whatever budget a later read
        /// reports. Keep the value below the platform budget: on Android a scope reports the whole
        /// <c>AndroidBackgroundWorkConfig.BackgroundBudgetMilliseconds</c> in the foreground, so a
        /// grace period above it queues every request.</para>
        /// </remarks>
        public TimeSpan GracePeriodBeforeQueue { get; set; } = TimeSpan.FromSeconds(2);
        public bool QueueOnAppPause { get; set; } = true;

        /// <summary>
        /// Kept for compatibility; it has no effect. A request whose body cannot be read twice (a
        /// non-seekable stream) is never queued, whatever this is set to, because the queue needs a
        /// detached copy of the body: such a request is counted in
        /// <see cref="BackgroundNetworkingInterceptor.Dropped"/> instead.
        /// </summary>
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
