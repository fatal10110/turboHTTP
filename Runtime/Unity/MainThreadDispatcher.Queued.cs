using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace TurboHTTP.Unity
{
    public sealed partial class MainThreadDispatcher
    {
        private static async Task ExecuteQueuedAsync(
            Action action,
            CancellationToken cancellationToken,
            MainThreadDispatcherWorkKind workKind,
            bool lifecycle = false)
        {
            var tcs = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var cancellationRegistration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken))
                : default;

            var workItem = new DispatchWorkItem(
                execute: () =>
                {
                    if (tcs.Task.IsCompleted)
                    {
                        cancellationRegistration.Dispose();
                        return;
                    }

                    try
                    {
                        action();
                        tcs.TrySetResult(true);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                    finally
                    {
                        cancellationRegistration.Dispose();
                    }
                },
                fail: exception =>
                {
                    cancellationRegistration.Dispose();
                    if (exception is OperationCanceledException oce)
                    {
                        tcs.TrySetCanceled(oce.CancellationToken);
                    }
                    else
                    {
                        tcs.TrySetException(exception);
                    }
                });

            try
            {
                await WorkQueue.EnqueueAsync(workItem, workKind, cancellationToken, lifecycle).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationRegistration.Dispose();
                tcs.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                cancellationRegistration.Dispose();
                tcs.TrySetException(ex);
            }

            await tcs.Task.ConfigureAwait(false);
        }

        private static async Task<T> ExecuteQueuedAsync<T>(
            Func<T> func,
            Action<T> releaseAbandoned,
            CancellationToken cancellationToken,
            MainThreadDispatcherWorkKind workKind)
        {
            var tcs = new TaskCompletionSource<T>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var cancellationRegistration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken))
                : default;

            var workItem = new DispatchWorkItem(
                execute: () =>
                {
                    if (tcs.Task.IsCompleted)
                    {
                        cancellationRegistration.Dispose();
                        return;
                    }

                    T result;
                    try
                    {
                        result = func();
                    }
                    catch (Exception ex)
                    {
                        cancellationRegistration.Dispose();
                        tcs.TrySetException(ex);
                        return;
                    }

                    cancellationRegistration.Dispose();
                    if (!tcs.TrySetResult(result))
                        ReleaseAbandonedResult(releaseAbandoned, result);
                },
                fail: exception =>
                {
                    cancellationRegistration.Dispose();
                    if (exception is OperationCanceledException oce)
                    {
                        tcs.TrySetCanceled(oce.CancellationToken);
                    }
                    else
                    {
                        tcs.TrySetException(exception);
                    }
                });

            try
            {
                await WorkQueue.EnqueueAsync(workItem, workKind, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationRegistration.Dispose();
                tcs.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                cancellationRegistration.Dispose();
                tcs.TrySetException(ex);
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        private static void ReleaseAbandonedResult<T>(Action<T> releaseAbandoned, T result)
        {
            if (releaseAbandoned == null)
                return;

            try
            {
                releaseAbandoned(result);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[TurboHTTP] Releasing an abandoned main-thread result failed: " + ex.Message);
            }
        }
    }
}
