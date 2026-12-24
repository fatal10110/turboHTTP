namespace TurboHTTP.Unity
{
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
}
