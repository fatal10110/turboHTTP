using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Queue between one or more writers and one reader. A completed channel still delivers what is queued;
    /// after that a read ends with the completion error, or without one with a <see cref="ReadResult"/>
    /// that holds no item. The end of the channel is not an exception (#722). The owner may use a channel again
    /// after <see cref="Reset"/> (#732).
    /// </summary>
    internal sealed class SingleReaderChannel<T>
    {
        private const int SegmentSize = 32;

        /// <summary>Outcome of <see cref="ReadAsync"/>: one item, or the end of a completed channel.</summary>
        internal readonly struct ReadResult
        {
            private readonly T _item;
            private readonly bool _hasItem;

            internal ReadResult(T item)
            {
                _item = item;
                _hasItem = true;
            }

            /// <summary>False when the channel completed without an error and every item was read.</summary>
            internal bool TryGetItem(out T item)
            {
                item = _item;
                return _hasItem;
            }
        }

        private sealed class Segment
        {
            public readonly T[] Items;
            public int Head;
            public int Tail;
            public Segment Next;

            public Segment(T[] items)
            {
                Items = items ?? throw new ArgumentNullException(nameof(items));
            }
        }

        private readonly object _gate = new object();
        private readonly PendingReadSource _pendingRead = new PendingReadSource();
        private readonly int _capacity;
        private ArrayPool<T> _segmentPool;

        private CancellationTokenRegistration _pendingCancellation;
        private CancellationToken _pendingCancellationToken;
        private Exception _error;
        private int _count;
        private bool _completed;
        private bool _readPending;
        // Rented on the first queued item. An open channel keeps its last segment for the next item; a
        // completed one returns it once drained (#735), and no write can rent another after that.
        private Segment _headSegment;
        private Segment _tailSegment;

        /// <param name="capacity">Most items the channel queues.</param>
        /// <param name="segmentPool">Pool of the segment arrays; <see cref="ArrayPool{T}.Shared"/> when null.</param>
        public SingleReaderChannel(int capacity, ArrayPool<T> segmentPool = null)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity), "Must be greater than 0.");

            _capacity = capacity;
            _segmentPool = segmentPool ?? ArrayPool<T>.Shared;
        }

        public int Capacity => _capacity;

        /// <summary>
        /// Opens the channel again for a new writer and reader, empty and without a reference to an item, error or
        /// token of the last use; its segment arrays go back to their pool. Only for a channel no one uses: a
        /// waiting reader is an error, and the owner makes sure that no call is still running.
        /// </summary>
        /// <param name="segmentPool">Pool of the segment arrays from now on; <see cref="ArrayPool{T}.Shared"/> when null.</param>
        public void Reset(ArrayPool<T> segmentPool = null)
        {
            lock (_gate)
            {
                if (_readPending)
                    throw new InvalidOperationException("A channel with a pending reader cannot be reset.");

                while (_headSegment != null)
                {
                    var segment = _headSegment;
                    _headSegment = segment.Next;
                    ReturnSegment(segment);
                }

                _tailSegment = null;
                _segmentPool = segmentPool ?? ArrayPool<T>.Shared;
                _pendingRead.Reset();
                _pendingCancellation = default;
                _pendingCancellationToken = default;
                _error = null;
                _count = 0;
                _completed = false;
            }
        }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _count;
                }
            }
        }

        public bool TryWrite(T item)
        {
            PendingReadSource pendingRead = null;
            CancellationTokenRegistration cancellation;

            lock (_gate)
            {
                ThrowIfCompletedOrFaulted();

                if (_readPending)
                {
                    pendingRead = _pendingRead;
                    _readPending = false;
                    cancellation = TakePendingCancellation_NoLock();
                }
                else
                {
                    if (_count == _capacity)
                        return false;

                    Enqueue(item);
                    return true;
                }
            }

            // Disposed outside _gate: Dispose waits for a running CancelPendingRead, which needs _gate.
            cancellation.Dispose();
            pendingRead.SetResult(new ReadResult(item));
            return true;
        }

        public bool TryRead(out T item)
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    item = default;
                    return false;
                }

                item = Dequeue();
                return true;
            }
        }

        /// <summary>
        /// Reads the next item, waiting for one while the channel is open. A completed and drained channel
        /// gives a result without an item, or throws the error it was completed with.
        /// </summary>
        public ValueTask<ReadResult> ReadAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (_count > 0)
                    return new ValueTask<ReadResult>(new ReadResult(Dequeue()));

                if (_error != null)
                    return new ValueTask<ReadResult>(Task.FromException<ReadResult>(_error));

                if (_completed)
                    return new ValueTask<ReadResult>(default(ReadResult));

                if (_readPending)
                    throw new InvalidOperationException("Only one pending reader is allowed.");

                if (ct.IsCancellationRequested)
                    return new ValueTask<ReadResult>(Task.FromCanceled<ReadResult>(ct));

                _readPending = true;
                _pendingRead.Reset();
                _pendingCancellationToken = ct;
                if (ct.CanBeCanceled)
                {
                    _pendingCancellation = ct.Register(
                        static state => ((SingleReaderChannel<T>)state).CancelPendingRead(),
                        this);
                }

                return _pendingRead.AsValueTask();
            }
        }

        /// <summary>
        /// Ends the channel; the first call wins. Queued items stay readable, and a waiting reader gets
        /// <paramref name="error"/> or, without one, a result that holds no item.
        /// </summary>
        public void Complete(Exception error = null)
        {
            PendingReadSource pendingRead = null;
            CancellationTokenRegistration cancellation = default;

            lock (_gate)
            {
                if (_completed)
                    return;

                _completed = true;
                if (error != null)
                    _error = error;

                if (_count == 0)
                    ReturnLastSegment_NoLock();

                if (_readPending)
                {
                    pendingRead = _pendingRead;
                    _readPending = false;
                    cancellation = TakePendingCancellation_NoLock();
                }
            }

            cancellation.Dispose();
            if (pendingRead == null)
                return;

            if (error != null)
                pendingRead.SetException(error);
            else
                pendingRead.SetResult(default);
        }

        /// <summary>
        /// Detaches the pending read's cancellation registration under <see cref="_gate"/>. The caller
        /// disposes it after leaving the lock: disposing waits for a callback that is already running,
        /// and that callback (<see cref="CancelPendingRead"/>) takes <see cref="_gate"/>, so disposing
        /// inside the lock deadlocks a writer against a concurrent cancellation.
        /// </summary>
        private CancellationTokenRegistration TakePendingCancellation_NoLock()
        {
            var cancellation = _pendingCancellation;
            _pendingCancellation = default;
            _pendingCancellationToken = default;
            return cancellation;
        }

        private void CancelPendingRead()
        {
            PendingReadSource pendingRead = null;
            CancellationToken cancellationToken = default;
            CancellationTokenRegistration cancellation;

            lock (_gate)
            {
                if (!_readPending)
                    return;

                _readPending = false;
                pendingRead = _pendingRead;
                cancellationToken = _pendingCancellationToken;
                cancellation = TakePendingCancellation_NoLock();
            }

            cancellation.Dispose();
            pendingRead.SetException(new OperationCanceledException(cancellationToken));
        }

        private void Enqueue(T item)
        {
            if (_tailSegment == null)
            {
                _headSegment = _tailSegment = RentSegment();
            }
            else if (_tailSegment.Tail >= SegmentSize)
            {
                var next = RentSegment();
                _tailSegment.Next = next;
                _tailSegment = next;
            }

            _tailSegment.Items[_tailSegment.Tail++] = item;
            _count++;
        }

        private T Dequeue()
        {
            var segment = _headSegment;
            var item = segment.Items[segment.Head];
            segment.Items[segment.Head] = default;
            segment.Head++;
            _count--;

            if (segment.Head == segment.Tail)
            {
                if (segment.Next != null)
                {
                    var next = segment.Next;
                    ReturnSegment(segment);
                    _headSegment = next;
                }
                else if (_completed)
                {
                    ReturnLastSegment_NoLock();
                }
                else
                {
                    segment.Head = 0;
                    segment.Tail = 0;
                    _tailSegment = segment;
                }
            }

            return item;
        }

        // Only for a completed and drained channel: nothing reads or writes a segment afterwards.
        private void ReturnLastSegment_NoLock()
        {
            var segment = _headSegment;
            _headSegment = null;
            _tailSegment = null;
            ReturnSegment(segment);
        }

        private Segment RentSegment()
        {
            var items = _segmentPool.Rent(SegmentSize);
            Array.Clear(items, 0, Math.Min(items.Length, SegmentSize));
            return new Segment(items);
        }

        private void ReturnSegment(Segment segment)
        {
            if (segment == null)
                return;

            var items = segment.Items;
            Array.Clear(items, 0, Math.Min(items.Length, SegmentSize));
            segment.Head = 0;
            segment.Tail = 0;
            segment.Next = null;
            _segmentPool.Return(items);
        }

        private void ThrowIfCompletedOrFaulted()
        {
            if (_error != null)
                throw new InvalidOperationException("Channel faulted.", _error);
            if (_completed)
                throw new InvalidOperationException("Channel completed.");
        }

        private sealed class PendingReadSource : IValueTaskSource<ReadResult>
        {
            private ManualResetValueTaskSourceCore<int> _core;
            private ReadResult _result;

            public PendingReadSource()
            {
                _core = new ManualResetValueTaskSourceCore<int>
                {
                    RunContinuationsAsynchronously = true
                };
            }

            public void Reset()
            {
                _result = default;
                _core.Reset();
            }

            public ValueTask<ReadResult> AsValueTask()
            {
                return new ValueTask<ReadResult>(this, _core.Version);
            }

            public void SetResult(ReadResult result)
            {
                _result = result;
                _core.SetResult(1);
            }

            public void SetException(Exception error)
            {
                if (error == null)
                    throw new ArgumentNullException(nameof(error));

                _core.SetException(error);
            }

            ReadResult IValueTaskSource<ReadResult>.GetResult(short token)
            {
                _core.GetResult(token);
                return _result;
            }

            ValueTaskSourceStatus IValueTaskSource<ReadResult>.GetStatus(short token)
            {
                return _core.GetStatus(token);
            }

            void IValueTaskSource<ReadResult>.OnCompleted(
                Action<object> continuation,
                object state,
                short token,
                ValueTaskSourceOnCompletedFlags flags)
            {
                _core.OnCompleted(continuation, state, token, flags);
            }
        }
    }
}
