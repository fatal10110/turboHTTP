using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace TurboHTTP.Transport.Http2
{
    internal abstract class ValueTaskSourceCoreWrapper<T> : IValueTaskSource<T>
    {
        private ManualResetValueTaskSourceCore<T> _core;

        protected ValueTaskSourceCoreWrapper()
        {
            _core = new ManualResetValueTaskSourceCore<T>
            {
                RunContinuationsAsynchronously = true
            };
        }

        protected void PrepareCoreForUse() => _core.Reset();

        public ValueTask<T> CreateValueTask() => new ValueTask<T>(this, _core.Version);

        public void SetResult(T result) => _core.SetResult(result);

        public void SetException(Exception exception)
        {
            if (exception == null) throw new ArgumentNullException(nameof(exception));
            _core.SetException(exception);
        }

        public void SetCanceled(CancellationToken cancellationToken = default) =>
            _core.SetException(new OperationCanceledException(cancellationToken));

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object> continuation,
            object state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        public virtual T GetResult(short token)
        {
            return _core.GetResult(token);
        }
    }

    internal sealed class ResettableValueTaskSource<T> : ValueTaskSourceCoreWrapper<T>
    {
        public void PrepareForUse() => PrepareCoreForUse();
    }
}
