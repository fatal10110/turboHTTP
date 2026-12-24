using System;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Reusable work item for fire-and-forget callbacks (#969): no completion source, closure or task per dispatch.
    /// Whoever rents one hands it to exactly one of <see cref="MainThreadWorkQueue.Post"/>, <see cref="Execute"/> and
    /// <see cref="Refuse"/> and does not touch it afterwards.
    /// </summary>
    /// <remarks>
    /// Exactly one of the two callbacks is called. The item goes back to the pool just before that call, once its
    /// values are read out, so a callback that posts again can reuse it, and nobody holds a result that a reuse
    /// could overwrite.
    /// </remarks>
    internal sealed class PostedWorkItem : IMainThreadDispatchWorkItem
    {
        // Bounds what is kept, not what can be queued: past it an item is allocated and later dropped. ObjectPool
        // scans the stored items on every return, so it stays small.
        private const int PoolCapacity = 128;

        internal static readonly ObjectPool<PostedWorkItem> Pool =
            new ObjectPool<PostedWorkItem>(() => new PostedWorkItem(), PoolCapacity);

        private static readonly WaitCallback RaiseQueuedFailure = item => ((PostedWorkItem)item).RaiseFailure();

        // Written by the renting thread before the item is queued and read by the one thread that claimed it; the
        // queue's lock and the thread pool order the two.
        private PostedWork _run;
        private PostedWorkFailed _fail;
        private object _owner;
        private object _callback;
        private object _state;
        private Exception _failure;

        // 1 from the rent until the item runs, fails or is refused: a second completion does nothing.
        private int _pending;

        private PostedWorkItem()
        {
        }

        public static PostedWorkItem Rent(
            PostedWork run,
            PostedWorkFailed fail,
            object owner,
            object callback,
            object state)
        {
            if (run == null) throw new ArgumentNullException(nameof(run));
            if (fail == null) throw new ArgumentNullException(nameof(fail));

            var item = Pool.Rent();
            item._run = run;
            item._fail = fail;
            item._owner = owner;
            item._callback = callback;
            item._state = state;
            Volatile.Write(ref item._pending, 1);
            return item;
        }

        public void Execute()
        {
            if (Interlocked.Exchange(ref _pending, 0) == 0)
                return;

            var run = _run;
            var owner = _owner;
            var callback = _callback;
            var state = _state;
            Release();

            run(owner, callback, state);
        }

        /// <summary>
        /// The queue gives up an item it had accepted (evicted, shed or shut down). The callback runs on the thread
        /// pool: the caller may hold the dispatcher's lifecycle lock, and a callback that queues more work into a
        /// full DropOldest queue would otherwise evict the next item inside this call, one stack level per item.
        /// </summary>
        public void Fail(Exception exception)
        {
            if (Interlocked.Exchange(ref _pending, 0) == 0)
                return;

            _failure = exception;
            ThreadPool.UnsafeQueueUserWorkItem(RaiseQueuedFailure, this);
        }

        /// <summary>The item was never queued: the callback runs before this returns.</summary>
        internal void Refuse(Exception exception)
        {
            if (Interlocked.Exchange(ref _pending, 0) == 0)
                return;

            _failure = exception;
            RaiseFailure();
        }

        private void RaiseFailure()
        {
            var fail = _fail;
            var owner = _owner;
            var state = _state;
            var failure = _failure;
            Release();

            try
            {
                fail(owner, state, failure);
            }
            catch
            {
                // Intentionally ignored, as in TryFailWorkItem: escaping a thread-pool callback ends the process.
            }
        }

        private void Release()
        {
            _run = null;
            _fail = null;
            _owner = null;
            _callback = null;
            _state = null;
            _failure = null;
            Pool.Return(this);
        }
    }
}
