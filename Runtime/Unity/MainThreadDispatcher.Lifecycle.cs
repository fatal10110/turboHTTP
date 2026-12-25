#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Threading;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace TurboHTTP.Unity
{
    public sealed partial class MainThreadDispatcher
    {
        // Test seam: called when the dispatcher object is about to be created and when a worker thread requests it,
        // on the thread that does so, so a test can record that thread's stack (#1908). Null outside tests. It may
        // run under LifecycleLock, so it must not wait for another thread.
        internal static Action<string> CreationObserver;

        private static MainThreadDispatcher EnsureInstanceReady()
        {
            var instance = _instance;
            if (instance != null && State == MainThreadDispatcherLifecycleState.Ready)
                return instance;

            lock (LifecycleLock)
            {
                if (_instance != null && State == MainThreadDispatcherLifecycleState.Ready)
                    return _instance;

                RejectIfUnavailable();

                if (!IsMainThread())
                {
                    throw new InvalidOperationException(
                        "MainThreadDispatcher is not initialized yet and cannot be created " +
                        "from a worker thread. Use Enqueue or an Execute*Async method there, or " +
                        "access MainThreadDispatcher.Instance from the Unity main thread first.");
                }

                Volatile.Read(ref CreationObserver)?.Invoke("created");

                // After an unexpected destroy (#967) the queue was closed by FailAll; re-open it for the
                // new instance. Work a worker thread queued as the first use (#965) stays queued. Terminal
                // states never get here (RejectIfUnavailable throws above).
                if (State == MainThreadDispatcherLifecycleState.Uninitialized)
                    WorkQueue.Reset();

                Volatile.Write(ref _state, (int)MainThreadDispatcherLifecycleState.Initializing);

                var go = new GameObject("[TurboHTTP MainThreadDispatcher]");
                DontDestroyOnLoad(go);
                _instance = go.AddComponent<MainThreadDispatcher>();

                if (State == MainThreadDispatcherLifecycleState.Initializing)
                {
                    Volatile.Write(ref _state, (int)MainThreadDispatcherLifecycleState.Ready);
                }

                ClearWorkerCreation_NoLock();
                return _instance;
            }
        }

        private static void EnsureInitialized()
        {
            if (State != MainThreadDispatcherLifecycleState.Uninitialized)
                return;

            if (IsMainThread())
            {
                EnsureInstanceReady();
                return;
            }

            if (TryRequestCreationFromWorker())
                return;

            throw new InvalidOperationException(
                "MainThreadDispatcher is not initialized yet and cannot be used from worker threads. " +
                "Access MainThreadDispatcher.Instance on the Unity main thread during startup first.");
        }

        /// <summary>
        /// Creates the dispatcher when a feature starts on the main thread but dispatches first from a worker
        /// thread (a texture or audio load, a WebSocket bridge). Without it that first dispatch would depend on
        /// Unity's context still being current, which a game may have replaced since startup (#965). Does nothing
        /// on a worker thread, in a terminal state and outside a Play session, where no context is recorded.
        /// </summary>
        internal static void EnsureCreatedByMainThreadCaller()
        {
            if (State != MainThreadDispatcherLifecycleState.Uninitialized || !IsMainThread())
                return;

            lock (LifecycleLock)
            {
                if (State == MainThreadDispatcherLifecycleState.Uninitialized && _workerCreationContext != null)
                    EnsureInstanceReady();
            }
        }

        private static readonly SendOrPostCallback CreateForWorkerCallback = CreateForWorker;

        // First use from a worker thread (#965): posts the creation to the main thread once and returns true, so
        // the caller queues its work, which the new dispatcher drains. False when no Play session recorded a
        // context (before BeforeSceneLoad, Edit Mode) and after an unexpected destroy, which the PlayerLoop hook
        // recovers from (#1356). Calls no engine API.
        private static bool TryRequestCreationFromWorker()
        {
            SynchronizationContext context;
            object request;
            lock (LifecycleLock)
            {
                // Created or shut down since the caller looked: its own state checks decide.
                if (State != MainThreadDispatcherLifecycleState.Uninitialized || _workerCreationRequest != null)
                    return true;

                context = _workerCreationContext;
                if (context == null)
                    return false;

                request = new object();
                _workerCreationRequest = request;
            }

            Volatile.Read(ref CreationObserver)?.Invoke("requested by a worker thread");
            context.Post(CreateForWorkerCallback, request);
            return true;
        }

        // Runs on the main thread, from Unity's context.
        private static void CreateForWorker(object request)
        {
            lock (LifecycleLock)
            {
                // Already created, shut down, or a request of an earlier Play session.
                if (!ReferenceEquals(_workerCreationRequest, request))
                    return;
            }

            try
            {
                EnsureInstanceReady();
            }
            catch (Exception ex)
            {
                lock (LifecycleLock)
                {
                    if (State == MainThreadDispatcherLifecycleState.Initializing)
                        Volatile.Write(ref _state, (int)MainThreadDispatcherLifecycleState.Uninitialized);
                    _workerCreationRequest = null;
                }

                // Nothing will drain the queue: fail the waiting work instead of leaving its callers hanging.
                WorkQueue.FailAll(new InvalidOperationException("MainThreadDispatcher could not be created.", ex));
                Debug.LogException(ex);
            }
        }

        private static void ClearWorkerCreation_NoLock()
        {
            _workerCreationContext = null;
            _workerCreationRequest = null;
        }

        // Runs Execute*Async's lazy initialization and returns its failure instead of throwing it, so
        // lifecycle failures reach the caller through the returned task (#968).
        private static Exception TryEnsureInitialized()
        {
            try
            {
                EnsureInitialized();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Records the calling thread as the Unity main thread. Call only from Unity callbacks that run on
        /// the main thread (SubsystemRegistration, BeforeSceneLoad, Awake, InitializeOnLoad): the thread
        /// is known there, so it is recorded whatever <see cref="SynchronizationContext.Current"/> is (a
        /// game or plugin may have replaced Unity's). The context is kept for diagnostics only (#970).
        /// </summary>
        private static void CaptureMainThreadIdentity()
        {
            Volatile.Write(ref _mainThreadManagedId, Thread.CurrentThread.ManagedThreadId);

            var currentContext = SynchronizationContext.Current;
            Volatile.Write(
                ref _unitySynchronizationContext,
                IsUnitySynchronizationContext(currentContext) ? currentContext : null);
        }

        private static bool IsUnitySynchronizationContext(SynchronizationContext context)
        {
            if (context == null)
                return false;

            var typeName = context.GetType().FullName;
            return !string.IsNullOrEmpty(typeName) &&
                   typeName.IndexOf("UnitySynchronizationContext", StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// Moves to a terminal state (Disposing or Reloading), rejects new work and fails queued work.
        /// Internal so the reliability suite can drive the editor reload transition (#105).
        /// </summary>
        internal static void BeginShutdown(string reason, MainThreadDispatcherLifecycleState terminalState)
        {
            lock (LifecycleLock)
            {
                var current = State;
                if (current == MainThreadDispatcherLifecycleState.Disposing ||
                    current == MainThreadDispatcherLifecycleState.Reloading)
                {
                    return;
                }

                ClearWorkerCreation_NoLock();
                Volatile.Write(ref _state, (int)terminalState);
                WorkQueue.RejectNewWork(CreateUnavailableMessage(terminalState));
                _instance = null;
            }

            WorkQueue.FailAll(new OperationCanceledException(reason));
        }

        private static void RejectIfUnavailable()
        {
            var unavailable = GetUnavailableException();
            if (unavailable != null)
                throw unavailable;
        }

        // The rejection for queued work after application quit, Play Mode exit or domain reload began;
        // null while the dispatcher can take work.
        private static Exception GetUnavailableException()
        {
            var current = State;
            return IsTerminal(current)
                ? new InvalidOperationException(CreateUnavailableMessage(current))
                : null;
        }

        private static bool IsTerminal(MainThreadDispatcherLifecycleState state)
        {
            return state == MainThreadDispatcherLifecycleState.Disposing ||
                   state == MainThreadDispatcherLifecycleState.Reloading;
        }

        private static string CreateUnavailableMessage(MainThreadDispatcherLifecycleState state)
        {
            switch (state)
            {
                case MainThreadDispatcherLifecycleState.Disposing:
                    return "MainThreadDispatcher is disposing. New work is rejected.";
                case MainThreadDispatcherLifecycleState.Reloading:
                    return "MainThreadDispatcher is reloading. New work is rejected.";
                case MainThreadDispatcherLifecycleState.Initializing:
                    return "MainThreadDispatcher is still initializing. Retry after initialization completes.";
                default:
                    return "MainThreadDispatcher is unavailable. Ensure it is initialized on the Unity main thread.";
            }
        }

#if UNITY_EDITOR
        private static void HandleBeforeAssemblyReload()
        {
            BeginShutdown(
                "MainThreadDispatcher canceled queued work because the Unity editor domain is reloading.",
                MainThreadDispatcherLifecycleState.Reloading);
        }

        private static void HandlePlayModeStateChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode)
            {
                BeginShutdown(
                    "MainThreadDispatcher canceled queued work because Play Mode is exiting.",
                    MainThreadDispatcherLifecycleState.Reloading);
            }
        }
#endif
    }
}
