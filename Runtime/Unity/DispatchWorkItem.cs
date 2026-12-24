using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// One queued dispatch and its task, for an <see cref="Action"/> and a <see cref="Func{TResult}"/> alike (#1851).
    /// It holds the work and what ends the task in its own fields, so a dispatch needs neither a closure nor an
    /// adapter delegate. The queue hands it to one caller, once: <see cref="Execute"/> on the main thread, or
    /// <see cref="Fail"/>. The caller's cancellation can end the task at any time before that.
    /// </summary>
    internal sealed class DispatchWorkItem<T> : IMainThreadDispatchWorkItem
    {
        private readonly TaskCompletionSource<T> _completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // Exactly one of the two is set.
        private readonly Action _action;
        private readonly Func<T> _func;
        private readonly Action<T> _releaseAbandoned;

        // Written before the item is offered to the queue, whose lock publishes them.
        private CancellationToken _cancellationToken;
        private CancellationTokenRegistration _cancellationRegistration;

        /// <summary>Work without a result; the task's result is the default value.</summary>
        public DispatchWorkItem(Action action)
        {
            _action = action ?? throw new ArgumentNullException(nameof(action));
        }

        /// <summary>
        /// Work with a result. <paramref name="releaseAbandoned"/> (optional) gets a result nobody can receive
        /// because cancellation won while <paramref name="func"/> ran (#94).
        /// </summary>
        public DispatchWorkItem(Func<T> func, Action<T> releaseAbandoned)
        {
            _func = func ?? throw new ArgumentNullException(nameof(func));
            _releaseAbandoned = releaseAbandoned;
        }

        public Task<T> Task => _completion.Task;

        /// <summary>Lets the caller's token end the task. Call once, before the item is offered to the queue.</summary>
        public void LinkCancellation(CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            if (cancellationToken.CanBeCanceled)
            {
                _cancellationRegistration = cancellationToken.Register(
                    static state => ((DispatchWorkItem<T>)state).TrySetCanceled(), this);
            }
        }

        public void Execute()
        {
            if (_completion.Task.IsCompleted)
            {
                _cancellationRegistration.Dispose();
                return;
            }

            T result;
            try
            {
                result = Invoke();
            }
            catch (Exception ex)
            {
                _cancellationRegistration.Dispose();
                _completion.TrySetException(ex);
                return;
            }

            _cancellationRegistration.Dispose();
            if (!_completion.TrySetResult(result))
                ReleaseAbandonedResult(result);
        }

        public void Fail(Exception exception)
        {
            _cancellationRegistration.Dispose();
            if (exception is OperationCanceledException oce)
                _completion.TrySetCanceled(oce.CancellationToken);
            else
                _completion.TrySetException(exception);
        }

        /// <summary>Ends an item the queue did not take as canceled by the caller's token.</summary>
        public void Cancel()
        {
            _cancellationRegistration.Dispose();
            TrySetCanceled();
        }

        private void TrySetCanceled()
        {
            _completion.TrySetCanceled(_cancellationToken);
        }

        private T Invoke()
        {
            if (_func != null)
                return _func();

            _action();
            return default;
        }

        private void ReleaseAbandonedResult(T result)
        {
            if (_releaseAbandoned == null)
                return;

            try
            {
                _releaseAbandoned(result);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[TurboHTTP] Releasing an abandoned main-thread result failed: " + ex.Message);
            }
        }
    }
}
