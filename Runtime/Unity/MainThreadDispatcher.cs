#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Diagnostics;
using System.Threading;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Dispatches work onto Unity's main thread.
    /// </summary>
    /// <remarks>
    /// In Unity Editor, domain reload can interrupt queued work. Pending work items
    /// are failed deterministically and should be treated as non-recoverable.
    /// </remarks>
    public sealed partial class MainThreadDispatcher : MonoBehaviour
    {
        // How often Update looks for a missing PlayerLoop hook while the hook is not running (#966).
        private const int PlayerLoopCheckIntervalFrames = 30;

        private static readonly object LifecycleLock = new object();

        private static MainThreadDispatcher _instance;
        private static SynchronizationContext _unitySynchronizationContext;

        // Validated settings snapshot (#971). Replaced, never mutated, once published: written with
        // Volatile.Write under LifecycleLock, read without a lock on any thread through SettingsSnapshot.
        // WorkQueue's initializer reads _settings, so both stay in this file and in this order: C# does not define
        // the order of static initializers across the files of a partial class.
        private static MainThreadDispatcherSettings _settings = new MainThreadDispatcherSettings();
        private static readonly MainThreadWorkQueue WorkQueue = new MainThreadWorkQueue(_settings);

        private static int _state = (int)MainThreadDispatcherLifecycleState.Uninitialized;
        private static int _mainThreadManagedId;
        private static int _lastDispatchFrame = -1;
        private static int _playerLoopInstalled;

        // Frame in which the PlayerLoop hook last ran (#966). Written by the hook and the installer,
        // read by Update; all on the main thread, Volatile for the ARM64/32-bit IL2CPP memory model.
        private static int _lastPlayerLoopFrame = -1;

        // First frame at which Update may look for a missing PlayerLoop hook again. Main thread only;
        // throttles the allocating PlayerLoop.GetCurrentPlayerLoop() call when the hook stays stale.
        private static int _nextPlayerLoopCheckFrame;
        private static int _editorHooksRegistered;

        // First use from a worker thread (#965). The context is Unity's own, recorded by the startup hooks of a
        // Play session that has not created the dispatcher; the request identifies the one creation posted to it,
        // so a callback left over from an earlier session does nothing. Both are written under LifecycleLock and
        // cleared once the dispatcher exists, shuts down or is reset.
        private static SynchronizationContext _workerCreationContext;
        private static object _workerCreationRequest;

        private static long _executedUserItems;
        private static long _executedControlItems;
        private static long _dispatchExceptions;
        private static long _queueLatencyTicksTotal;
        private static long _queueLatencySamples;

        // Per-frame drain high-water marks for the reliability budgets (#105). Written only by the
        // main-thread drain loop and reset on the main thread; Interlocked keeps the 64-bit values
        // untorn for readers on 32-bit IL2CPP.
        private static int _maxDrainItems;
        private static long _maxDrainTicks;
        private static long _maxDrainLateStartTicks;

        private static MainThreadDispatcherLifecycleState State =>
            (MainThreadDispatcherLifecycleState)Volatile.Read(ref _state);

        // The published settings themselves, not a copy: read only, and never handed to a caller.
        private static MainThreadDispatcherSettings SettingsSnapshot => Volatile.Read(ref _settings);

        /// <summary>
        /// Returns the singleton dispatcher instance, creating it on the first access from the Unity main thread.
        /// </summary>
        /// <remarks>
        /// Nothing is created at startup: the dispatcher object, its PlayerLoop system and its
        /// <c>Application.lowMemory</c> subscription come with the first use (#965). A worker thread cannot
        /// create the object, so this property throws there until it exists; the static <c>Enqueue</c> and
        /// <c>Execute*Async</c> methods work from any thread, also as the first use. A worker thread's first use
        /// reaches the main thread through Unity's <see cref="SynchronizationContext"/>: a game that replaces that
        /// context after the first scene loaded should access this property on the main thread before, otherwise
        /// such work stays queued until the main thread uses the dispatcher. Starting a texture, sprite or audio
        /// load, or creating a <c>UnityWebSocketBridge</c>, on the main thread is such a use.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// The dispatcher does not exist yet and the caller is on a worker thread, or application quit, Play Mode
        /// exit or domain reload began.
        /// </exception>
        public static MainThreadDispatcher Instance => EnsureInstanceReady();

        /// <summary>
        /// Returns the active dispatcher lifecycle state.
        /// </summary>
        public static MainThreadDispatcherLifecycleState LifecycleState => State;

        /// <summary>
        /// Gets a clone of current dispatcher settings.
        /// </summary>
        public static MainThreadDispatcherSettings GetSettings()
        {
            lock (LifecycleLock)
            {
                return SettingsSnapshot.Clone();
            }
        }

        /// <summary>
        /// Applies runtime dispatcher settings.
        /// </summary>
        public static void Configure(MainThreadDispatcherSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            var clone = settings.Clone();
            clone.Validate();

            lock (LifecycleLock)
            {
                Volatile.Write(ref _settings, clone);
                WorkQueue.Reconfigure(clone);
            }
        }

        /// <summary>
        /// Returns queue and dispatch runtime metrics.
        /// </summary>
        public static MainThreadDispatcherMetrics GetMetrics()
        {
            var queue = WorkQueue.SnapshotMetrics();
            var samples = Interlocked.Read(ref _queueLatencySamples);
            var totalTicks = Interlocked.Read(ref _queueLatencyTicksTotal);
            var avgMs = samples <= 0
                ? 0d
                : (totalTicks * 1000d) / (samples * Stopwatch.Frequency);

            return new MainThreadDispatcherMetrics(
                lifecycleState: State,
                mainThreadManagedId: Volatile.Read(ref _mainThreadManagedId),
                hasUnitySynchronizationContext: Volatile.Read(ref _unitySynchronizationContext) != null,
                executedUserItems: Interlocked.Read(ref _executedUserItems),
                executedControlItems: Interlocked.Read(ref _executedControlItems),
                dispatchExceptions: Interlocked.Read(ref _dispatchExceptions),
                averageQueueLatencyMs: avgMs,
                queue: queue);
        }

        /// <summary>
        /// High-water marks of the per-frame drain since the last <see cref="ResetDrainStats"/>, for the
        /// reliability and performance-budget suites (#105).
        /// </summary>
        internal static MainThreadDrainStats GetDrainStats()
        {
            return new MainThreadDrainStats(
                Volatile.Read(ref _maxDrainItems),
                Interlocked.Read(ref _maxDrainTicks),
                Interlocked.Read(ref _maxDrainLateStartTicks));
        }

        /// <summary>Clears the drain high-water marks. Call on the main thread.</summary>
        internal static void ResetDrainStats()
        {
            Volatile.Write(ref _maxDrainItems, 0);
            Interlocked.Exchange(ref _maxDrainTicks, 0);
            Interlocked.Exchange(ref _maxDrainLateStartTicks, 0);
        }

        /// <summary>
        /// The domain-reload reset of the static state (SubsystemRegistration). Internal so the
        /// reliability suite can drive a reload transition without reloading the domain (#105).
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStaticState()
        {
            TryUninstallPlayerLoop();

            // A shutdown clears _instance before OnDestroy, which then leaves the subscription; without a domain
            // reload it would reach the next session, which starts with none (#965).
            Application.lowMemory -= HandleLowMemory;

            lock (LifecycleLock)
            {
                ClearWorkerCreation_NoLock();
            }

            Volatile.Write(ref _state, (int)MainThreadDispatcherLifecycleState.Uninitialized);
            Volatile.Write(ref _mainThreadManagedId, 0);
            Volatile.Write(ref _unitySynchronizationContext, null);

            // SubsystemRegistration runs on the Unity main thread (#970), as do the tests that drive this.
            if (!Thread.CurrentThread.IsThreadPoolThread)
                CaptureMainThreadIdentity();

            _instance = null;
            _lastDispatchFrame = -1;
            Volatile.Write(ref _lastPlayerLoopFrame, -1);
            _nextPlayerLoopCheckFrame = 0;
            Interlocked.Exchange(ref _playerLoopInstalled, 0);

            Interlocked.Exchange(ref _executedUserItems, 0);
            Interlocked.Exchange(ref _executedControlItems, 0);
            Interlocked.Exchange(ref _dispatchExceptions, 0);
            Interlocked.Exchange(ref _queueLatencyTicksTotal, 0);
            Interlocked.Exchange(ref _queueLatencySamples, 0);
            ResetDrainStats();

            WorkQueue.FailAll(new OperationCanceledException(
                "MainThreadDispatcher static state reset during domain reload."));

            // Configure settings belong to the Play session that set them: with Enter Play Mode without a
            // domain reload the next session starts from the defaults, like the other Unity options (#964).
            var defaults = new MainThreadDispatcherSettings();
            lock (LifecycleLock)
            {
                Volatile.Write(ref _settings, defaults);
                WorkQueue.Reconfigure(defaults);
            }

            WorkQueue.Reset();

            Application.quitting -= HandleApplicationQuitting;
            Application.quitting += HandleApplicationQuitting;
        }

        // Application quit is terminal even when the dispatcher object was destroyed before it and so never
        // receives OnApplicationQuit: the PlayerLoop recovery (#1356) must not recreate it while quitting.
        // BeginShutdown is idempotent, so the usual OnApplicationQuit path is unaffected. Internal for tests.
        internal static void HandleApplicationQuitting()
        {
            BeginShutdown(
                "MainThreadDispatcher shutting down during application quit.",
                MainThreadDispatcherLifecycleState.Disposing);
        }

        // Creates nothing (#965): records the main thread and how a worker thread can reach it. Internal for tests.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        internal static void BootstrapBeforeSceneLoad()
        {
            if (!Application.isPlaying)
                return;

            CaptureMainThreadIdentity();
            PrepareWorkerFirstUse();
        }

        // The first scene's Awake and OnEnable may have replaced Unity's context since BeforeSceneLoad.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void RecheckAfterSceneLoad()
        {
            if (Application.isPlaying)
                PrepareWorkerFirstUse();
        }

        /// <summary>
        /// Makes a first use from a worker thread possible without creating the dispatcher (#965): records the
        /// main thread's Unity <see cref="SynchronizationContext"/>, to which a worker posts the creation with
        /// managed code only. Unity runs its context only while it is the main thread's current one, so when a
        /// game or plugin replaced it (#970) no worker could reach the main thread, and the dispatcher is created
        /// here instead. Main thread, Play Mode only. Internal for tests.
        /// </summary>
        internal static void PrepareWorkerFirstUse()
        {
            if (State != MainThreadDispatcherLifecycleState.Uninitialized)
                return;

            var context = SynchronizationContext.Current;
            if (!IsUnitySynchronizationContext(context))
            {
                EnsureInstanceReady();
                return;
            }

            lock (LifecycleLock)
            {
                _workerCreationContext = context;
            }
        }

#if UNITY_EDITOR
        [InitializeOnLoadMethod]
        private static void RegisterEditorReloadHooks()
        {
            // InitializeOnLoad runs on the editor main thread, so EditMode code has a main thread
            // before any Play session (#970).
            CaptureMainThreadIdentity();

            if (Interlocked.Exchange(ref _editorHooksRegistered, 1) != 0)
                return;

            AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeAssemblyReload;

            EditorApplication.playModeStateChanged -= HandlePlayModeStateChanged;
            EditorApplication.playModeStateChanged += HandlePlayModeStateChanged;
        }
#endif

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            CaptureMainThreadIdentity();

            DontDestroyOnLoad(gameObject);

            Application.lowMemory -= HandleLowMemory;
            Application.lowMemory += HandleLowMemory;

            TryInstallPlayerLoop();
            Volatile.Write(ref _state, (int)MainThreadDispatcherLifecycleState.Ready);
        }

        private void Update()
        {
            // Fallback dispatch path when PlayerLoop installation is unavailable, or when the
            // installed hook stopped running because a PlayerLoop.SetPlayerLoop call replaced the
            // loop without it (#966). The hook runs at the end of every frame, so in a healthy loop
            // it last ran in the previous frame; anything older means it is gone. The per-frame
            // guard in DispatchQueuedWorkOncePerFrame keeps the two paths from draining twice.
            if (Volatile.Read(ref _playerLoopInstalled) != 0)
            {
                var frame = Time.frameCount;
                if (frame - Volatile.Read(ref _lastPlayerLoopFrame) <= 1)
                    return;

                ReinstallPlayerLoopHookIfMissing(frame);
            }

            DispatchQueuedWorkOncePerFrame();
        }

        private void OnApplicationQuit()
        {
            if (!ReferenceEquals(_instance, this))
                return;

            BeginShutdown(
                "MainThreadDispatcher shutting down during application quit.",
                MainThreadDispatcherLifecycleState.Disposing);
        }

        private void OnDestroy()
        {
            if (!ReferenceEquals(_instance, this))
                return;

            Application.lowMemory -= HandleLowMemory;

            // Application quit (OnApplicationQuit runs before OnDestroy) and Play Mode exit or domain
            // reload move to a terminal state and clear _instance first, so they return above. Getting
            // here means the object was destroyed while the application keeps running (#967): fail
            // the queued work and go back to Uninitialized so the next main-thread access recreates it.
            ResetAfterUnexpectedDestroy(this);
        }

        /// <summary>
        /// Leaves the lifecycle after the dispatcher object was destroyed outside application quit and
        /// domain reload (#967): queued work fails with <see cref="OperationCanceledException"/>, the
        /// state returns to <see cref="MainThreadDispatcherLifecycleState.Uninitialized"/> and the work
        /// queue rejects new work until the next main-thread access creates a fresh instance, which
        /// re-opens the queue (<see cref="EnsureInstanceReady"/>).
        /// </summary>
        private static void ResetAfterUnexpectedDestroy(MainThreadDispatcher destroyed)
        {
            lock (LifecycleLock)
            {
                if (!ReferenceEquals(_instance, destroyed))
                    return;

                var current = State;
                if (current == MainThreadDispatcherLifecycleState.Disposing ||
                    current == MainThreadDispatcherLifecycleState.Reloading)
                {
                    return;
                }

                _instance = null;
                Volatile.Write(ref _lastDispatchFrame, -1);
                Volatile.Write(ref _state, (int)MainThreadDispatcherLifecycleState.Uninitialized);
            }

            WorkQueue.FailAll(new OperationCanceledException(
                "MainThreadDispatcher was destroyed; pending work was canceled."));
        }
    }
}
