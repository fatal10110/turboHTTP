using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
    {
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
    }
}
