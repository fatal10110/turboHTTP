using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.RateLimit
{
    /// <summary>
    /// Priority levels for queued requests.
    /// </summary>
    public enum RequestPriority
    {
        /// <summary>High priority — processed before Normal and Low.</summary>
        High = 0,
        /// <summary>Normal priority — default for most requests.</summary>
        Normal = 1,
        /// <summary>Low priority — processed only when no higher-priority work is pending.</summary>
        Low = 2
    }

    /// <summary>
    /// Thread-safe, priority-based request queue with graceful shutdown support.
    /// Items are dequeued in priority order (High before Normal before Low).
    /// Within the same priority level, items are dequeued in FIFO order.
    /// </summary>
    /// <remarks>
    /// The queue is unbounded unless it is created with a capacity (<see cref="RequestQueue{T}(int)"/>);
    /// a bounded queue refuses items beyond <see cref="Capacity"/> across all priority levels.
    /// </remarks>
    /// <typeparam name="T">The type of items in the queue.</typeparam>
    public sealed class RequestQueue<T> : IDisposable
    {
        private readonly ConcurrentQueue<T>[] _queues;
        private readonly SemaphoreSlim _itemAvailable;
        private readonly CancellationTokenSource _shutdownCts;

        // Serializes the shutdown check with the enqueue (#511): Enqueue's check, push and _count
        // increment, Shutdown's flag write, and every _count decrement with its drained check run under
        // it. Once _shutdown is set under the gate no item can be added, so "shut down and _count == 0"
        // observed under the gate is final and _shutdownCts is only cancelled with nothing left behind.
        // The capacity check sits under the same gate as the increment, so Count never exceeds Capacity.
        private readonly object _gate = new object();
        private readonly int _capacity;
        private int _count;
        private int _disposed;
        private int _shutdown;
        private int _forceShutdown;

        // Test hook (#511): runs in Enqueue between the unlocked fast-path shutdown check and the
        // authoritative check under _gate, i.e. in the window where Shutdown used to strand an item.
        internal Action AfterEnqueueShutdownCheckForTest;

        // Test hook (#510): runs in TryTakeSignalledItem after a signal was consumed and before the
        // priority queues are scanned, i.e. where a concurrent consumer can take the item first.
        internal Action BeforeTakeSignalledItemForTest;

        /// <summary>
        /// Approximate number of items currently in the queue across all priority levels.
        /// </summary>
        public int Count => Volatile.Read(ref _count);

        /// <summary>
        /// True if <see cref="Shutdown"/> has been called.
        /// </summary>
        public bool IsShutdown => Volatile.Read(ref _shutdown) != 0;

        /// <summary>
        /// The most items the queue holds at once across all priority levels.
        /// <see cref="int.MaxValue"/> for a queue created without a capacity (unbounded).
        /// </summary>
        public int Capacity => _capacity;

        /// <summary>
        /// Creates a new unbounded request queue.
        /// </summary>
        public RequestQueue()
            : this(int.MaxValue)
        {
        }

        /// <summary>
        /// Creates a new request queue that holds at most <paramref name="capacity"/> items across all
        /// priority levels. <see cref="Enqueue"/> throws and <see cref="TryEnqueue"/> returns false while
        /// the queue is full.
        /// </summary>
        /// <param name="capacity">The most items the queue holds at once; must be at least 1.
        /// <see cref="int.MaxValue"/> means unbounded.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is less than 1.</exception>
        public RequestQueue(int capacity)
        {
            if (capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least 1.");

            _capacity = capacity;
            int priorityCount = 3; // High, Normal, Low
            _queues = new ConcurrentQueue<T>[priorityCount];
            for (int i = 0; i < priorityCount; i++)
                _queues[i] = new ConcurrentQueue<T>();

            _itemAvailable = new SemaphoreSlim(0);
            _shutdownCts = new CancellationTokenSource();
        }

        /// <summary>
        /// Enqueue an item with the specified priority.
        /// </summary>
        /// <param name="item">The item to enqueue.</param>
        /// <param name="priority">The priority level. Default is <see cref="RequestPriority.Normal"/>.</param>
        /// <exception cref="InvalidOperationException">The queue has been shut down, or it is full
        /// (<see cref="Count"/> has reached <see cref="Capacity"/>).</exception>
        /// <exception cref="ObjectDisposedException">The queue has been disposed.</exception>
        public void Enqueue(T item, RequestPriority priority = RequestPriority.Normal)
        {
            if (!TryEnqueue(item, priority))
                throw new InvalidOperationException("The queue is full (capacity " + _capacity + ").");
        }

        /// <summary>
        /// Enqueue an item with the specified priority unless the queue is full.
        /// </summary>
        /// <param name="item">The item to enqueue.</param>
        /// <param name="priority">The priority level. Default is <see cref="RequestPriority.Normal"/>.</param>
        /// <returns>True if the item was enqueued; false if <see cref="Count"/> has reached
        /// <see cref="Capacity"/>.</returns>
        /// <exception cref="InvalidOperationException">The queue has been shut down.</exception>
        /// <exception cref="ObjectDisposedException">The queue has been disposed.</exception>
        public bool TryEnqueue(T item, RequestPriority priority = RequestPriority.Normal)
        {
            ThrowIfDisposed();

            if (Volatile.Read(ref _shutdown) != 0)
                throw new InvalidOperationException("Cannot enqueue items after shutdown.");

            AfterEnqueueShutdownCheckForTest?.Invoke();

            lock (_gate)
            {
                // Authoritative check: Shutdown may have run since the fast-path check above.
                if (Volatile.Read(ref _shutdown) != 0)
                    throw new InvalidOperationException("Cannot enqueue items after shutdown.");

                // Every decrement also runs under the gate, so this check is exact (#510).
                if (Volatile.Read(ref _count) >= _capacity)
                    return false;

                _queues[(int)priority].Enqueue(item);
                Interlocked.Increment(ref _count);
            }

            // Outside the gate: the item is counted, so a graceful shutdown cannot cancel the waiters
            // before this signal is consumed.
            _itemAvailable.Release();
            return true;
        }

        /// <summary>
        /// Dequeue the highest-priority item. Blocks asynchronously until an item is available.
        /// </summary>
        /// <param name="cancellationToken">Token to cancel the wait.</param>
        /// <returns>The dequeued item.</returns>
        /// <exception cref="OperationCanceledException">The token was cancelled or the queue was shut down.</exception>
        /// <exception cref="ObjectDisposedException">The queue has been disposed.</exception>
        public async Task<T> DequeueAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Items still queued are handed out before the shutdown token is honoured (#511); only
                // ForceShutdown and Dispose end the wait with items left.
                if (Volatile.Read(ref _forceShutdown) != 0)
                    throw new OperationCanceledException("Queue has been shut down.");

                if (TryDequeueCore(out T item))
                    return item;

                if (Volatile.Read(ref _shutdown) != 0 && Volatile.Read(ref _count) == 0)
                    throw new OperationCanceledException("Queue has been shut down.");

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _shutdownCts.Token);
                try
                {
                    await _itemAvailable.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // One clause (#320). A graceful shutdown cancels only once drained; still take an
                    // item that is signalled, so the shutdown token never strands one.
                    if (cancellationToken.IsCancellationRequested ||
                        Volatile.Read(ref _forceShutdown) != 0 ||
                        !TryDequeueCore(out item))
                    {
                        throw;
                    }

                    return item;
                }

                if (TryTakeSignalledItem(out item))
                    return item;

                // Rare contention path: a signal was consumed but no item was observed. The item that
                // signal stands for is still queued, so give the signal back as TryDequeue does (#510);
                // dropping it would leave that item without a signal and strand it. Then retry.
                RestoreSignal();
            }
        }

        /// <summary>
        /// Try to dequeue an item without waiting.
        /// </summary>
        /// <param name="item">The dequeued item, or default if the queue is empty.</param>
        /// <returns>True if an item was dequeued; false if the queue is empty.</returns>
        public bool TryDequeue(out T item)
        {
            ThrowIfDisposed();
            return TryDequeueCore(out item);
        }

        // Takes an item only when a signal is available without waiting.
        private bool TryDequeueCore(out T item)
        {
            item = default;

            if (!_itemAvailable.Wait(0))
                return false;

            if (TryTakeSignalledItem(out item))
                return true;

            // Rare contention path: a permit was consumed but no item was observed.
            RestoreSignal();
            return false;
        }

        // Gives back a consumed _itemAvailable signal for which no item was observed, so the signal
        // count keeps matching the queued items. Both dequeue paths use it (#510).
        private void RestoreSignal()
        {
            try
            {
                _itemAvailable.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore races with disposal.
            }
        }

        // Called after consuming one _itemAvailable signal.
        private bool TryTakeSignalledItem(out T item)
        {
            BeforeTakeSignalledItemForTest?.Invoke();

            for (int i = 0; i < _queues.Length; i++)
            {
                if (_queues[i].TryDequeue(out item))
                {
                    bool drained;
                    lock (_gate)
                    {
                        Interlocked.Decrement(ref _count);
                        drained = Volatile.Read(ref _shutdown) != 0 && Volatile.Read(ref _count) == 0;
                    }

                    if (drained)
                        CancelShutdownWaiters();
                    return true;
                }
            }

            item = default;
            return false;
        }

        /// <summary>
        /// Initiate graceful shutdown. No new items can be enqueued.
        /// Pending <see cref="DequeueAsync"/> calls will throw <see cref="OperationCanceledException"/>
        /// once remaining items are drained.
        /// </summary>
        public void Shutdown()
        {
            bool drained;
            lock (_gate)
            {
                Interlocked.Exchange(ref _shutdown, 1);
                drained = Volatile.Read(ref _count) == 0;
            }

            if (drained)
                CancelShutdownWaiters();
        }

        /// <summary>
        /// Initiate immediate shutdown. No new items can be enqueued and all pending
        /// and future <see cref="DequeueAsync"/> calls are canceled immediately,
        /// even if items remain in the queue.
        /// </summary>
        public void ForceShutdown()
        {
            lock (_gate)
            {
                Interlocked.Exchange(ref _forceShutdown, 1);
                Interlocked.Exchange(ref _shutdown, 1);
            }

            CancelShutdownWaiters();
        }

        /// <summary>
        /// Disposes the queue, releasing the internal semaphore.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            lock (_gate)
            {
                Interlocked.Exchange(ref _forceShutdown, 1);
                Interlocked.Exchange(ref _shutdown, 1);
            }

            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore races with in-flight shutdown/dispose.
            }
            _itemAvailable.Dispose();
            _shutdownCts.Dispose();
        }

        // Cancelled outside _gate: cancellation callbacks never run under the lock.
        private void CancelShutdownWaiters()
        {
            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore races with disposal.
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(RequestQueue<T>));
        }
    }
}
