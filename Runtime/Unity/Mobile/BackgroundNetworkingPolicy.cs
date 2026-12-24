using System;
using System.Threading;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Thrown to the caller of a request that <see cref="BackgroundNetworkingInterceptor"/> canceled because
    /// background execution ended, and copied into its replay queue. The request may already have reached the
    /// server; its replay is up to the app (<see cref="BackgroundNetworkingInterceptor.TryDequeueReplayable"/>).
    /// </summary>
    public sealed class BackgroundRequestQueuedException : OperationCanceledException
    {
        /// <summary>
        /// Creates the exception.
        /// </summary>
        /// <param name="replayDedupeKey">Replay dedupe key of the queued request.</param>
        /// <param name="scopeId">Identifier of the background scope that expired, or <see langword="null"/>.</param>
        /// <param name="cancellationToken">The token that canceled the request.</param>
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

        /// <summary>Identifier of the background scope that expired, or <see langword="null"/>.</summary>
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

    /// <summary>
    /// Options of <see cref="BackgroundNetworkingInterceptor"/>: whether requests hold a background execution
    /// scope, and what happens to a request that is still running when that scope expires.
    /// </summary>
    /// <remarks>
    /// <see cref="MobileNetworkingOptionsExtensions.UseBackgroundNetworking"/> copies the policy. An interceptor
    /// created directly keeps the instance and reads it for every request, except
    /// <see cref="MaxQueuedRequests"/>, which it reads once.
    /// </remarks>
    public sealed class BackgroundNetworkingPolicy
    {
        /// <summary>
        /// Turns background handling on. Default <see langword="false"/>: requests pass through unchanged.
        /// </summary>
        public bool Enable { get; set; }

        /// <summary>
        /// Capacity of the in-memory replay queue. A request that expires while the queue is full is not queued: it
        /// fails and is counted in <see cref="BackgroundNetworkingInterceptor.Dropped"/>. Must be greater than 0 when
        /// the interceptor is created; default 256.
        /// </summary>
        public int MaxQueuedRequests { get; set; } = 256;

        /// <summary>
        /// How close to the end of the platform's background budget a running request is cancelled
        /// and queued for replay, before the platform expires its background scope. Default 2 seconds.
        /// </summary>
        /// <remarks>
        /// <para>Applies only when <see cref="QueueOnAppPause"/> is <see langword="true"/>, and only to
        /// a request that can be queued (an idempotent method, or one marked with
        /// <see cref="BackgroundRequestBuilderExtensions.WithNonIdempotentBackgroundReplay"/>, with a
        /// body that can be read twice); any other request keeps running until the platform expires its
        /// scope. While such requests run, the interceptor reads
        /// <see cref="IBackgroundExecutionScope.RemainingBudget"/> on the thread pool, at once and then
        /// every half grace period (at least every 100 ms, at most every second). One read, of the
        /// newest scope the platform has not expired, stands for every running request, because the
        /// bundled bridges report one process-wide budget; at most one read is in flight, and no request
        /// waits for it. Once the budget is above zero and below this value, the interceptor cancels
        /// every such request and queues it as an expired one (counted in
        /// <see cref="BackgroundNetworkingInterceptor.Expired"/>). An unknown budget
        /// (<see cref="TimeSpan.MaxValue"/>, what the iOS and Android bridges report in the foreground)
        /// or a failed read never triggers it. Zero or a negative value turns it off: only the platform
        /// expiry then queues a request.</para>
        /// <para>A request whose scope the platform expired is queued whatever budget a later read
        /// reports. A custom <see cref="IBackgroundExecutionScope"/> may have its budget read after it
        /// was disposed; the result is then ignored.</para>
        /// </remarks>
        public TimeSpan GracePeriodBeforeQueue { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Queues a replayable request for replay when its background scope expires; the caller then gets
        /// <see cref="BackgroundRequestQueuedException"/>. Default <see langword="true"/>. When
        /// <see langword="false"/>, an expired request fails with a <see cref="TurboHTTP.Core.UHttpException"/> of
        /// type <see cref="TurboHTTP.Core.UHttpErrorType.Cancelled"/> and nothing is queued. The name is historical:
        /// pausing the app alone queues nothing.
        /// </summary>
        public bool QueueOnAppPause { get; set; } = true;

        /// <summary>
        /// Obsolete: it has no effect and will be removed in a future breaking release. Whether a
        /// request can be queued depends on its body, not on the policy: a request whose
        /// <see cref="TurboHTTP.Core.UHttpRequestBody.Replayability"/> is
        /// <see cref="TurboHTTP.Core.RequestBodyReplayability.NonReplayable"/> (a non-seekable stream)
        /// is never queued, whatever this is set to, because the queue needs a detached copy of the
        /// body. It is counted in <see cref="BackgroundNetworkingInterceptor.Dropped"/> instead.
        /// </summary>
        [Obsolete("Has no effect: a request is queued only when its body can be read twice (UHttpRequestBody.Replayability), whatever this is set to. Remove the assignment; the property will be removed in a future breaking release.")]
        public bool RequireReplayableBodyForQueue { get; set; } = true;

        /// <summary>Returns an independent copy of this policy.</summary>
        public BackgroundNetworkingPolicy Clone()
        {
#pragma warning disable CS0618 // a clone keeps every property, the obsolete one included (#1488)
            return new BackgroundNetworkingPolicy
            {
                Enable = Enable,
                MaxQueuedRequests = MaxQueuedRequests,
                GracePeriodBeforeQueue = GracePeriodBeforeQueue,
                QueueOnAppPause = QueueOnAppPause,
                RequireReplayableBodyForQueue = RequireReplayableBodyForQueue
            };
#pragma warning restore CS0618
        }
    }
}
