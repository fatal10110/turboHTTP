using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// A counted reference to a pooled <see cref="Http2Stream"/>: while it is held, the exchange (the stream, its
    /// body state and its queue) is not returned to <see cref="Http2StreamPool"/>. It is the only way to reach a
    /// stream through a lookup (<see cref="Http2ActiveStreams"/>) or a response body handle
    /// (<see cref="Http2ResponseBodySource"/>), so neither can touch an exchange that was reused meanwhile (#732).
    /// Dispose it exactly once; do not copy it into a second owner. The default value holds nothing.
    /// </summary>
    internal readonly struct Http2StreamLease : IDisposable
    {
        private Http2StreamLease(Http2Stream stream)
        {
            Stream = stream;
        }

        /// <summary>The leased stream; null for an empty lease.</summary>
        internal Http2Stream Stream { get; }

        /// <summary>For a lookup: false when the stream is not (or no longer) this exchange of this connection.</summary>
        internal static bool TryAcquire(
            Http2Stream stream,
            int streamId,
            Http2Connection connection,
            out Http2StreamLease lease)
        {
            bool acquired = stream.TryAcquireLease(streamId, connection);
            lease = acquired ? new Http2StreamLease(stream) : default;
            return acquired;
        }

        /// <summary>For a body handle: false once the exchange of <paramref name="rentalGeneration"/> was returned.</summary>
        internal static bool TryAcquire(Http2Stream stream, int rentalGeneration, out Http2StreamLease lease)
        {
            bool acquired = stream.TryAcquireLease(rentalGeneration);
            lease = acquired ? new Http2StreamLease(stream) : default;
            return acquired;
        }

        public void Dispose() => Stream?.ReleaseLease();
    }

    /// <summary>
    /// The open streams of one connection by stream id. A lookup hands out an <see cref="Http2StreamLease"/>, never
    /// the stream itself (#732). Counting open streams and what follows a removal are the connection's.
    /// </summary>
    internal sealed class Http2ActiveStreams
    {
        private readonly ConcurrentDictionary<int, Http2Stream> _streams = new ConcurrentDictionary<int, Http2Stream>();
        private readonly Http2Connection _connection;

        internal Http2ActiveStreams(Http2Connection connection)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        }

        internal int Count => _streams.Count;

        internal void Add(int streamId, Http2Stream stream) => _streams[streamId] = stream;

        internal bool Contains(int streamId) => _streams.ContainsKey(streamId);

        /// <summary>True while <paramref name="stream"/>, which the caller holds, is the entry of the id.</summary>
        internal bool Contains(int streamId, Http2Stream stream) =>
            _streams.TryGetValue(streamId, out var active) && ReferenceEquals(active, stream);

        /// <summary>Removes the id only while <paramref name="stream"/> is its entry; true for the one caller that did.</summary>
        internal bool Remove(int streamId, Http2Stream stream) =>
            ((ICollection<KeyValuePair<int, Http2Stream>>)_streams).Remove(
                new KeyValuePair<int, Http2Stream>(streamId, stream));

        /// <summary>The caller disposes the lease when this returns true.</summary>
        internal bool TryLease(int streamId, out Http2StreamLease lease)
        {
            if (_streams.TryGetValue(streamId, out var stream))
                return Http2StreamLease.TryAcquire(stream, streamId, _connection, out lease);

            lease = default;
            return false;
        }

        /// <summary>
        /// Removes whatever stream is registered under the id; true for the one caller that removed it, which
        /// disposes the lease. The lease is empty when the exchange was already on its way back to the pool.
        /// </summary>
        internal bool TryTake(int streamId, out Http2StreamLease lease)
        {
            if (!_streams.TryRemove(streamId, out var stream))
            {
                lease = default;
                return false;
            }

            Http2StreamLease.TryAcquire(stream, streamId, _connection, out lease);
            return true;
        }

        /// <summary>
        /// The ids, for connection-wide scans; streams may come and go meanwhile. The scan leases each stream itself.
        /// </summary>
        public IdEnumerator GetEnumerator() => new IdEnumerator(_streams.GetEnumerator());

        internal struct IdEnumerator : IDisposable
        {
            private readonly IEnumerator<KeyValuePair<int, Http2Stream>> _entries;

            internal IdEnumerator(IEnumerator<KeyValuePair<int, Http2Stream>> entries)
            {
                _entries = entries;
            }

            public int Current => _entries.Current.Key;

            public bool MoveNext() => _entries.MoveNext();

            public void Dispose() => _entries.Dispose();
        }
    }
}
