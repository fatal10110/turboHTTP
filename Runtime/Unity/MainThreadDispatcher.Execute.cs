#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace TurboHTTP.Unity
{
    public sealed partial class MainThreadDispatcher
    {
        /// <summary>
        /// Enqueues fire-and-forget work on the main thread.
        /// </summary>
        /// <remarks>
        /// The work always takes the user queue and never runs inline, also when called from the main
        /// thread and whatever <see cref="MainThreadDispatcherSettings.AllowInlineExecutionOnMainThread"/>
        /// says, so it runs on a later dispatch. Lifecycle states never throw: after application quit,
        /// Play Mode exit or domain reload began the work is dropped, as the work still queued then is;
        /// other dispatch failures (queue full, a worker thread's call before the first scene loads) and an
        /// exception thrown by <paramref name="action"/> are logged. In the Editor outside Play Mode nothing
        /// drains the dispatcher's queue, so a main-thread call there runs the work on a later editor tick
        /// (<c>EditorApplication.delayCall</c>) instead, still never inline.
        /// </remarks>
        /// <param name="action">Work to run on the main thread.</param>
        /// <exception cref="ArgumentNullException"><paramref name="action"/> is null.</exception>
        public static void Enqueue(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

#if UNITY_EDITOR
            // Edit mode: the queue drains only from the Play Mode PlayerLoop hook and Update, so work queued
            // here would wait unseen until the next reload cancels it. IsMainThread first: isPlaying is a
            // main-thread API.
            if (IsMainThread() && !IsPlaying())
            {
                DeferLoggedToEditorTick(action);
                return;
            }
#endif

            var failure = TryEnsureInitialized() ?? GetUnavailableException();
            if (failure != null)
            {
                if (!IsTerminal(State))
                    Debug.LogException(failure);
                return;
            }

            WorkQueue.Post(PostedWorkItem.Rent(RunLogged, LogNotRun, owner: null, callback: action, state: null));
        }

        private static readonly PostedWork RunLogged = (_, action, __) => RunAndLog((Action)action);

        // Work canceled by a shutdown is dropped without a log, like work enqueued after it.
        private static readonly PostedWorkFailed LogNotRun = (_, __, exception) =>
        {
            if (!(exception is OperationCanceledException))
                Debug.LogException(exception);
        };

        private static void RunAndLog(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

#if UNITY_EDITOR
        // Test seam for edit-mode Enqueue: replaces EditorApplication.delayCall when set.
        internal static Action<Action> EditModeDeferOverride;

        private static void DeferLoggedToEditorTick(Action action)
        {
            Action work = () => RunAndLog(action);
            var defer = Volatile.Read(ref EditModeDeferOverride);
            if (defer != null)
            {
                defer(work);
                return;
            }

            EditorApplication.delayCall += () => work();
        }
#endif

        /// <summary>
        /// Executes user-plane work on the main thread and returns a completion task.
        /// </summary>
        /// <remarks>
        /// Throws only for argument errors. Every other failure, including a lifecycle state that rejects
        /// work (a worker thread's call before the first scene loads, application quit, Play Mode exit, domain
        /// reload), a full queue and an exception thrown by <paramref name="action"/>, faults the returned task.
        /// The same holds for every <c>Execute*Async</c> method (#968). When a worker thread makes the first use,
        /// the work waits in the queue until the main thread has created the dispatcher on its next frame (#965).
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="action"/> is null.</exception>
        public static Task ExecuteAsync(
            Action action,
            CancellationToken cancellationToken = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            var initFailure = TryEnsureInitialized();
            if (initFailure != null)
                return Task.FromException(initFailure);

            // Inline main-thread work touches neither the queue nor the instance, so it runs in every
            // lifecycle state; only queued work is rejected after quit or reload (#967).
            if (SettingsSnapshot.AllowInlineExecutionOnMainThread && IsMainThread())
            {
                try
                {
                    action();
                    return Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    return Task.FromException(ex);
                }
            }

            var unavailable = GetUnavailableException();
            if (unavailable != null)
                return Task.FromException(unavailable);

            return ExecuteQueuedAsync(action, cancellationToken, MainThreadDispatcherWorkKind.User);
        }

        /// <summary>
        /// Executes user-plane work on the main thread behind the user-plane work already queued, whatever
        /// thread calls it.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="ExecuteAsync(Action, CancellationToken)"/>, a main-thread caller does not run
        /// <paramref name="action"/> inline when
        /// <see cref="MainThreadDispatcherSettings.AllowInlineExecutionOnMainThread"/> is set: the work
        /// always takes the user queue, so it runs after the items queued before it from any thread.
        /// The user queue's capacity and backpressure policy apply as for queued
        /// <see cref="ExecuteAsync(Action, CancellationToken)"/> work. The one exception is a main-thread
        /// call while the dispatcher cannot drain its queue (not in Play Mode, or after application quit,
        /// Play Mode exit or domain reload began): nothing queued can run before it then, so the work runs
        /// inline, as <see cref="ExecuteAsync(Action, CancellationToken)"/> does in every lifecycle state.
        /// </remarks>
        /// <param name="action">Work to run on the main thread.</param>
        /// <param name="cancellationToken">Cancels the work while it is still queued.</param>
        /// <returns>A task that completes when <paramref name="action"/> has run, or faults with its exception.</returns>
        public static Task ExecuteInOrderAsync(
            Action action,
            CancellationToken cancellationToken = default)
        {
            return ExecuteInOrderCoreAsync(action, cancellationToken, lifecycle: false);
        }

        /// <summary>
        /// <see cref="ExecuteInOrderAsync"/> for lifecycle callbacks that backpressure must never drop
        /// (#90) nor reorder (#1478): where the user lane's policy would reject, evict or shed the work,
        /// it waits in the queue's lifecycle lane and runs after every user item queued before it and
        /// before the user items queued after it. The user lane's capacity is unchanged; the caller bounds
        /// its lifecycle work (one item per lifecycle event).
        /// </summary>
        internal static Task ExecuteLifecycleInOrderAsync(Action action)
        {
            return ExecuteInOrderCoreAsync(action, CancellationToken.None, lifecycle: true);
        }

        /// <summary>
        /// <see cref="ExecuteInOrderAsync"/> for a fire-and-forget callback: the same lane, order and inline
        /// exception, without a task (#969). Never throws for a dispatch failure: <paramref name="fail"/> gets it,
        /// before this returns when the work was not accepted, on the thread pool when queued work is evicted, shed
        /// or canceled by a shutdown. <paramref name="run"/> handles its own exceptions. Pass cached delegates.
        /// </summary>
        internal static void PostInOrder(
            PostedWork run,
            PostedWorkFailed fail,
            object owner,
            object callback,
            object state)
        {
            var workItem = PostedWorkItem.Rent(run, fail, owner, callback, state);

            var initFailure = TryEnsureInitialized();
            if (initFailure != null)
            {
                workItem.Refuse(initFailure);
                return;
            }

            if (IsMainThread() && (State != MainThreadDispatcherLifecycleState.Ready || !IsPlaying()))
            {
                workItem.Execute();
                return;
            }

            var unavailable = GetUnavailableException();
            if (unavailable != null)
            {
                workItem.Refuse(unavailable);
                return;
            }

            WorkQueue.Post(workItem);
        }

        private static Task ExecuteInOrderCoreAsync(
            Action action,
            CancellationToken cancellationToken,
            bool lifecycle)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            var initFailure = TryEnsureInitialized();
            if (initFailure != null)
                return Task.FromException(initFailure);

            if (IsMainThread() && (State != MainThreadDispatcherLifecycleState.Ready || !IsPlaying()))
            {
                try
                {
                    action();
                    return Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    return Task.FromException(ex);
                }
            }

            var unavailable = GetUnavailableException();
            if (unavailable != null)
                return Task.FromException(unavailable);

            return ExecuteQueuedAsync(action, cancellationToken, MainThreadDispatcherWorkKind.User, lifecycle);
        }

        /// <summary>
        /// Executes control-plane work on the main thread.
        /// Control-plane items are isolated from user queue backpressure.
        /// </summary>
        public static Task ExecuteControlAsync(
            Action action,
            CancellationToken cancellationToken = default)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);

            var initFailure = TryEnsureInitialized();
            if (initFailure != null)
                return Task.FromException(initFailure);

            if (IsMainThread())
            {
                try
                {
                    action();
                    return Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    return Task.FromException(ex);
                }
            }

            var unavailable = GetUnavailableException();
            if (unavailable != null)
                return Task.FromException(unavailable);

            return ExecuteQueuedAsync(action, cancellationToken, MainThreadDispatcherWorkKind.Control);
        }

        /// <summary>
        /// Executes value-producing work on the main thread.
        /// </summary>
        public static Task<T> ExecuteAsync<T>(
            Func<T> func,
            CancellationToken cancellationToken = default)
        {
            return ExecuteAsync(func, releaseAbandoned: null, cancellationToken);
        }

        /// <summary>
        /// Executes value-producing work on the main thread and hands a result nobody can receive
        /// (cancellation won while <paramref name="func"/> ran) to <paramref name="releaseAbandoned"/>
        /// on the main thread, so a created Unity object is destroyed instead of leaked (#94).
        /// </summary>
        internal static Task<T> ExecuteAsync<T>(
            Func<T> func,
            Action<T> releaseAbandoned,
            CancellationToken cancellationToken)
        {
            if (func == null) throw new ArgumentNullException(nameof(func));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<T>(cancellationToken);

            var initFailure = TryEnsureInitialized();
            if (initFailure != null)
                return Task.FromException<T>(initFailure);

            if (SettingsSnapshot.AllowInlineExecutionOnMainThread && IsMainThread())
            {
                try
                {
                    return Task.FromResult(func());
                }
                catch (Exception ex)
                {
                    return Task.FromException<T>(ex);
                }
            }

            var unavailable = GetUnavailableException();
            if (unavailable != null)
                return Task.FromException<T>(unavailable);

            return ExecuteQueuedAsync(func, releaseAbandoned, cancellationToken, MainThreadDispatcherWorkKind.User);
        }

        /// <summary>
        /// Like <see cref="ExecuteAsync{T}(Func{T}, Action{T}, CancellationToken)"/>, but queued work goes
        /// on the control lane, which is neither capacity-rejected nor shed on low memory. For asset
        /// finalization whose in-flight count the caller already bounds (texture decode scheduler, audio
        /// decode limiter), so a full user lane does not fail a download that already completed (#994).
        /// Inline execution follows <see cref="MainThreadDispatcherSettings.AllowInlineExecutionOnMainThread"/>.
        /// </summary>
        internal static Task<T> ExecuteFinalizationAsync<T>(
            Func<T> func,
            Action<T> releaseAbandoned,
            CancellationToken cancellationToken)
        {
            if (func == null) throw new ArgumentNullException(nameof(func));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<T>(cancellationToken);

            var initFailure = TryEnsureInitialized();
            if (initFailure != null)
                return Task.FromException<T>(initFailure);

            if (SettingsSnapshot.AllowInlineExecutionOnMainThread && IsMainThread())
            {
                try
                {
                    return Task.FromResult(func());
                }
                catch (Exception ex)
                {
                    return Task.FromException<T>(ex);
                }
            }

            var unavailable = GetUnavailableException();
            if (unavailable != null)
                return Task.FromException<T>(unavailable);

            return ExecuteQueuedAsync(func, releaseAbandoned, cancellationToken, MainThreadDispatcherWorkKind.Control);
        }

        /// <summary>
        /// Synchronously executes work on the main thread.
        /// </summary>
        /// <remarks>
        /// This API is intentionally main-thread only to avoid worker-thread starvation.
        /// Use <see cref="ExecuteAsync(Action, CancellationToken)"/> from worker threads.
        /// </remarks>
        public static void Execute(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            if (!IsMainThread())
            {
                throw new InvalidOperationException(
                    "MainThreadDispatcher.Execute can only be called from the Unity main thread. " +
                    "Use ExecuteAsync for worker-thread callers.");
            }

            EnsureInitialized();

            // Always inline on the main thread, so it runs in every lifecycle state (#967).
            action();
        }

        /// <summary>
        /// Synchronously executes value-producing work on the main thread.
        /// </summary>
        /// <remarks>
        /// This API is intentionally main-thread only to avoid worker-thread starvation.
        /// Use <see cref="ExecuteAsync{T}(Func{T}, CancellationToken)"/> from worker threads.
        /// </remarks>
        public static T Execute<T>(Func<T> func)
        {
            if (func == null) throw new ArgumentNullException(nameof(func));

            if (!IsMainThread())
            {
                throw new InvalidOperationException(
                    "MainThreadDispatcher.Execute<T> can only be called from the Unity main thread. " +
                    "Use ExecuteAsync<T> for worker-thread callers.");
            }

            EnsureInitialized();

            // Always inline on the main thread, so it runs in every lifecycle state (#967).
            return func();
        }

        /// <summary>
        /// Returns true when called from the captured Unity main thread.
        /// </summary>
        public static bool IsMainThread()
        {
            var captured = Volatile.Read(ref _mainThreadManagedId);
            return captured > 0 && Thread.CurrentThread.ManagedThreadId == captured;
        }

        // Main thread only. The engine call has its own method, so the dispatch methods that ask for it hold none
        // and their worker-thread path runs in the engine-free harness (#969).
        private static bool IsPlaying()
        {
            return Application.isPlaying;
        }
    }
}
