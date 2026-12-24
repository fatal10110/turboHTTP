using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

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
        /// Wait for queue capacity until cancellation/timeout. Waiting work enters the queue in the order it was
        /// offered.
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
        /// <summary>
        /// Ordinary work, limited by the queue capacity, the backpressure policy and low-memory shedding.
        /// </summary>
        User = 0,

        /// <summary>
        /// Work that is never rejected or dropped for backpressure and runs before queued user work, for example the
        /// finalization of a decoded texture.
        /// </summary>
        Control = 1
    }

    /// <summary>
    /// Dispatcher runtime lifecycle state.
    /// </summary>
    public enum MainThreadDispatcherLifecycleState
    {
        /// <summary>
        /// No dispatcher object exists: before the first use, or after it was destroyed. The next use on the main
        /// thread creates it.
        /// </summary>
        Uninitialized = 0,

        /// <summary>The dispatcher object is being created on the main thread.</summary>
        Initializing = 1,

        /// <summary>The dispatcher runs queued work once per frame.</summary>
        Ready = 2,

        /// <summary>The application is quitting: queued work was canceled and new work is rejected.</summary>
        Disposing = 3,

        /// <summary>
        /// Editor only: Play Mode is exiting or the domain is reloading. Queued work was canceled and new work is
        /// rejected until the next Play session.
        /// </summary>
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

        /// <summary>Returns an independent copy of these settings.</summary>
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

        /// <summary>
        /// Checks the numeric limits; <see cref="WaitTimeout"/> and <see cref="BackpressurePolicy"/> are not
        /// checked. <see cref="MainThreadDispatcher.Configure"/> calls it on its own copy.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <see cref="UserQueueCapacity"/>, <see cref="MaxPendingWaiters"/>, <see cref="MaxItemsPerFrame"/> or
        /// <see cref="LowMemoryDropCount"/> is less than 1, or <see cref="MaxWorkTimeMs"/> is not greater than 0.
        /// </exception>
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
        /// <summary>
        /// Creates a snapshot from the given values.
        /// </summary>
        /// <param name="userQueueDepth">Value of <see cref="UserQueueDepth"/>.</param>
        /// <param name="controlQueueDepth">Value of <see cref="ControlQueueDepth"/>.</param>
        /// <param name="waiterDepth">Value of <see cref="WaiterDepth"/>.</param>
        /// <param name="enqueuedItems">Value of <see cref="EnqueuedItems"/>.</param>
        /// <param name="dequeuedItems">Value of <see cref="DequeuedItems"/>.</param>
        /// <param name="rejectedItems">Value of <see cref="RejectedItems"/>.</param>
        /// <param name="droppedItems">Value of <see cref="DroppedItems"/>.</param>
        /// <param name="waitedItems">Value of <see cref="WaitedItems"/>.</param>
        /// <param name="lowMemoryDroppedItems">Value of <see cref="LowMemoryDroppedItems"/>.</param>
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

        /// <summary>
        /// User items queued now, at most <see cref="MainThreadDispatcherSettings.UserQueueCapacity"/>.
        /// </summary>
        public int UserQueueDepth { get; }

        /// <summary>
        /// Items queued now outside the user queue: control work, and lifecycle callbacks a full user queue could
        /// not take.
        /// </summary>
        public int ControlQueueDepth { get; }

        /// <summary>
        /// Items waiting now for a free place under <see cref="MainThreadBackpressurePolicy.Wait"/>. They are not
        /// part of the queue depths.
        /// </summary>
        public int WaiterDepth { get; }

        /// <summary>
        /// <see cref="UserQueueDepth"/> plus <see cref="ControlQueueDepth"/>.
        /// </summary>
        public int TotalQueueDepth => UserQueueDepth + ControlQueueDepth;

        /// <summary>
        /// Items of both kinds accepted into the queue. Like every counter here it is cumulative and never reset
        /// while the domain is loaded, also not by a new Play session.
        /// </summary>
        public long EnqueuedItems { get; }

        /// <summary>Items of both kinds taken from the queue to run.</summary>
        public long DequeuedItems { get; }

        /// <summary>
        /// User items refused because the queue, or under <see cref="MainThreadBackpressurePolicy.Wait"/> the list of
        /// waiters, was full. A wait that timed out is not counted.
        /// </summary>
        public long RejectedItems { get; }

        /// <summary>
        /// Queued user items given up before they ran: evicted for newer work, cut by a lower capacity, or shed on
        /// low memory.
        /// </summary>
        public long DroppedItems { get; }

        /// <summary>
        /// User items that found the queue full and began to wait, whether or not they were admitted later.
        /// </summary>
        public long WaitedItems { get; }

        /// <summary>
        /// The part of <see cref="DroppedItems"/> shed on <c>Application.lowMemory</c>.
        /// </summary>
        public long LowMemoryDroppedItems { get; }
    }

    internal interface IMainThreadDispatchWorkItem
    {
        void Execute();
        void Fail(Exception exception);
    }

    /// <summary>
    /// The callback of a <see cref="PostedWorkItem"/>. Pass a cached delegate and hand the per-call values over in
    /// the three arguments, so posting allocates nothing. An exception it lets escape reaches whoever drains the queue.
    /// </summary>
    internal delegate void PostedWork(object owner, object callback, object state);

    /// <summary>Told why a <see cref="PostedWorkItem"/>'s callback will never run.</summary>
    internal delegate void PostedWorkFailed(object owner, object state, Exception exception);

    /// <summary>
    /// Reusable work item for fire-and-forget callbacks (#969): no completion source, closure or task per dispatch.
    /// Whoever rents one hands it to exactly one of <see cref="MainThreadWorkQueue.Post"/>, <see cref="Execute"/> and
    /// <see cref="Refuse"/> and does not touch it afterwards.
    /// </summary>
    /// <remarks>
    /// Exactly one of the two callbacks is called. The item goes back to the pool just before that call, once its
    /// values are read out, so a callback that posts again can reuse it, and nobody holds a result that a reuse
    /// could overwrite.
    /// </remarks>
    internal sealed class PostedWorkItem : IMainThreadDispatchWorkItem
    {
        // Bounds what is kept, not what can be queued: past it an item is allocated and later dropped. ObjectPool
        // scans the stored items on every return, so it stays small.
        private const int PoolCapacity = 128;

        internal static readonly ObjectPool<PostedWorkItem> Pool =
            new ObjectPool<PostedWorkItem>(() => new PostedWorkItem(), PoolCapacity);

        private static readonly WaitCallback RaiseQueuedFailure = item => ((PostedWorkItem)item).RaiseFailure();

        // Written by the renting thread before the item is queued and read by the one thread that claimed it; the
        // queue's lock and the thread pool order the two.
        private PostedWork _run;
        private PostedWorkFailed _fail;
        private object _owner;
        private object _callback;
        private object _state;
        private Exception _failure;

        // 1 from the rent until the item runs, fails or is refused: a second completion does nothing.
        private int _pending;

        private PostedWorkItem()
        {
        }

        public static PostedWorkItem Rent(
            PostedWork run,
            PostedWorkFailed fail,
            object owner,
            object callback,
            object state)
        {
            if (run == null) throw new ArgumentNullException(nameof(run));
            if (fail == null) throw new ArgumentNullException(nameof(fail));

            var item = Pool.Rent();
            item._run = run;
            item._fail = fail;
            item._owner = owner;
            item._callback = callback;
            item._state = state;
            Volatile.Write(ref item._pending, 1);
            return item;
        }

        public void Execute()
        {
            if (Interlocked.Exchange(ref _pending, 0) == 0)
                return;

            var run = _run;
            var owner = _owner;
            var callback = _callback;
            var state = _state;
            Release();

            run(owner, callback, state);
        }

        /// <summary>
        /// The queue gives up an item it had accepted (evicted, shed or shut down). The callback runs on the thread
        /// pool: the caller may hold the dispatcher's lifecycle lock, and a callback that queues more work into a
        /// full DropOldest queue would otherwise evict the next item inside this call, one stack level per item.
        /// </summary>
        public void Fail(Exception exception)
        {
            if (Interlocked.Exchange(ref _pending, 0) == 0)
                return;

            _failure = exception;
            ThreadPool.UnsafeQueueUserWorkItem(RaiseQueuedFailure, this);
        }

        /// <summary>The item was never queued: the callback runs before this returns.</summary>
        internal void Refuse(Exception exception)
        {
            if (Interlocked.Exchange(ref _pending, 0) == 0)
                return;

            _failure = exception;
            RaiseFailure();
        }

        private void RaiseFailure()
        {
            var fail = _fail;
            var owner = _owner;
            var state = _state;
            var failure = _failure;
            Release();

            try
            {
                fail(owner, state, failure);
            }
            catch
            {
                // Intentionally ignored, as in TryFailWorkItem: escaping a thread-pool callback ends the process.
            }
        }

        private void Release()
        {
            _run = null;
            _fail = null;
            _owner = null;
            _callback = null;
            _state = null;
            _failure = null;
            Pool.Return(this);
        }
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

        /// <summary>
        /// Queues <paramref name="workItem"/>. User work is subject to the backpressure policy; with
        /// <paramref name="lifecycle"/> set it is never turned away: where the policy would reject it
        /// (Reject, Wait with the waiter limit reached or the wait timed out) it takes the lifecycle lane
        /// behind every user item queued so far, and where DropOldest, a resize or low-memory shedding
        /// would evict it, it moves to the lifecycle lane ahead of the user items queued after it (#1478).
        /// Throws only when the queue did not take the item: a cancellation that arrives once a slot was
        /// granted does not take the item back.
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

            if (!TryEnqueueUser(workItem, lifecycle, out var waiter, out var waitTimeout))
                await WaitForAdmissionAsync(waiter, waitTimeout, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Queues fire-and-forget user work without a task (#969). The queue owns <paramref name="workItem"/> from
        /// here on: it runs in queue order, or its failure callback gets the exception that
        /// <see cref="EnqueueAsync"/> would have thrown or handed to <see cref="IMainThreadDispatchWorkItem.Fail"/>.
        /// Allocates nothing, except where the policy refuses, evicts or, under Wait, makes the item wait for space.
        /// </summary>
        public void Post(PostedWorkItem workItem)
        {
            if (workItem == null) throw new ArgumentNullException(nameof(workItem));

            LinkedListNode<SpaceWaiter> waiter;
            TimeSpan waitTimeout;
            try
            {
                if (TryEnqueueUser(workItem, lifecycle: false, out waiter, out waitTimeout))
                    return;
            }
            catch (Exception ex)
            {
                workItem.Refuse(ex);
                return;
            }

            // Owned by the waiter list, which MaxPendingWaiters bounds: a free slot, the wait timeout or FailAll
            // ends the wait, and every outcome reaches the item, so the task never faults.
            _ = RefuseUnlessAdmittedAsync(workItem, waiter, waitTimeout);
        }

        private async Task RefuseUnlessAdmittedAsync(
            PostedWorkItem workItem,
            LinkedListNode<SpaceWaiter> waiter,
            TimeSpan waitTimeout)
        {
            try
            {
                await WaitForAdmissionAsync(waiter, waitTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Thrown only when the queue never took the item. Once it did, the item may have run and be
                // back in the pool, so nothing here may touch it.
                workItem.Refuse(ex);
            }
        }

        // Offers user work to the queue: true when the queue took the item, false when it waits for space and the
        // caller has to await waiter. Throws when the item is turned away.
        private bool TryEnqueueUser(
            IMainThreadDispatchWorkItem workItem,
            bool lifecycle,
            out LinkedListNode<SpaceWaiter> waiter,
            out TimeSpan waitTimeout)
        {
            waiter = null;
            waitTimeout = TimeSpan.Zero;
            IMainThreadDispatchWorkItem droppedWorkItem = null;
            List<IMainThreadDispatchWorkItem> droppedForWaiters = null;

            lock (_gate)
            {
                EnsureAcceptingWork_NoLock();

                // A free slot means nobody waits (see _spaceWaiters), so this passes no older item.
                if (_userQueue.Count < _userQueueCapacity)
                {
                    EnqueueUser_NoLock(workItem, lifecycle);
                    return true;
                }

                switch (_backpressurePolicy)
                {
                    case MainThreadBackpressurePolicy.Reject:
                        if (lifecycle)
                        {
                            EnqueueLifecycleBehindUserWork_NoLock(workItem);
                            return true;
                        }

                        _rejectedItems++;
                        throw new MainThreadDispatchRejectedException(
                            MainThreadDispatchRejectionReason.QueueFull,
                            "MainThreadDispatcher queue is full and rejected new user work.");

                    case MainThreadBackpressurePolicy.DropOldest:
                        // Only a change from Wait leaves waiters here. They were offered before this item, so
                        // each enters first and evicts in its turn.
                        while (_spaceWaiters.Count > 0)
                        {
                            var droppedForWaiter = EvictOldestUser_NoLock();
                            if (droppedForWaiter != null)
                            {
                                droppedForWaiters ??= new List<IMainThreadDispatchWorkItem>();
                                droppedForWaiters.Add(droppedForWaiter);
                            }

                            AdmitSpaceWaiters_NoLock();
                        }

                        droppedWorkItem = EvictOldestUser_NoLock();
                        EnqueueUser_NoLock(workItem, lifecycle);
                        break;

                    case MainThreadBackpressurePolicy.Wait:
                    default:
                        if (lifecycle && _spaceWaiters.Count >= _maxPendingWaiters)
                        {
                            EnqueueLifecycleBehindUserWork_NoLock(workItem);
                            return true;
                        }

                        if (_spaceWaiters.Count >= _maxPendingWaiters)
                        {
                            _rejectedItems++;
                            throw new MainThreadDispatchRejectedException(
                                MainThreadDispatchRejectionReason.WaiterLimitReached,
                                "MainThreadDispatcher queue is full and waiter limit was reached.");
                        }

                        _waitedItems++;
                        waiter = _spaceWaiters.AddLast(new SpaceWaiter(workItem, lifecycle));
                        waitTimeout = _waitTimeout;
                        return false;
                }
            }

            if (droppedForWaiters != null)
            {
                for (var i = 0; i < droppedForWaiters.Count; i++)
                    FailDroppedOldest(droppedForWaiters[i]);
            }

            if (droppedWorkItem != null)
                FailDroppedOldest(droppedWorkItem);

            return true;
        }

        private static void FailDroppedOldest(IMainThreadDispatchWorkItem workItem)
        {
            TryFailWorkItem(
                workItem,
                new MainThreadDispatchRejectedException(
                    MainThreadDispatchRejectionReason.DroppedOldest,
                    "MainThreadDispatcher dropped oldest queued user work due to backpressure."));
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

        // Completes once the queue took the waiter's item. Throws only when it did not and never will, so the
        // caller still owns the item then.
        private async Task WaitForAdmissionAsync(
            LinkedListNode<SpaceWaiter> node,
            TimeSpan waitTimeout,
            CancellationToken cancellationToken)
        {
            var waiter = node.Value;
            CancellationTokenRegistration cancellationRegistration = default;
            CancellationTokenSource timeoutCts = null;

            try
            {
                try
                {
                    if (cancellationToken.CanBeCanceled)
                    {
                        cancellationRegistration = cancellationToken.Register(() =>
                        {
                            if (TryRemoveSpaceWaiter(node))
                                waiter.TrySetCanceled(cancellationToken);
                        });
                    }

                    if (waitTimeout > TimeSpan.Zero)
                    {
                        timeoutCts = new CancellationTokenSource();
                        var timeoutTask = Task.Delay(waitTimeout, timeoutCts.Token);
                        var completed = await Task.WhenAny(waiter.Task, timeoutTask).ConfigureAwait(false);
                        if (!ReferenceEquals(completed, waiter.Task))
                            TimeOutSpaceWaiter(node, waitTimeout);
                    }
                }
                catch (Exception ex)
                {
                    // The timer or the registration could not be set up (a WaitTimeout past Task.Delay's limit).
                    // The item may have been admitted meanwhile; then the wait succeeded.
                    if (TryRemoveSpaceWaiter(node))
                        waiter.TrySetException(ex);
                }

                await waiter.Task.ConfigureAwait(false);
            }
            finally
            {
                cancellationRegistration.Dispose();

                // An admitted or canceled waiter stops its timeout timer instead of leaving it
                // pending for the rest of WaitTimeout (#973).
                if (timeoutCts != null)
                {
                    timeoutCts.Cancel();
                    timeoutCts.Dispose();
                }
            }
        }

        // Ends a wait that ran out of time, unless it already ended. A lifecycle item is not turned away: it goes
        // behind the user work queued so far, in the lock that ends its wait, so nothing offered later passes it.
        private void TimeOutSpaceWaiter(LinkedListNode<SpaceWaiter> node, TimeSpan waitTimeout)
        {
            var waiter = node.Value;
            lock (_gate)
            {
                if (!TryRemoveSpaceWaiter_NoLock(node))
                    return;

                if (waiter.IsLifecycle)
                {
                    if (_rejectNewWork)
                    {
                        waiter.TrySetException(new InvalidOperationException(_rejectReason));
                        return;
                    }

                    EnqueueLifecycleBehindUserWork_NoLock(waiter.WorkItem);
                    waiter.TrySetResult(true);
                    return;
                }
            }

            var timeout = new TimeoutException(
                $"Timed out waiting {waitTimeout.TotalMilliseconds:F0}ms for MainThreadDispatcher queue space.");
            waiter.TrySetException(new MainThreadDispatchRejectedException(
                MainThreadDispatchRejectionReason.WaitTimedOut,
                timeout.Message,
                timeout));
        }

        private bool TryRemoveSpaceWaiter(LinkedListNode<SpaceWaiter> node)
        {
            lock (_gate)
            {
                return TryRemoveSpaceWaiter_NoLock(node);
            }
        }

        // True for the one caller that ends this wait; false when it was admitted, ended or failed before.
        private bool TryRemoveSpaceWaiter_NoLock(LinkedListNode<SpaceWaiter> node)
        {
            if (!ReferenceEquals(node.List, _spaceWaiters))
                return false;

            _spaceWaiters.Remove(node);
            return true;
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

        // Makes room under DropOldest: the evicted item to fail outside the lock, or null when it was lifecycle
        // work, which moves to its own lane instead.
        private IMainThreadDispatchWorkItem EvictOldestUser_NoLock()
        {
            var evicted = DequeueUser_NoLock();
            if (evicted.IsLifecycle)
            {
                MoveToLifecycleLane_NoLock(evicted);
                return null;
            }

            _droppedItems++;
            return evicted.WorkItem;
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

        // Moves waiting items into the free slots, oldest first. Called in the lock that freed them, so no newer
        // work can take a slot in between (#1802). Continuations run on the thread pool, never under the lock.
        private void AdmitSpaceWaiters_NoLock()
        {
            while (_spaceWaiters.Count > 0 && _userQueue.Count < _userQueueCapacity)
            {
                var waiter = _spaceWaiters.First.Value;
                _spaceWaiters.RemoveFirst();

                // Waiting work was not accepted yet, so a closed queue turns it away like new work.
                if (_rejectNewWork)
                {
                    waiter.TrySetException(new InvalidOperationException(_rejectReason));
                    continue;
                }

                EnqueueUser_NoLock(waiter.WorkItem, waiter.IsLifecycle);
                waiter.TrySetResult(true);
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

        /// <summary>
        /// User work waiting for a slot. The task completes when the queue takes the item and fails or is
        /// canceled when it never will.
        /// </summary>
        private sealed class SpaceWaiter : TaskCompletionSource<bool>
        {
            public SpaceWaiter(IMainThreadDispatchWorkItem workItem, bool isLifecycle)
                : base(TaskCreationOptions.RunContinuationsAsynchronously)
            {
                WorkItem = workItem;
                IsLifecycle = isLifecycle;
            }

            public IMainThreadDispatchWorkItem WorkItem { get; }
            public bool IsLifecycle { get; }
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
