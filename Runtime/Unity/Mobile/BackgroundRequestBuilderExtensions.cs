using System;
using TurboHTTP.Core;

namespace TurboHTTP.Unity.Mobile
{
    public static class BackgroundRequestBuilderExtensions
    {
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
