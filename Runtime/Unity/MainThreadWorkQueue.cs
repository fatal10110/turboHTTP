using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Backpressure behavior when the main-thread user-work queue reaches capacity.
    /// </summary>
    public enum MainThreadBackpressurePolicy
    {
        /// <summary>
        /// Reject newly enqueued user work immediately.
        /// </summary>
        Reject = 0,

        /// <summary>
        /// Wait for queue capacity until cancellation/timeout.
        /// </summary>
        Wait = 1,

        /// <summary>
        /// Drop the oldest queued user work and accept the new one. The dropped item's task faults
        /// with <see cref="MainThreadDispatchRejectedException"/>
        /// (<see cref="MainThreadDispatchRejectionReason.DroppedOldest"/>).
        /// Control-plane work is never dropped.
        /// </summary>
        DropOldest = 2
    }

    /// <summary>
    /// Work classification for the dispatcher queue.
    /// </summary>
    public enum MainThreadDispatcherWorkKind
    {
        User = 0,
        Control = 1
    }

    /// <summary>
    /// Dispatcher runtime lifecycle state.
    /// </summary>
    public enum MainThreadDispatcherLifecycleState
    {
        Uninitialized = 0,
        Initializing = 1,
        Ready = 2,
        Disposing = 3,
        Reloading = 4
    }

    /// <summary>
    /// Runtime configuration for the dispatcher and its bounded work queue.
    /// </summary>
    public sealed class MainThreadDispatcherSettings
    {
        /// <summary>
        /// Maximum queued user work items.
        /// </summary>
        public int UserQueueCapacity { get; set; } = 512;

        /// <summary>
        /// Backpressure policy when the queue is full.
        /// </summary>
        public MainThreadBackpressurePolicy BackpressurePolicy { get; set; } =
            MainThreadBackpressurePolicy.Reject;

        /// <summary>
        /// Wait timeout for <see cref="MainThreadBackpressurePolicy.Wait"/>.
        /// </summary>
        public TimeSpan WaitTimeout { get; set; } = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// Upper bound for pending queue waiters to avoid unbounded waiter growth.
        /// </summary>
        public int MaxPendingWaiters { get; set; } = 2048;

        /// <summary>
        /// Maximum work items executed per frame.
        /// </summary>
        public int MaxItemsPerFrame { get; set; } = 128;

        /// <summary>
        /// Maximum dispatch time budget per frame.
        /// </summary>
        public double MaxWorkTimeMs { get; set; } = 2.0;

        /// <summary>
        /// Number of user items to shed on low-memory callback.
        /// </summary>
        public int LowMemoryDropCount { get; set; } = 128;

        /// <summary>
        /// Enable direct inline execution when already on the main thread.
        /// </summary>
        public bool AllowInlineExecutionOnMainThread { get; set; } = true;

        public MainThreadDispatcherSettings Clone()
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = UserQueueCapacity,
                BackpressurePolicy = BackpressurePolicy,
                WaitTimeout = WaitTimeout,
                MaxPendingWaiters = MaxPendingWaiters,
                MaxItemsPerFrame = MaxItemsPerFrame,
                MaxWorkTimeMs = MaxWorkTimeMs,
                LowMemoryDropCount = LowMemoryDropCount,
                AllowInlineExecutionOnMainThread = AllowInlineExecutionOnMainThread
            };
        }

        public void Validate()
        {
            if (UserQueueCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(UserQueueCapacity),
                    UserQueueCapacity,
                    "UserQueueCapacity must be at least 1.");
            }

            if (MaxPendingWaiters < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxPendingWaiters),
                    MaxPendingWaiters,
                    "MaxPendingWaiters must be at least 1.");
            }

            if (MaxItemsPerFrame < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxItemsPerFrame),
                    MaxItemsPerFrame,
                    "MaxItemsPerFrame must be at least 1.");
            }

            if (MaxWorkTimeMs <= 0d)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxWorkTimeMs),
                    MaxWorkTimeMs,
                    "MaxWorkTimeMs must be greater than 0.");
            }

            if (LowMemoryDropCount < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(LowMemoryDropCount),
                    LowMemoryDropCount,
                    "LowMemoryDropCount must be at least 1.");
            }
        }
    }

    /// <summary>
    /// Snapshot metrics for the bounded dispatcher queue.
    /// </summary>
    public readonly struct MainThreadWorkQueueMetrics
    {
        public MainThreadWorkQueueMetrics(
            int userQueueDepth,
            int controlQueueDepth,
            int waiterDepth,
            long enqueuedItems,
            long dequeuedItems,
            long rejectedItems,
            long droppedItems,
            long waitedItems,
            long lowMemoryDroppedItems)
        {
            UserQueueDepth = userQueueDepth;
            ControlQueueDepth = controlQueueDepth;
            WaiterDepth = waiterDepth;
            EnqueuedItems = enqueuedItems;
            DequeuedItems = dequeuedItems;
            RejectedItems = rejectedItems;
            DroppedItems = droppedItems;
            WaitedItems = waitedItems;
            LowMemoryDroppedItems = lowMemoryDroppedItems;
        }

        public int UserQueueDepth { get; }
        public int ControlQueueDepth { get; }
        public int WaiterDepth { get; }
        public int TotalQueueDepth => UserQueueDepth + ControlQueueDepth;
        public long EnqueuedItems { get; }
        public long DequeuedItems { get; }
        public long RejectedItems { get; }
        public long DroppedItems { get; }
        public long WaitedItems { get; }
        public long LowMemoryDroppedItems { get; }
    }

    internal interface IMainThreadDispatchWorkItem
    {
        void Execute();
        void Fail(Exception exception);
    }

    internal readonly struct MainThreadDequeuedWorkItem
    {
        public MainThreadDequeuedWorkItem(
            IMainThreadDispatchWorkItem workItem,
            MainThreadDispatcherWorkKind kind,
            long enqueueTimestamp)
        {
            WorkItem = workItem;
            Kind = kind;
            EnqueueTimestamp = enqueueTimestamp;
        }

        public IMainThreadDispatchWorkItem WorkItem { get; }
        public MainThreadDispatcherWorkKind Kind { get; }
        public long EnqueueTimestamp { get; }
    }

    internal sealed class MainThreadWorkQueue
    {
        private readonly object _gate = new object();
        private readonly Queue<QueueEntry> _controlQueue = new Queue<QueueEntry>();
        private readonly Queue<QueueEntry> _userQueue = new Queue<QueueEntry>();
        // Lifecycle work (WebSocket connected/closed/disconnected, #90) that user-lane backpressure
        // would have rejected, evicted or shed: it is never dropped, and it runs only after every user
        // item queued before it and before the user items queued after it (#1478). Owned by _gate. It
        // holds no ordinary user work, so the user queue itself never grows past its capacity; each
        // producer bounds its own lifecycle work (one item per lifecycle event). Kept sorted by barrier,
        // oldest first, so the head is always the next lifecycle entry in queue order.
        private readonly LinkedList<LifecycleEntry> _lifecycleQueue = new LinkedList<LifecycleEntry>();
        // Callers waiting for user-queue space under the Wait policy, oldest first. Owned by _gate. A
        // waiter that times out or is canceled removes its own node (#973), so Count is the number of
        // live waiters that MaxPendingWaiters bounds.
        private readonly LinkedList<TaskCompletionSource<bool>> _spaceWaiters =
            new LinkedList<TaskCompletionSource<bool>>();

        private int _userQueueCapacity;
        private MainThreadBackpressurePolicy _backpressurePolicy;
        private TimeSpan _waitTimeout;
        private int _maxPendingWaiters;
        private bool _rejectNewWork;
        private string _rejectReason;

        private long _enqueuedItems;
        private long _dequeuedItems;
        private long _rejectedItems;
        private long _droppedItems;
        private long _waitedItems;
        private long _lowMemoryDroppedItems;

        // User items ever enqueued and ever removed (run, dropped, shed or failed). Every removal takes
        // the head of the FIFO user queue, so once _userRemoved reaches a lifecycle entry's barrier no
        // user item queued before that entry is left. Owned by _gate.
        private long _userEnqueued;
        private long _userRemoved;

        public MainThreadWorkQueue(MainThreadDispatcherSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            settings.Validate();

            _userQueueCapacity = settings.UserQueueCapacity;
            _backpressurePolicy = settings.BackpressurePolicy;
            _waitTimeout = settings.WaitTimeout;
            _maxPendingWaiters = settings.MaxPendingWaiters;
            _rejectReason = "MainThreadDispatcher queue is unavailable.";
        }

        public void Reconfigure(MainThreadDispatcherSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            settings.Validate();

            List<QueueEntry> dropped = null;

            lock (_gate)
            {
                _userQueueCapacity = settings.UserQueueCapacity;
                _backpressurePolicy = settings.BackpressurePolicy;
                _waitTimeout = settings.WaitTimeout;
                _maxPendingWaiters = settings.MaxPendingWaiters;

                if (_userQueue.Count > _userQueueCapacity)
                {
                    dropped = new List<QueueEntry>(_userQueue.Count - _userQueueCapacity);
                    while (_userQueue.Count > _userQueueCapacity)
                    {
                        var entry = DequeueUser_NoLock();
                        SignalSpaceWaiter_NoLock();
                        if (entry.IsLifecycle)
                        {
                            MoveToLifecycleLane_NoLock(entry);
                            continue;
                        }

                        dropped.Add(entry);
                        _droppedItems++;
                    }
                }
            }

            if (dropped == null || dropped.Count == 0)
                return;

            var dropException = new MainThreadDispatchRejectedException(
                MainThreadDispatchRejectionReason.DroppedOldest,
                "MainThreadDispatcher queue was resized and dropped oldest queued work.");

            for (var i = 0; i < dropped.Count; i++)
            {
                TryFailWorkItem(dropped[i].WorkItem, dropException);
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _rejectNewWork = false;
                _rejectReason = "MainThreadDispatcher queue is unavailable.";
            }
        }

        public void RejectNewWork(string reason)
        {
            lock (_gate)
            {
                _rejectNewWork = true;
                _rejectReason = string.IsNullOrWhiteSpace(reason)
                    ? "MainThreadDispatcher queue is unavailable."
                    : reason;
            }
        }

        /// <summary>
        /// Queues <paramref name="workItem"/>. User work is subject to the backpressure policy; with
        /// <paramref name="lifecycle"/> set it is never turned away: where the policy would reject it
        /// (Reject, Wait with the waiter limit reached or the wait timed out) it takes the lifecycle lane
        /// behind every user item queued so far, and where DropOldest, a resize or low-memory shedding
        /// would evict it, it moves to the lifecycle lane ahead of the user items queued after it (#1478).
        /// </summary>
        public async ValueTask EnqueueAsync(
            IMainThreadDispatchWorkItem workItem,
            MainThreadDispatcherWorkKind workKind,
            CancellationToken cancellationToken,
            bool lifecycle = false)
        {
            if (workItem == null) throw new ArgumentNullException(nameof(workItem));

            if (workKind == MainThreadDispatcherWorkKind.Control)
            {
                lock (_gate)
                {
                    EnsureAcceptingWork_NoLock();
                    EnqueueControl_NoLock(workItem);
                }

                return;
            }

            var waitTimedOut = false;
            while (true)
            {
                LinkedListNode<TaskCompletionSource<bool>> waiter = null;
                var waitTimeout = TimeSpan.Zero;
                IMainThreadDispatchWorkItem droppedWorkItem = null;

                lock (_gate)
                {
                    EnsureAcceptingWork_NoLock();

                    if (_userQueue.Count < _userQueueCapacity)
                    {
                        EnqueueUser_NoLock(workItem, lifecycle);
                        return;
                    }

                    switch (_backpressurePolicy)
                    {
                        case MainThreadBackpressurePolicy.Reject:
                            if (lifecycle)
                            {
                                EnqueueLifecycleBehindUserWork_NoLock(workItem);
                                return;
                            }

                            _rejectedItems++;
                            throw new MainThreadDispatchRejectedException(
                                MainThreadDispatchRejectionReason.QueueFull,
                                "MainThreadDispatcher queue is full and rejected new user work.");

                        case MainThreadBackpressurePolicy.DropOldest:
                            {
                                if (_userQueue.Count > 0)
                                {
                                    var dropped = DequeueUser_NoLock();
                                    if (dropped.IsLifecycle)
                                    {
                                        MoveToLifecycleLane_NoLock(dropped);
                                    }
                                    else
                                    {
                                        droppedWorkItem = dropped.WorkItem;
                                        _droppedItems++;
                                    }
                                }

                                EnqueueUser_NoLock(workItem, lifecycle);
                                SignalSpaceWaiter_NoLock();
                                break;
                            }

                        case MainThreadBackpressurePolicy.Wait:
                        default:
                            if (lifecycle && (waitTimedOut || _spaceWaiters.Count >= _maxPendingWaiters))
                            {
                                EnqueueLifecycleBehindUserWork_NoLock(workItem);
                                return;
                            }

                            if (_spaceWaiters.Count >= _maxPendingWaiters)
                            {
                                _rejectedItems++;
                                throw new MainThreadDispatchRejectedException(
                                    MainThreadDispatchRejectionReason.WaiterLimitReached,
                                    "MainThreadDispatcher queue is full and waiter limit was reached.");
                            }

                            _waitedItems++;
                            waiter = _spaceWaiters.AddLast(new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously));
                            waitTimeout = _waitTimeout;
                            break;
                    }
                }

                if (droppedWorkItem != null)
                {
                    TryFailWorkItem(
                        droppedWorkItem,
                        new MainThreadDispatchRejectedException(
                            MainThreadDispatchRejectionReason.DroppedOldest,
                            "MainThreadDispatcher dropped oldest queued user work due to backpressure."));
                    return;
                }

                if (waiter == null)
                    return;

                try
                {
                    await WaitForQueueSpaceAsync(waiter, waitTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (MainThreadDispatchRejectedException) when (lifecycle)
                {
                    // The wait timed out: the next pass puts the lifecycle item behind the user work.
                    waitTimedOut = true;
                }
            }
        }

        public bool TryDequeue(out MainThreadDequeuedWorkItem dequeuedItem)
        {
            lock (_gate)
            {
                if (_controlQueue.Count > 0)
                {
                    var control = _controlQueue.Dequeue();
                    _dequeuedItems++;
                    dequeuedItem = new MainThreadDequeuedWorkItem(
                        control.WorkItem,
                        control.WorkKind,
                        control.EnqueueTimestamp);
                    return true;
                }

                // A lifecycle entry runs once the user items queued before it are gone (the user queue
                // cannot be empty while it waits; the second test only keeps it from being stranded).
                if (_lifecycleQueue.Count > 0 &&
                    (_lifecycleQueue.First.Value.Barrier <= _userRemoved || _userQueue.Count == 0))
                {
                    var lifecycle = _lifecycleQueue.First.Value.Entry;
                    _lifecycleQueue.RemoveFirst();
                    _dequeuedItems++;
                    dequeuedItem = new MainThreadDequeuedWorkItem(
                        lifecycle.WorkItem,
                        lifecycle.WorkKind,
                        lifecycle.EnqueueTimestamp);
                    return true;
                }

                if (_userQueue.Count > 0)
                {
                    var user = DequeueUser_NoLock();
                    _dequeuedItems++;
                    SignalSpaceWaiter_NoLock();

                    dequeuedItem = new MainThreadDequeuedWorkItem(
                        user.WorkItem,
                        user.WorkKind,
                        user.EnqueueTimestamp);
                    return true;
                }
            }

            dequeuedItem = default;
            return false;
        }

        public int DropUserWork(Exception exception, int maxDrop)
        {
            if (maxDrop < 1) throw new ArgumentOutOfRangeException(nameof(maxDrop));

            List<QueueEntry> dropped = null;

            lock (_gate)
            {
                var toDrop = Math.Min(maxDrop, _userQueue.Count);
                if (toDrop == 0)
                    return 0;

                dropped = new List<QueueEntry>(toDrop);

                for (var i = 0; i < toDrop; i++)
                {
                    var entry = DequeueUser_NoLock();
                    SignalSpaceWaiter_NoLock();
                    if (entry.IsLifecycle)
                    {
                        MoveToLifecycleLane_NoLock(entry);
                        continue;
                    }

                    dropped.Add(entry);
                    _droppedItems++;
                    _lowMemoryDroppedItems++;
                }
            }

            for (var i = 0; i < dropped.Count; i++)
            {
                TryFailWorkItem(dropped[i].WorkItem, exception);
            }

            return dropped.Count;
        }

        public void FailAll(Exception exception)
        {
            if (exception == null) throw new ArgumentNullException(nameof(exception));

            List<QueueEntry> pendingWork;
            List<TaskCompletionSource<bool>> waiters;

            lock (_gate)
            {
                _rejectNewWork = true;
                _rejectReason = exception.Message;

                pendingWork = new List<QueueEntry>(
                    _controlQueue.Count + _lifecycleQueue.Count + _userQueue.Count);
                while (_controlQueue.Count > 0)
                {
                    pendingWork.Add(_controlQueue.Dequeue());
                }

                while (_lifecycleQueue.Count > 0)
                {
                    pendingWork.Add(_lifecycleQueue.First.Value.Entry);
                    _lifecycleQueue.RemoveFirst();
                }

                while (_userQueue.Count > 0)
                {
                    pendingWork.Add(DequeueUser_NoLock());
                }

                waiters = new List<TaskCompletionSource<bool>>(_spaceWaiters.Count);
                foreach (var spaceWaiter in _spaceWaiters)
                {
                    waiters.Add(spaceWaiter);
                }

                _spaceWaiters.Clear();
            }

            for (var i = 0; i < pendingWork.Count; i++)
            {
                TryFailWorkItem(pendingWork[i].WorkItem, exception);
            }

            for (var i = 0; i < waiters.Count; i++)
            {
                waiters[i].TrySetException(exception);
            }
        }

        public MainThreadWorkQueueMetrics SnapshotMetrics()
        {
            lock (_gate)
            {
                return new MainThreadWorkQueueMetrics(
                    userQueueDepth: _userQueue.Count,
                    // Lifecycle work is isolated from user backpressure like control work.
                    controlQueueDepth: _controlQueue.Count + _lifecycleQueue.Count,
                    waiterDepth: _spaceWaiters.Count,
                    enqueuedItems: _enqueuedItems,
                    dequeuedItems: _dequeuedItems,
                    rejectedItems: _rejectedItems,
                    droppedItems: _droppedItems,
                    waitedItems: _waitedItems,
                    lowMemoryDroppedItems: _lowMemoryDroppedItems);
            }
        }

        private async Task WaitForQueueSpaceAsync(
            LinkedListNode<TaskCompletionSource<bool>> node,
            TimeSpan waitTimeout,
            CancellationToken cancellationToken)
        {
            var waiter = node.Value;
            CancellationTokenRegistration cancellationRegistration = default;
            CancellationTokenSource timeoutCts = null;

            if (cancellationToken.CanBeCanceled)
            {
                cancellationRegistration = cancellationToken.Register(() =>
                {
                    waiter.TrySetCanceled(cancellationToken);
                });
            }

            try
            {
                if (waitTimeout <= TimeSpan.Zero)
                {
                    await waiter.Task.ConfigureAwait(false);
                    return;
                }

                timeoutCts = new CancellationTokenSource();
                var timeoutTask = Task.Delay(waitTimeout, timeoutCts.Token);
                var completed = await Task.WhenAny(waiter.Task, timeoutTask).ConfigureAwait(false);
                if (!ReferenceEquals(completed, waiter.Task))
                {
                    var timeout = new TimeoutException(
                        $"Timed out waiting {waitTimeout.TotalMilliseconds:F0}ms for MainThreadDispatcher queue space.");
                    waiter.TrySetException(new MainThreadDispatchRejectedException(
                        MainThreadDispatchRejectionReason.WaitTimedOut,
                        timeout.Message,
                        timeout));
                }

                await waiter.Task.ConfigureAwait(false);
            }
            finally
            {
                cancellationRegistration.Dispose();

                // A signalled or canceled waiter stops its timeout timer instead of leaving it
                // pending for the rest of WaitTimeout (#973).
                if (timeoutCts != null)
                {
                    timeoutCts.Cancel();
                    timeoutCts.Dispose();
                }

                // A waiter that timed out, was canceled or failed leaves the waiter list, so it no
                // longer counts against MaxPendingWaiters (#973). A signalled waiter was already
                // removed by SignalSpaceWaiter_NoLock, and FailAll clears the list.
                RemoveSpaceWaiter(node);
            }
        }

        private void RemoveSpaceWaiter(LinkedListNode<TaskCompletionSource<bool>> node)
        {
            lock (_gate)
            {
                if (ReferenceEquals(node.List, _spaceWaiters))
                    _spaceWaiters.Remove(node);
            }
        }

        private void EnqueueControl_NoLock(IMainThreadDispatchWorkItem workItem)
        {
            _controlQueue.Enqueue(new QueueEntry(
                workItem,
                MainThreadDispatcherWorkKind.Control,
                StopwatchTimestamp.Now,
                isLifecycle: false));
            _enqueuedItems++;
        }

        private void EnqueueUser_NoLock(IMainThreadDispatchWorkItem workItem, bool lifecycle)
        {
            _userQueue.Enqueue(new QueueEntry(
                workItem,
                MainThreadDispatcherWorkKind.User,
                StopwatchTimestamp.Now,
                lifecycle));
            _enqueuedItems++;
            _userEnqueued++;
        }

        private QueueEntry DequeueUser_NoLock()
        {
            _userRemoved++;
            return _userQueue.Dequeue();
        }

        // A lifecycle item the full user lane turned away waits behind every user item queued so far.
        private void EnqueueLifecycleBehindUserWork_NoLock(IMainThreadDispatchWorkItem workItem)
        {
            _lifecycleQueue.AddLast(new LifecycleEntry(
                new QueueEntry(workItem, MainThreadDispatcherWorkKind.User, StopwatchTimestamp.Now, isLifecycle: true),
                barrier: _userEnqueued));
            _enqueuedItems++;
        }

        // A lifecycle entry just evicted from the head of the user queue (DequeueUser_NoLock already
        // counted it, so it held user index _userRemoved - 1): every user item queued before it is gone,
        // so it runs ahead of the user items queued after it. It goes after the lane entries queued
        // before it (barrier < _userRemoved) and before those queued after it (barrier >= _userRemoved),
        // which keeps the lane in queue order (#1478). Already counted as enqueued.
        private void MoveToLifecycleLane_NoLock(QueueEntry entry)
        {
            var lifecycle = new LifecycleEntry(entry, barrier: _userRemoved);
            for (var node = _lifecycleQueue.First; node != null; node = node.Next)
            {
                if (node.Value.Barrier >= _userRemoved)
                {
                    _lifecycleQueue.AddBefore(node, lifecycle);
                    return;
                }
            }

            _lifecycleQueue.AddLast(lifecycle);
        }

        private void EnsureAcceptingWork_NoLock()
        {
            if (!_rejectNewWork)
                return;

            throw new InvalidOperationException(_rejectReason);
        }

        private void SignalSpaceWaiter_NoLock()
        {
            // Skips a waiter that already completed (timed out or canceled) but has not yet removed
            // its own node.
            while (_spaceWaiters.First != null)
            {
                var waiter = _spaceWaiters.First.Value;
                _spaceWaiters.RemoveFirst();
                if (waiter.TrySetResult(true))
                    return;
            }
        }

        private static void TryFailWorkItem(IMainThreadDispatchWorkItem workItem, Exception exception)
        {
            if (workItem == null)
                return;

            try
            {
                workItem.Fail(exception);
            }
            catch
            {
                // Intentionally ignored: queue failure paths should not throw.
            }
        }

        private readonly struct QueueEntry
        {
            public QueueEntry(
                IMainThreadDispatchWorkItem workItem,
                MainThreadDispatcherWorkKind workKind,
                long enqueueTimestamp,
                bool isLifecycle)
            {
                WorkItem = workItem;
                WorkKind = workKind;
                EnqueueTimestamp = enqueueTimestamp;
                IsLifecycle = isLifecycle;
            }

            public IMainThreadDispatchWorkItem WorkItem { get; }
            public MainThreadDispatcherWorkKind WorkKind { get; }
            public long EnqueueTimestamp { get; }
            public bool IsLifecycle { get; }
        }

        private readonly struct LifecycleEntry
        {
            public LifecycleEntry(QueueEntry entry, long barrier)
            {
                Entry = entry;
                Barrier = barrier;
            }

            public QueueEntry Entry { get; }

            // The user-queue removal count at which every user item queued before this entry is gone.
            public long Barrier { get; }
        }

        private static class StopwatchTimestamp
        {
            public static long Now => System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }
}
