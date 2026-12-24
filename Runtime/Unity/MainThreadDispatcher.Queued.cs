using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity
{
    public sealed partial class MainThreadDispatcher
    {
        private static Task ExecuteQueuedAsync(
            Action action,
            CancellationToken cancellationToken,
            MainThreadDispatcherWorkKind workKind,
            bool lifecycle = false)
        {
            return RunQueuedAsync(new DispatchWorkItem<bool>(action), cancellationToken, workKind, lifecycle);
        }

        private static Task<T> ExecuteQueuedAsync<T>(
            Func<T> func,
            Action<T> releaseAbandoned,
            CancellationToken cancellationToken,
            MainThreadDispatcherWorkKind workKind)
        {
            return RunQueuedAsync(
                new DispatchWorkItem<T>(func, releaseAbandoned), cancellationToken, workKind, lifecycle: false);
        }

        // The one queued execution, for both forms (#1851).
        private static async Task<T> RunQueuedAsync<T>(
            DispatchWorkItem<T> workItem,
            CancellationToken cancellationToken,
            MainThreadDispatcherWorkKind workKind,
            bool lifecycle)
        {
            // Here, not in the callers: registering on a disposed token source can throw, and that faults the
            // task instead of throwing at the caller (#968).
            workItem.LinkCancellation(cancellationToken);

            try
            {
                await WorkQueue.EnqueueAsync(workItem, workKind, cancellationToken, lifecycle).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                workItem.Cancel();
            }
            catch (Exception ex)
            {
                workItem.Fail(ex);
            }

            return await workItem.Task.ConfigureAwait(false);
        }
    }
}
