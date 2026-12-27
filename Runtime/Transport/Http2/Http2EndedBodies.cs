using System;
using System.Collections.Generic;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// The streamed responses of one connection that ended, completely or with a failure (a peer reset, a stream
    /// error), before the caller read them, by stream id (#406). They left <see cref="Http2ActiveStreams"/>, but
    /// what they buffer still counts against the connection's budget, so the stall scan has to find them. The
    /// entries are weak: a response the caller dropped is still collected, and its finalizer releases the body. Any
    /// thread.
    /// </summary>
    internal sealed class Http2EndedBodies
    {
        // References kept for reuse, so that a response in the steady state allocates none.
        private const int MaxSpareEntries = 16;

        // Guards the fields below. Nothing else is locked inside it.
        private readonly object _gate = new object();
        private readonly Dictionary<int, WeakReference<Http2Stream>> _streams =
            new Dictionary<int, WeakReference<Http2Stream>>();
        private readonly Stack<WeakReference<Http2Stream>> _spareEntries = new Stack<WeakReference<Http2Stream>>();

        /// <summary>Records a stream once; the caller holds it. Stream ids are never used twice on a connection.</summary>
        internal void Add(int streamId, Http2Stream stream)
        {
            lock (_gate)
            {
                if (_spareEntries.Count == 0)
                {
                    _streams[streamId] = new WeakReference<Http2Stream>(stream);
                    return;
                }

                var entry = _spareEntries.Pop();
                entry.SetTarget(stream);
                _streams[streamId] = entry;
            }
        }

        internal void Remove(int streamId)
        {
            lock (_gate)
            {
                if (!_streams.Remove(streamId, out var entry) || _spareEntries.Count >= MaxSpareEntries)
                    return;

                entry.SetTarget(null);
                _spareEntries.Push(entry);
            }
        }

        /// <summary>The ids of now, the oldest stream first. Allocates: for the rare scan of a used-up budget.</summary>
        internal int[] SnapshotOldestFirst()
        {
            int[] ids;
            lock (_gate)
            {
                ids = new int[_streams.Count];
                _streams.Keys.CopyTo(ids, 0);
            }

            Array.Sort(ids);
            return ids;
        }

        /// <summary>Leases the stream of the id; false when its body ended or it is no longer this exchange.</summary>
        internal bool TryLease(int streamId, Http2Connection connection, out Http2StreamLease lease)
        {
            Http2Stream stream;
            lock (_gate)
            {
                if (!_streams.TryGetValue(streamId, out var entry) || !entry.TryGetTarget(out stream))
                {
                    lease = default;
                    return false;
                }
            }

            return Http2StreamLease.TryAcquire(stream, streamId, connection, out lease);
        }
    }
}
