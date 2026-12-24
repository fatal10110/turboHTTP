namespace TurboHTTP.Unity
{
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
}
