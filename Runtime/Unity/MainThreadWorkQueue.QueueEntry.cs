namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
    {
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
    }
}
