namespace TurboHTTP.Unity
{
    /// <summary>
    /// Snapshot metrics for the dispatcher runtime.
    /// </summary>
    public readonly struct MainThreadDispatcherMetrics
    {
        /// <summary>
        /// Creates a snapshot from the given values.
        /// </summary>
        /// <param name="lifecycleState">Value of <see cref="LifecycleState"/>.</param>
        /// <param name="mainThreadManagedId">Value of <see cref="MainThreadManagedId"/>.</param>
        /// <param name="hasUnitySynchronizationContext">Value of <see cref="HasUnitySynchronizationContext"/>.</param>
        /// <param name="executedUserItems">Value of <see cref="ExecutedUserItems"/>.</param>
        /// <param name="executedControlItems">Value of <see cref="ExecutedControlItems"/>.</param>
        /// <param name="dispatchExceptions">Value of <see cref="DispatchExceptions"/>.</param>
        /// <param name="averageQueueLatencyMs">Value of <see cref="AverageQueueLatencyMs"/>.</param>
        /// <param name="queue">Value of <see cref="Queue"/>.</param>
        public MainThreadDispatcherMetrics(
            MainThreadDispatcherLifecycleState lifecycleState,
            int mainThreadManagedId,
            bool hasUnitySynchronizationContext,
            long executedUserItems,
            long executedControlItems,
            long dispatchExceptions,
            double averageQueueLatencyMs,
            MainThreadWorkQueueMetrics queue)
        {
            LifecycleState = lifecycleState;
            MainThreadManagedId = mainThreadManagedId;
            HasUnitySynchronizationContext = hasUnitySynchronizationContext;
            ExecutedUserItems = executedUserItems;
            ExecutedControlItems = executedControlItems;
            DispatchExceptions = dispatchExceptions;
            AverageQueueLatencyMs = averageQueueLatencyMs;
            Queue = queue;
        }

        /// <summary>Lifecycle state when the snapshot was taken.</summary>
        public MainThreadDispatcherLifecycleState LifecycleState { get; }

        /// <summary>
        /// <c>Thread.ManagedThreadId</c> of the Unity main thread, or 0 while it is not known.
        /// </summary>
        public int MainThreadManagedId { get; }

        /// <summary>
        /// Whether a synchronization context of the Unity main thread was recorded.
        /// </summary>
        public bool HasUnitySynchronizationContext { get; }

        /// <summary>
        /// Queued user items run since the session started. Work that ran inline on the main thread is not
        /// counted.
        /// </summary>
        public long ExecutedUserItems { get; }

        /// <summary>
        /// Queued control items run since the session started. Work that ran inline on the main thread is not
        /// counted.
        /// </summary>
        public long ExecutedControlItems { get; }

        /// <summary>
        /// Exceptions that escaped a queued item into the dispatcher's frame loop since the session started; each
        /// one is logged. An exception thrown by an <c>Enqueue</c> callback is only logged, and one thrown by
        /// <c>ExecuteAsync</c> work goes to its task; neither is counted here.
        /// </summary>
        public long DispatchExceptions { get; }

        /// <summary>
        /// Average time in milliseconds a run item spent queued, over the session; 0 before the first one.
        /// </summary>
        public double AverageQueueLatencyMs { get; }

        /// <summary>
        /// Depths and counters of the work queue. Taken just before the other values, so the two sets can differ by
        /// the items that ran in between.
        /// </summary>
        public MainThreadWorkQueueMetrics Queue { get; }
    }
}
