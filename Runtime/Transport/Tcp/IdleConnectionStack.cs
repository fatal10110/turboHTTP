using System;
using System.Collections.Generic;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// The idle connections of one pool key, ordered from the longest idle (index 0) to the most recently
    /// returned (#852). Requests push and pop at the newest end; the scavenger walks from the oldest end.
    /// Thread-safe: whoever takes a connection out owns it. The lock covers list operations only, never a
    /// socket check or a close.
    /// </summary>
    internal sealed class IdleConnectionStack
    {
        private readonly object _lock = new object();
        private readonly List<PooledConnection> _connections = new List<PooledConnection>();

        internal int Count
        {
            get
            {
                lock (_lock)
                    return _connections.Count;
            }
        }

        internal bool IsEmpty => Count == 0;

        /// <summary>Adds a connection as the most recently returned one.</summary>
        internal void Push(PooledConnection connection)
        {
            lock (_lock)
                _connections.Add(connection);
        }

        /// <summary>
        /// Puts a connection taken with <see cref="TryTakeAt"/> back at <paramref name="index"/>, or at the
        /// newest end when fewer connections are left.
        /// </summary>
        internal void InsertAt(int index, PooledConnection connection)
        {
            lock (_lock)
                _connections.Insert(Math.Min(index, _connections.Count), connection);
        }

        /// <summary>Takes the most recently returned connection.</summary>
        internal bool TryPop(out PooledConnection connection)
        {
            lock (_lock)
                return TryRemoveAtLocked(_connections.Count - 1, out connection);
        }

        /// <summary>Takes the connection at <paramref name="index"/>, counted from the longest idle one.</summary>
        internal bool TryTakeAt(int index, out PooledConnection connection)
        {
            lock (_lock)
                return TryRemoveAtLocked(index, out connection);
        }

        /// <summary>Reads the most recently returned connection, the one the next request gets, without taking it.</summary>
        internal bool TryPeek(out PooledConnection connection)
        {
            lock (_lock)
            {
                var count = _connections.Count;
                connection = count > 0 ? _connections[count - 1] : null;
                return count > 0;
            }
        }

        /// <summary>A copy ordered from the longest idle to the most recently returned. For tests.</summary>
        internal PooledConnection[] ToArray()
        {
            lock (_lock)
                return _connections.ToArray();
        }

        private bool TryRemoveAtLocked(int index, out PooledConnection connection)
        {
            if (index < 0 || index >= _connections.Count)
            {
                connection = null;
                return false;
            }

            connection = _connections[index];
            _connections.RemoveAt(index);
            return true;
        }
    }
}
