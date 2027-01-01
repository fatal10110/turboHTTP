using System;
using TurboHTTP.Core;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Per-request settings of background replay, read by <see cref="BackgroundNetworkingInterceptor"/>.
    /// </summary>
    public static class BackgroundRequestBuilderExtensions
    {
        // Metadata keys owned by background replay; read through the methods below.
        internal const string NonIdempotentReplayMetadataKey = "turbohttp.background.replay_non_idempotent";
        internal const string MayHaveReachedServerMetadataKey = "turbohttp.background.may_have_reached_server";

        /// <summary>
        /// Allows <see cref="BackgroundNetworkingInterceptor"/> to queue this request for replay when
        /// background execution expires while it is in flight, although its method is not idempotent
        /// (for example POST or PATCH).
        /// </summary>
        /// <remarks>
        /// Without this call only idempotent requests (GET, HEAD, PUT, DELETE, OPTIONS; RFC 9110
        /// section 9.2.2) are queued: a request cancelled in flight may already have been received
        /// and applied by the server, so replaying a non-idempotent one can repeat its side effect
        /// (a purchase applied twice). Call it only when the server makes the request safe to repeat,
        /// for example with an idempotency key. A queued copy reports
        /// <see cref="BackgroundReplayMayHaveReachedServer"/>. A body that cannot be read twice
        /// (a non-seekable stream) is never queued.
        /// </remarks>
        /// <param name="request">The request to mark.</param>
        /// <returns>The same request, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        public static UHttpRequest WithNonIdempotentBackgroundReplay(this UHttpRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            return request.WithMetadata(NonIdempotentReplayMetadataKey, true);
        }

        /// <summary>
        /// Whether the request that a queued replay copy was made from may have reached the server
        /// before background execution expired.
        /// </summary>
        /// <remarks>
        /// <see langword="true"/> for every request returned by
        /// <see cref="BackgroundNetworkingInterceptor.TryDequeueReplayable"/>: the original was
        /// cancelled while it was being sent or awaiting its response, and the transport does not
        /// report whether any request byte was written, so the server may have received and applied
        /// it. <see langword="false"/> for a request that was not queued by background replay.
        /// </remarks>
        /// <param name="request">A request, usually one returned by <see cref="BackgroundNetworkingInterceptor.TryDequeueReplayable"/>.</param>
        /// <returns>Whether the original request may have reached the server.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        public static bool BackgroundReplayMayHaveReachedServer(this UHttpRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            return HasTrueMetadata(request, MayHaveReachedServerMetadataKey);
        }

        internal static bool IsNonIdempotentBackgroundReplayAllowed(UHttpRequest request)
        {
            return HasTrueMetadata(request, NonIdempotentReplayMetadataKey);
        }

        private static bool HasTrueMetadata(UHttpRequest request, string key)
        {
            return request.MetadataView != null
                && request.MetadataView.TryGetValue(key, out var value)
                && value is bool flag
                && flag;
        }

        /// <summary>
        /// Sets a deterministic key used by background replay/deferred work systems.
        /// Requests with the same key are treated as the same replay unit.
        /// </summary>
        /// <remarks>
        /// The key is persisted and exposed as given: deferred background work stores it outside the
        /// process (on Android as WorkManager input data and in the unique work name), and it is
        /// readable from <see cref="BackgroundRequestQueuedException.ReplayDedupeKey"/> and
        /// <see cref="BackgroundRequestQueuedEventArgs.ReplayDedupeKey"/>. Do not put secrets, tokens,
        /// user data or URLs in it. Without an explicit key the default is <c>"sha256:"</c> and the
        /// hex SHA-256 of the method and URL, which never contains the URL itself.
        /// </remarks>
        /// <param name="request">The request to tag.</param>
        /// <param name="dedupeKey">The replay key; not null, empty or whitespace.</param>
        /// <returns>The same request, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="dedupeKey"/> is null, empty or whitespace.</exception>
        public static UHttpRequest WithBackgroundReplayKey(
            this UHttpRequest request,
            string dedupeKey)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(dedupeKey))
                throw new ArgumentException("Replay key cannot be null or empty.", nameof(dedupeKey));

            return request.WithMetadata(RequestMetadataKeys.BackgroundReplayDedupeKey, dedupeKey);
        }
    }
}
