namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
    {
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
    }
}
