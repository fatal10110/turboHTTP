using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
    {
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

        private void EnsureAcceptingWork_NoLock()
        {
            if (!_rejectNewWork)
                return;

            throw new InvalidOperationException(_rejectReason);
        }
    }
}
