using System;
using System.Buffers;
using System.Collections.Generic;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// Array pool that counts rents and returns and refuses an array that is not rented from it, so a test sees
    /// a lost array (<see cref="Outstanding"/>) and a second return (<see cref="InvalidReturns"/>).
    /// </summary>
    internal sealed class TrackingArrayPool<T> : ArrayPool<T>
    {
        private readonly object _gate = new object();
        private readonly HashSet<T[]> _rented = new HashSet<T[]>();
        private readonly Stack<T[]> _free = new Stack<T[]>();
        private int _rents;
        private int _created;
        private int _invalidReturns;

        internal int Rents { get { lock (_gate) return _rents; } }

        internal int Created { get { lock (_gate) return _created; } }

        internal int Outstanding { get { lock (_gate) return _rented.Count; } }

        internal int InvalidReturns { get { lock (_gate) return _invalidReturns; } }

        // The queue rents one array size, so any free array fits.
        public override T[] Rent(int minimumLength)
        {
            lock (_gate)
            {
                _rents++;
                T[] array;
                if (_free.Count > 0)
                {
                    array = _free.Pop();
                }
                else
                {
                    _created++;
                    array = new T[minimumLength];
                }

                if (array.Length < minimumLength)
                    throw new InvalidOperationException("This pool serves one array size.");

                _rented.Add(array);
                return array;
            }
        }

        public override void Return(T[] array, bool clearArray = false)
        {
            lock (_gate)
            {
                if (!_rented.Remove(array))
                {
                    _invalidReturns++;
                    return;
                }

                if (clearArray)
                    Array.Clear(array, 0, array.Length);
                _free.Push(array);
            }
        }
    }
}
