using System;
using System.Collections.Generic;

namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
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
        // User work waiting for user-queue space under the Wait policy, oldest first. Owned by _gate. Whoever
        // removes a node decides how that wait ends, so each ends once: the lock that frees a slot admits the
        // oldest item (#1802), a timeout or cancellation removes its own node (#973), and FailAll clears the
        // list. So while a waiter is listed the user queue is full, and no newer work can pass it; Count is
        // the number of live waiters that MaxPendingWaiters bounds.
        private readonly LinkedList<SpaceWaiter> _spaceWaiters = new LinkedList<SpaceWaiter>();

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
                        if (entry.IsLifecycle)
                        {
                            MoveToLifecycleLane_NoLock(entry);
                            continue;
                        }

                        dropped.Add(entry);
                        _droppedItems++;
                    }
                }

                // A larger capacity frees slots.
                AdmitSpaceWaiters_NoLock();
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
                    AdmitSpaceWaiters_NoLock();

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
                    if (entry.IsLifecycle)
                    {
                        MoveToLifecycleLane_NoLock(entry);
                        continue;
                    }

                    dropped.Add(entry);
                    _droppedItems++;
                    _lowMemoryDroppedItems++;
                }

                AdmitSpaceWaiters_NoLock();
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
            List<SpaceWaiter> waiters;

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

                waiters = new List<SpaceWaiter>(_spaceWaiters.Count);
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
    }
}
