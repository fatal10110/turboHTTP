#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.LowLevel;
using Debug = UnityEngine.Debug;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Snapshot metrics for the dispatcher runtime.
    /// </summary>
    public readonly struct MainThreadDispatcherMetrics
    {
        public MainThreadDispatcherMetrics(
            MainThreadDispatcherLifecycleState lifecycleState,
            int mainThreadManagedId,
            bool hasUnitySynchronizationContext,
            long executedUserItems,
            long executedControlItems,
            long dispatchExceptions,
            double averageQueueLatencyMs,
            MainThreadWorkQueueMetrics queue)
        {
            LifecycleState = lifecycleState;
            MainThreadManagedId = mainThreadManagedId;
            HasUnitySynchronizationContext = hasUnitySynchronizationContext;
            ExecutedUserItems = executedUserItems;
            ExecutedControlItems = executedControlItems;
            DispatchExceptions = dispatchExceptions;
            AverageQueueLatencyMs = averageQueueLatencyMs;
            Queue = queue;
        }

        public MainThreadDispatcherLifecycleState LifecycleState { get; }
        public int MainThreadManagedId { get; }
        public bool HasUnitySynchronizationContext { get; }
        public long ExecutedUserItems { get; }
        public long ExecutedControlItems { get; }
        public long DispatchExceptions { get; }
        public double AverageQueueLatencyMs { get; }
        public MainThreadWorkQueueMetrics Queue { get; }
    }

    /// <summary>
    /// High-water marks of the dispatcher's per-frame drain (#105): the most items one frame ran, the
    /// longest main-thread time one frame spent on queued work, and how far past the time cap
    /// (<see cref="MainThreadDispatcherSettings.MaxWorkTimeMs"/>) any item was started (at most the
    /// dequeue cost when the cap holds; the item that crosses the cap still runs to completion).
    /// </summary>
    internal readonly struct MainThreadDrainStats
    {
        public MainThreadDrainStats(int maxItemsPerFrame, long maxDrainTicks, long maxLateStartTicks)
        {
            MaxItemsPerFrame = maxItemsPerFrame;
            MaxDrainMs = maxDrainTicks * 1000d / Stopwatch.Frequency;
            MaxLateStartMs = Math.Max(0L, maxLateStartTicks) * 1000d / Stopwatch.Frequency;
        }

        public int MaxItemsPerFrame { get; }
        public double MaxDrainMs { get; }
        public double MaxLateStartMs { get; }
    }

    /// <summary>
    /// Dispatches work onto Unity's main thread.
    /// </summary>
    /// <remarks>
    /// In Unity Editor, domain reload can interrupt queued work. Pending work items
    /// are failed deterministically and should be treated as non-recoverable.
    /// </remarks>
    public sealed class MainThreadDispatcher : MonoBehaviour
    {
        private sealed class DispatchWorkItem : IMainThreadDispatchWorkItem
        {
            private readonly Action _execute;
            private readonly Action<Exception> _fail;

            public DispatchWorkItem(Action execute, Action<Exception> fail)
            {
                _execute = execute ?? throw new ArgumentNullException(nameof(execute));
                _fail = fail ?? throw new ArgumentNullException(nameof(fail));
            }

            public void Execute()
            {
                _execute();
            }

            public void Fail(Exception exception)
            {
                _fail(exception);
            }
        }

        private sealed class PlayerLoopDispatchMarker
        {
        }

        // How often Update looks for a missing PlayerLoop hook while the hook is not running (#966).
        private const int PlayerLoopCheckIntervalFrames = 30;

        private static readonly object LifecycleLock = new object();

        private static MainThreadDispatcher _instance;
        private static SynchronizationContext _unitySynchronizationContext;

        // Validated settings snapshot (#971). Replaced, never mutated, once published: written with
        // Volatile.Write under LifecycleLock, read without a lock on any thread through SettingsSnapshot.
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

        private static void TryInstallPlayerLoop()
        {
            if (Interlocked.CompareExchange(ref _playerLoopInstalled, 1, 0) != 0)
                return;

            try
            {
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                if (ContainsPlayerLoopType(loop, typeof(PlayerLoopDispatchMarker)))
                {
                    Volatile.Write(ref _lastPlayerLoopFrame, Time.frameCount);
                    return;
                }

                var subsystems = loop.subSystemList ?? Array.Empty<PlayerLoopSystem>();
                var updated = new PlayerLoopSystem[subsystems.Length + 1];
                Array.Copy(subsystems, updated, subsystems.Length);

                updated[subsystems.Length] = new PlayerLoopSystem
                {
                    type = typeof(PlayerLoopDispatchMarker),
                    updateDelegate = PlayerLoopDispatch
                };

                loop.subSystemList = updated;
                PlayerLoop.SetPlayerLoop(loop);

                // Counts as a run, so Update gives the new hook a frame before falling back again.
                Volatile.Write(ref _lastPlayerLoopFrame, Time.frameCount);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _playerLoopInstalled, 0);
                Debug.LogWarning(
                    "[TurboHTTP] MainThreadDispatcher failed to install PlayerLoop hook; " +
                    "falling back to MonoBehaviour.Update. Error: " + ex.Message);
            }
        }

        private static void TryUninstallPlayerLoop()
        {
            try
            {
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                if (!ContainsPlayerLoopType(loop, typeof(PlayerLoopDispatchMarker)))
                    return;

                var subsystems = loop.subSystemList;
                if (subsystems == null || subsystems.Length == 0)
                    return;

                var filtered = new System.Collections.Generic.List<PlayerLoopSystem>(subsystems.Length);
                for (var i = 0; i < subsystems.Length; i++)
                {
                    if (subsystems[i].type != typeof(PlayerLoopDispatchMarker))
                        filtered.Add(subsystems[i]);
                }

                loop.subSystemList = filtered.ToArray();
                PlayerLoop.SetPlayerLoop(loop);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    "[TurboHTTP] Failed to uninstall PlayerLoop hook: " + ex.Message);
            }
        }

        private static bool ContainsPlayerLoopType(PlayerLoopSystem root, Type type)
        {
            if (root.type == type)
                return true;

            var subsystems = root.subSystemList;
            if (subsystems == null || subsystems.Length == 0)
                return false;

            for (var i = 0; i < subsystems.Length; i++)
            {
                if (ContainsPlayerLoopType(subsystems[i], type))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Called from Update once the PlayerLoop hook has not run for more than a frame (#966): a
        /// PlayerLoop.SetPlayerLoop call replaced the loop without the marker, so install it again.
        /// Throttled because PlayerLoop.GetCurrentPlayerLoop() allocates the whole loop tree; Update
        /// drains the queue itself every frame until the hook runs again.
        /// </summary>
        private static void ReinstallPlayerLoopHookIfMissing(int frame)
        {
            if (frame < _nextPlayerLoopCheckFrame)
                return;

            _nextPlayerLoopCheckFrame = frame + PlayerLoopCheckIntervalFrames;

            bool present;
            try
            {
                present = ContainsPlayerLoopType(PlayerLoop.GetCurrentPlayerLoop(), typeof(PlayerLoopDispatchMarker));
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    "[TurboHTTP] MainThreadDispatcher could not inspect the PlayerLoop: " + ex.Message);
                return;
            }

            if (present)
                return;

            // TryInstallPlayerLoop only installs when the flag is 0; on failure it leaves it at 0 and
            // Update stays the dispatch path.
            Interlocked.Exchange(ref _playerLoopInstalled, 0);
            TryInstallPlayerLoop();
        }

        private static void PlayerLoopDispatch()
        {
            Volatile.Write(ref _lastPlayerLoopFrame, Time.frameCount);
            RecoverAfterUnexpectedDestroy();
            DispatchQueuedWorkOncePerFrame();
        }

        /// <summary>
        /// Recreates the dispatcher after an unexpected destroy (#967) without waiting for a main-thread
        /// access (#1356). The destroy leaves the state <see cref="MainThreadDispatcherLifecycleState.Uninitialized"/>
        /// and the queue closed, so worker-thread dispatch would fail until main-thread code touched the
        /// dispatcher; the PlayerLoop hook outlives the object and runs on the main thread every frame, so it
        /// recreates it here. Only in Play Mode, only once the main thread was captured, and never from a
        /// terminal state: application quit, Play Mode exit and domain reload stay final.
        /// </summary>
        private static void RecoverAfterUnexpectedDestroy()
        {
            if (State != MainThreadDispatcherLifecycleState.Uninitialized)
                return;

            if (Volatile.Read(ref _mainThreadManagedId) <= 0)
                return;

            if (!IsMainThread() || !Application.isPlaying)
                return;

            try
            {
                EnsureInstanceReady();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        private static void DispatchQueuedWorkOncePerFrame()
        {
            if (State != MainThreadDispatcherLifecycleState.Ready)
                return;

            if (_instance == null || !IsMainThread())
                return;

            var frame = Time.frameCount;
            if (frame == Volatile.Read(ref _lastDispatchFrame))
                return;

            Volatile.Write(ref _lastDispatchFrame, frame);
            _instance.DrainQueueWithinFrameBudget();
        }

        // An idle frame allocates nothing and takes only the queue's own lock (#971). Internal for tests.
        internal void DrainQueueWithinFrameBudget()
        {
            if (!ReferenceEquals(_instance, this))
                return;

            var settings = SettingsSnapshot;
            var maxItems = settings.MaxItemsPerFrame;
            var budgetTicks = (long)Math.Max(1d, settings.MaxWorkTimeMs * Stopwatch.Frequency / 1000d);

            var processed = 0;
            var startTicks = Stopwatch.GetTimestamp();
            var lastItemStartTicks = startTicks;

            while (processed < maxItems)
            {
                if (Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;

                if (!WorkQueue.TryDequeue(out var dequeued))
                    break;

                var now = Stopwatch.GetTimestamp();
                lastItemStartTicks = now;
                var latencyTicks = now - dequeued.EnqueueTimestamp;
                if (latencyTicks > 0)
                {
                    Interlocked.Add(ref _queueLatencyTicksTotal, latencyTicks);
                    Interlocked.Increment(ref _queueLatencySamples);
                }

                try
                {
                    dequeued.WorkItem.Execute();
                    if (dequeued.Kind == MainThreadDispatcherWorkKind.Control)
                        Interlocked.Increment(ref _executedControlItems);
                    else
                        Interlocked.Increment(ref _executedUserItems);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _dispatchExceptions);
                    Debug.LogException(ex);
                }

                processed++;
            }

            if (processed > 0)
                RecordDrain(processed, Stopwatch.GetTimestamp() - startTicks, lastItemStartTicks - startTicks - budgetTicks);
        }

        private static void RecordDrain(int processed, long drainTicks, long lateStartTicks)
        {
            // Main thread only (the drain loop), so plain compare-then-write cannot race another writer.
            if (processed > Volatile.Read(ref _maxDrainItems))
                Volatile.Write(ref _maxDrainItems, processed);
            if (drainTicks > Interlocked.Read(ref _maxDrainTicks))
                Interlocked.Exchange(ref _maxDrainTicks, drainTicks);
            if (lateStartTicks > Interlocked.Read(ref _maxDrainLateStartTicks))
                Interlocked.Exchange(ref _maxDrainLateStartTicks, lateStartTicks);
        }

        /// <summary>
        /// The <c>Application.lowMemory</c> handler: sheds up to
        /// <see cref="MainThreadDispatcherSettings.LowMemoryDropCount"/> queued user items. They fault with
        /// <see cref="MainThreadDispatchRejectedException"/> (<see cref="MainThreadDispatchRejectionReason.LowMemory"/>),
        /// not a cancellation, so callers such as the WebSocket bridge can tell the shed apart from their own
        /// cancellation and move lifecycle callbacks to the control lane (#972). Internal for tests.
        /// </summary>
        internal static void HandleLowMemory()
        {
            if (State != MainThreadDispatcherLifecycleState.Ready)
                return;

            var dropped = WorkQueue.DropUserWork(
                new MainThreadDispatchRejectedException(
                    MainThreadDispatchRejectionReason.LowMemory,
                    "MainThreadDispatcher dropped queued user work due to low-memory pressure."),
                SettingsSnapshot.LowMemoryDropCount);

            if (dropped > 0)
            {
                Debug.LogWarning(
                    "[TurboHTTP] MainThreadDispatcher low-memory shedding dropped " +
                    dropped +
                    " queued user work items.");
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
