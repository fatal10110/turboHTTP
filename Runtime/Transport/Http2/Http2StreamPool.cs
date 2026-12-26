#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Bounded pool of <see cref="Http2Stream"/> instances, one per exchange, each with its response body state
    /// and queue (<see cref="Http2ExchangeBody"/>, #732). Pooled streams hold no header-block buffer: encoded
    /// field blocks accumulate in a connection-level buffer owned by the read loop (rented per block and
    /// returned at END_HEADERS), so an idle slot never retains a grown buffer.
    /// </summary>
    /// <remarks>
    /// Pool capacity (128) provides headroom above 100 concurrent streams, the smallest
    /// <c>SETTINGS_MAX_CONCURRENT_STREAMS</c> RFC 9113 Section 6.5.2 recommends a peer advertise (the
    /// initial value is unlimited). An idle slot keeps only the exchange's own objects (856 bytes on 64-bit
    /// .NET 8, all slots together about 107 KB): no buffer, no queue segment array and no reference to a request.
    /// </remarks>
    internal static class Http2StreamPool
    {
        private static readonly ObjectPool<Http2Stream> s_pool = new ObjectPool<Http2Stream>(
            factory: () => new Http2Stream(),
            capacity: 128,
            reset: s => s.PrepareForPool());

        /// <summary>
        /// Rents a stream from the pool and initialises it with the supplied per-request state.
        /// </summary>
        public static Http2Stream Rent(
            int streamId,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            int initialSendWindowSize,
            int initialRecvWindowSize,
            Http2Connection connection)
        {
            var stream = s_pool.Rent();
            stream.Initialize(streamId, request, handler, context,
                initialSendWindowSize, initialRecvWindowSize, connection);
            return stream;
        }

        /// <summary>
        /// Returns a stream to the pool. The pool's reset delegate calls
        /// <see cref="Http2Stream.PrepareForPool"/>, which clears the per-request references and
        /// state, those of the response body included; a pooled stream holds no buffer.
        /// </summary>
        public static void Return(Http2Stream stream) => s_pool.Return(stream);

        /// <summary>
        /// Counters of the process-wide stream pool, for leak checks (tests, the soak harness):
        /// <see cref="ObjectPoolDiagnostics.ActiveCount"/> is the number of streams not yet returned.
        /// </summary>
        internal static ObjectPoolDiagnostics GetDiagnostics() => s_pool.GetDiagnostics();
    }
}
