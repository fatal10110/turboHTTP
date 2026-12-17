using System;
using System.Collections;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Dispatcher entry points (#968, #970) and the per-session reset of the Unity statics with Enter Play
    /// Mode without a domain reload (#964, #963, #957, #1329).
    /// </summary>
    public class UnityDispatchSessionTests
    {
        private const string DriverName = "[TurboHTTP LifecycleCancellation]";

        [UnityTest]
        public IEnumerator Enqueue_FromMainThread_DoesNotRunBeforeReturning()
        {
            _ = MainThreadDispatcher.Instance;
            Assert.IsTrue(MainThreadDispatcher.GetSettings().AllowInlineExecutionOnMainThread);

            var ran = 0;
            MainThreadDispatcher.Enqueue(() => Interlocked.Increment(ref ran));
            Assert.AreEqual(0, Volatile.Read(ref ran), "Enqueue queues the work instead of running it inline");

            yield return new WaitUntil(() => Volatile.Read(ref ran) != 0);
            Assert.AreEqual(1, Volatile.Read(ref ran));
        }

#if UNITY_EDITOR
        // Outside Play Mode nothing drains the queue, so main-thread Enqueue hands the work to a later
        // editor tick (never inline), also after a Play session left the dispatcher in a terminal state.
        [Test]
        public void Enqueue_InEditMode_DefersToEditorTick()
        {
            if (Application.isPlaying)
                TestRequirements.IgnoreEnvironment("The edit-mode Enqueue path runs only outside Play Mode.");

            var deferred = new System.Collections.Generic.List<Action>();
            MainThreadDispatcher.EditModeDeferOverride = deferred.Add;
            try
            {
                var ran = 0;
                MainThreadDispatcher.Enqueue(() => ran++);
                Assert.AreEqual(0, ran, "Enqueue never runs the work inline");
                Assert.AreEqual(1, deferred.Count, "the work went to the editor tick");

                MainThreadDispatcher.BeginShutdown(
                    "session test: simulated Play Mode exit",
                    MainThreadDispatcherLifecycleState.Reloading);
                MainThreadDispatcher.Enqueue(() => ran++);
                Assert.AreEqual(2, deferred.Count, "a terminal Play-session state does not drop edit-mode work");

                foreach (var work in deferred)
                    work();
                Assert.AreEqual(2, ran);
            }
            finally
            {
                MainThreadDispatcher.EditModeDeferOverride = null;
                MainThreadDispatcher.ResetStaticState();
            }
        }
#endif

        [UnityTest]
        public IEnumerator EnqueueAndExecuteAsync_AfterShutdown_DoNotThrow()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            yield return null;

            var defaults = MainThreadDispatcher.GetSettings();
            try
            {
                MainThreadDispatcher.BeginShutdown(
                    "session test: simulated application quit",
                    MainThreadDispatcherLifecycleState.Disposing);

                var ran = 0;
                Assert.DoesNotThrow(() => MainThreadDispatcher.Enqueue(() => ran++));

                var settings = defaults.Clone();
                settings.AllowInlineExecutionOnMainThread = false;
                MainThreadDispatcher.Configure(settings);
                var onMain = MainThreadDispatcher.ExecuteAsync(() => ran++);
                Assert.IsTrue(onMain.IsFaulted, "a lifecycle rejection faults the task: " + onMain.Status);
                Assert.IsInstanceOf<InvalidOperationException>(onMain.Exception.GetBaseException());

                var fromWorker = Task.Run(() => ProbeExecuteAsync(() => MainThreadDispatcher.ExecuteAsync(() => 1)));
                yield return new WaitUntil(() => fromWorker.IsCompleted);
                Assert.AreEqual("faulted:InvalidOperationException", fromWorker.Result);

                yield return null;
                Assert.AreEqual(0, ran, "work rejected by the shutdown never runs");
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                RestoreLiveDispatcher(oldHost);
            }
        }

        [UnityTest]
        public IEnumerator ExecuteAsync_FromWorkerBeforeInitialization_ReturnsFaultedTask()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            try
            {
                MainThreadDispatcher.ResetStaticState();
                Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);

                var fromWorker = Task.Run(() => ProbeExecuteAsync(() => MainThreadDispatcher.ExecuteAsync(() => { })));
                yield return new WaitUntil(() => fromWorker.IsCompleted);
                Assert.AreEqual("faulted:InvalidOperationException", fromWorker.Result);
            }
            finally
            {
                RestoreLiveDispatcher(oldHost);
            }
        }

        [UnityTest]
        public IEnumerator Initialize_WithReplacedSynchronizationContext_DispatchesFromWorker()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            var original = SynchronizationContext.Current;
            try
            {
                try
                {
                    // A game or plugin replaced Unity's context before the dispatcher initialized (#970).
                    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                    MainThreadDispatcher.ResetStaticState();
                    UnityEngine.Object.DestroyImmediate(oldHost);
                    oldHost = null;

                    Assert.IsNotNull(MainThreadDispatcher.Instance);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(original);
                }

                Assert.AreEqual(MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState);

                var ranOnMainThread = false;
                var work = Task.Run(() => MainThreadDispatcher.ExecuteAsync(
                    () => ranOnMainThread = MainThreadDispatcher.IsMainThread()));
                yield return new WaitUntil(() => work.IsCompleted);

                Assert.AreEqual(TaskStatus.RanToCompletion, work.Status, work.Exception?.ToString());
                Assert.IsTrue(ranOnMainThread, "worker dispatch ran on the recorded main thread");
            }
            finally
            {
                RestoreLiveDispatcher(oldHost);
            }
        }

        [UnityTest]
        public IEnumerator ResetStaticState_RestoresDefaultSettings()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            var defaults = new MainThreadDispatcherSettings();
            try
            {
                MainThreadDispatcher.Configure(new MainThreadDispatcherSettings
                {
                    UserQueueCapacity = 1,
                    BackpressurePolicy = MainThreadBackpressurePolicy.Reject,
                    WaitTimeout = TimeSpan.FromMilliseconds(5),
                    MaxPendingWaiters = 1,
                    MaxItemsPerFrame = 1,
                    MaxWorkTimeMs = 0.5,
                    LowMemoryDropCount = 1,
                    AllowInlineExecutionOnMainThread = false
                });

                MainThreadDispatcher.ResetStaticState();

                var after = MainThreadDispatcher.GetSettings();
                Assert.AreEqual(defaults.UserQueueCapacity, after.UserQueueCapacity);
                Assert.AreEqual(defaults.BackpressurePolicy, after.BackpressurePolicy);
                Assert.AreEqual(defaults.WaitTimeout, after.WaitTimeout);
                Assert.AreEqual(defaults.MaxPendingWaiters, after.MaxPendingWaiters);
                Assert.AreEqual(defaults.MaxItemsPerFrame, after.MaxItemsPerFrame);
                Assert.AreEqual(defaults.MaxWorkTimeMs, after.MaxWorkTimeMs);
                Assert.AreEqual(defaults.LowMemoryDropCount, after.LowMemoryDropCount);
                Assert.AreEqual(defaults.AllowInlineExecutionOnMainThread, after.AllowInlineExecutionOnMainThread);

                UnityEngine.Object.DestroyImmediate(oldHost);
                oldHost = null;
                _ = MainThreadDispatcher.Instance;

                // The queue took the default capacity too: three queued items fit.
                var burst = Task.Run(() => Task.WhenAll(
                    MainThreadDispatcher.ExecuteAsync(() => { }),
                    MainThreadDispatcher.ExecuteAsync(() => { }),
                    MainThreadDispatcher.ExecuteAsync(() => { })));
                yield return new WaitUntil(() => burst.IsCompleted);
                Assert.AreEqual(TaskStatus.RanToCompletion, burst.Status, burst.Exception?.ToString());
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                RestoreLiveDispatcher(oldHost);
            }
        }

        [Test]
        public void WebSocketQuittingHook_RegisteredAcrossSessions_SubscribesOnce()
        {
            var field = typeof(Application).GetField("quitting", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Application.quitting is a field-like event with a private static backing field");

            UnityWebSocketClient.ResetStatics();
            UnityWebSocketClient.EnsureQuittingHook();
            UnityWebSocketClient.ResetStatics();
            UnityWebSocketClient.EnsureQuittingHook();

            Assert.AreEqual(1, CountHandlers(field, typeof(UnityWebSocketClient), "HandleApplicationQuitting"),
                "one quitting handler after two sessions");
        }

        [Test]
        public void CallbackOwner_Destroyed_SuppressesCallbacksAndCancelsBinding()
        {
            var owner = new GameObject("turbohttp-destroyed-owner");
            UnityEngine.Object.DestroyImmediate(owner);

            Assert.IsTrue(CoroutineWrapper.ShouldInvokeCallbacks(null, null), "no owner: callbacks run");
            Assert.IsFalse(CoroutineWrapper.ShouldInvokeCallbacks(owner, null), "destroyed owner: suppressed");

            using (var untracked = LifecycleCancellation.Bind(null))
            {
                Assert.IsFalse(untracked.IsCancellationRequested);
            }

            using (var binding = LifecycleCancellation.Bind(owner))
            {
                Assert.IsTrue(binding.IsCancellationRequested, "a destroyed owner cancels the binding at once");
                Assert.AreEqual(LifecycleCancellationReason.OwnerDestroyed, binding.Reason);
            }
        }

        [UnityTest]
        public IEnumerator LifecycleCancellation_Reset_DestroysDriverAndCancelsBindings()
        {
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var owner = new GameObject("turbohttp-session-owner");
            var binding = LifecycleCancellation.Bind(owner);
            try
            {
                var driver = FindDriver();
                Assert.IsNotNull(driver, "Bind on the main thread creates the driver");
                Assert.AreEqual(HideFlags.HideInHierarchy, driver.hideFlags,
                    "no DontSave flag, so Play Mode exit removes the driver");

                // The owner went with the ended session before the driver polled it.
                UnityEngine.Object.DestroyImmediate(owner);
                LifecycleCancellation.ResetStaticState();

                Assert.IsNull(FindDriver(), "the reset destroys the previous session's driver");
                Assert.IsTrue(binding.IsCancellationRequested, "the reset cancels the bindings it drops");
                Assert.AreEqual(LifecycleCancellationReason.OwnerDestroyed, binding.Reason);
            }
            finally
            {
                binding.Dispose();
                if (owner != null)
                    UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [Test]
        public void TextureDecodeScheduler_PreviousSessionDecode_ReleasesNoNewSessionSlot()
        {
            var scheduler = TextureDecodeScheduler.Shared;
            TextureDecodeScheduler.ResetStaticState();
            var oldDecode = new TaskCompletionSource<Texture2D>();
            var newDecode = new TaskCompletionSource<Texture2D>();
            try
            {
                _ = scheduler.ScheduleAsync(_ => oldDecode.Task, CancellationToken.None);
                Assert.AreEqual(1, scheduler.GetMetrics().ActiveWorkers);

                TextureDecodeScheduler.ResetStaticState();
                Assert.AreEqual(0, scheduler.GetMetrics().ActiveWorkers);

                _ = scheduler.ScheduleAsync(_ => newDecode.Task, CancellationToken.None);
                Assert.AreEqual(1, scheduler.GetMetrics().ActiveWorkers);

                oldDecode.SetResult(null);
                Assert.AreEqual(1, scheduler.GetMetrics().ActiveWorkers,
                    "the previous session's decode does not free the new session's slot");

                newDecode.SetResult(null);
                Assert.AreEqual(0, scheduler.GetMetrics().ActiveWorkers);
            }
            finally
            {
                oldDecode.TrySetResult(null);
                newDecode.TrySetResult(null);
                TextureDecodeScheduler.ResetStaticState();
            }
        }

        private static string ProbeExecuteAsync(Func<Task> execute)
        {
            try
            {
                var task = execute();
                return task.IsFaulted
                    ? "faulted:" + task.Exception.GetBaseException().GetType().Name
                    : task.Status.ToString();
            }
            catch (Exception ex)
            {
                return "threw:" + ex.GetType().Name;
            }
        }

        private static int CountHandlers(FieldInfo field, Type declaringType, string methodName)
        {
            if (!(field.GetValue(null) is Delegate handlers))
                return 0;

            var count = 0;
            foreach (var handler in handlers.GetInvocationList())
            {
                if (handler.Method.DeclaringType == declaringType && handler.Method.Name == methodName)
                    count++;
            }

            return count;
        }

        private static GameObject FindDriver()
        {
            foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (go != null && go.name == DriverName)
                    return go;
            }

            return null;
        }

        private static void RestoreLiveDispatcher(GameObject oldHost)
        {
            if (MainThreadDispatcher.LifecycleState == MainThreadDispatcherLifecycleState.Ready && oldHost == null)
                return;

            MainThreadDispatcher.ResetStaticState();
            if (oldHost != null)
                UnityEngine.Object.DestroyImmediate(oldHost);
            _ = MainThreadDispatcher.Instance;
        }
    }
}
