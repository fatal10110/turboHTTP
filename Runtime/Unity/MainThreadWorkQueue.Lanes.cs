namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
    {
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
    }
}
