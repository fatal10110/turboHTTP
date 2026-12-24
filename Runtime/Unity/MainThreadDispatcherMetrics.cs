namespace TurboHTTP.Unity
{
    /// <summary>
    /// Snapshot metrics for the dispatcher runtime.
    /// </summary>
    public readonly struct MainThreadDispatcherMetrics
    {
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

        public MainThreadDispatcherLifecycleState LifecycleState { get; }
        public int MainThreadManagedId { get; }
        public bool HasUnitySynchronizationContext { get; }
        public long ExecutedUserItems { get; }
        public long ExecutedControlItems { get; }
        public long DispatchExceptions { get; }
        public double AverageQueueLatencyMs { get; }
        public MainThreadWorkQueueMetrics Queue { get; }
    }
}
