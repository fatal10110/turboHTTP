using System;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Dispatcher recovery: the queue keeps draining after <see cref="PlayerLoop.SetPlayerLoop"/>
    /// replaces the loop without the dispatcher hook (#966), and an unexpected destroy of the
    /// dispatcher object is not terminal (#967). Waits for queued work are bounded in time, not in
    /// frames: headless player frames are so short that a worker may not have run after many of them (#1723).
    /// </summary>
    public class MainThreadDispatcherLifecycleTests
    {
        private const string HookTypeName = "PlayerLoopDispatchMarker";
        private const float WaitBoundSeconds = 30f;

        [UnityTest]
        public IEnumerator PlayerLoopReplaced_WorkerDispatchStillCompletes_AndHookIsReinstalled()
        {
            Assert.IsNotNull(MainThreadDispatcher.Instance);
            yield return null;

            var saved = PlayerLoop.GetCurrentPlayerLoop();
            Assert.IsTrue(ContainsHook(saved), "the dispatcher hook is installed before the test");

            try
            {
                // What a third-party PlayerLoop customization does: set a loop built without the hook.
                PlayerLoop.SetPlayerLoop(PlayerLoop.GetDefaultPlayerLoop());
                Assert.IsFalse(ContainsHook(PlayerLoop.GetCurrentPlayerLoop()));

                var ran = 0;
                Task work = null;
                var enqueue = Task.Run(() =>
                {
                    work = MainThreadDispatcher.ExecuteAsync(() => { Interlocked.Increment(ref ran); });
                });
                yield return new WaitUntil(() => enqueue.IsCompleted);
                Assert.AreEqual(TaskStatus.RanToCompletion, enqueue.Status, enqueue.Exception?.ToString());

                yield return WaitWithinBound(() => work.IsCompleted);

                Assert.AreEqual(TaskStatus.RanToCompletion, work.Status,
                    "worker-dispatched work drains after the PlayerLoop was replaced");
                Assert.AreEqual(1, Volatile.Read(ref ran));

                // The reinstall check runs at most once per MainThreadDispatcher.PlayerLoopCheckIntervalFrames,
                // and an earlier test may have left the next check up to that many frames away.
                yield return WaitWithinBound(() => ContainsHook(PlayerLoop.GetCurrentPlayerLoop()));
                Assert.IsTrue(ContainsHook(PlayerLoop.GetCurrentPlayerLoop()),
                    "the dispatcher reinstalls its hook into the replaced loop");
            }
            finally
            {
                PlayerLoop.SetPlayerLoop(saved);
            }
        }

        [UnityTest]
        public IEnumerator DestroyedDispatcher_FailsQueuedWork_AndNextExecuteAsyncRecreatesIt()
        {
            var old = MainThreadDispatcher.Instance;
            Assert.IsNotNull(old);
            yield return null;

            var defaults = MainThreadDispatcher.GetSettings();
            var settings = defaults.Clone();
            settings.AllowInlineExecutionOnMainThread = false;
            MainThreadDispatcher.Configure(settings);

            var ran = 0;
            try
            {
                var queued = MainThreadDispatcher.ExecuteAsync(() => { Interlocked.Increment(ref ran); });

                UnityEngine.Object.DestroyImmediate(old.gameObject);

                Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState,
                    "an unexpected destroy is not terminal");
                yield return new WaitUntil(() => queued.IsCompleted);
                Assert.IsTrue(queued.IsCanceled, "work queued before the destroy is canceled");

                // The next main-thread access recreates the dispatcher; the work is queued, not inline.
                var after = MainThreadDispatcher.ExecuteAsync(() => { Interlocked.Increment(ref ran); });
                Assert.AreEqual(MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState);
                Assert.IsNotNull(MainThreadDispatcher.Instance);
                Assert.AreNotSame(old, MainThreadDispatcher.Instance);

                yield return WaitWithinBound(() => after.IsCompleted);
                Assert.AreEqual(TaskStatus.RanToCompletion, after.Status, after.Exception?.ToString());

                var fromWorker = Task.Run(() => MainThreadDispatcher.ExecuteAsync(() => { Interlocked.Increment(ref ran); }));
                yield return new WaitUntil(() => fromWorker.IsCompleted);
                Assert.AreEqual(TaskStatus.RanToCompletion, fromWorker.Status, fromWorker.Exception?.ToString());
                Assert.AreEqual(2, Volatile.Read(ref ran), "only the work dispatched after the destroy ran");
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                RestoreLiveDispatcher(null);
            }
        }

        [UnityTest]
        public IEnumerator InlineMainThreadExecution_RunsInTerminalState_QueuedWorkStillRejected()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            yield return null;

            var defaults = MainThreadDispatcher.GetSettings();
            try
            {
                MainThreadDispatcher.BeginShutdown(
                    "lifecycle test: simulated domain reload",
                    MainThreadDispatcherLifecycleState.Reloading);
                Assert.AreEqual(MainThreadDispatcherLifecycleState.Reloading, MainThreadDispatcher.LifecycleState);

                var ran = 0;
                MainThreadDispatcher.Execute(() => { ran++; });
                Assert.AreEqual(5, MainThreadDispatcher.Execute(() => 5));

                var inline = MainThreadDispatcher.ExecuteAsync(() => { ran++; });
                Assert.AreEqual(TaskStatus.RanToCompletion, inline.Status, inline.Exception?.ToString());
                var inlineValue = MainThreadDispatcher.ExecuteAsync(() => 7);
                Assert.AreEqual(TaskStatus.RanToCompletion, inlineValue.Status, inlineValue.Exception?.ToString());
                var control = MainThreadDispatcher.ExecuteControlAsync(() => { ran++; });
                Assert.AreEqual(TaskStatus.RanToCompletion, control.Status, control.Exception?.ToString());
                Assert.AreEqual(3, ran);

                // Queued work stays rejected: reload (and application quit) remain terminal.
                var settings = defaults.Clone();
                settings.AllowInlineExecutionOnMainThread = false;
                MainThreadDispatcher.Configure(settings);
                // Rejected through the task, not by a synchronous throw (#968).
                var rejected = MainThreadDispatcher.ExecuteAsync(() => { ran++; });
                Assert.IsTrue(rejected.IsFaulted, rejected.Status.ToString());
                Assert.IsInstanceOf<InvalidOperationException>(rejected.Exception.GetBaseException());
                Assert.AreEqual(MainThreadDispatcherLifecycleState.Reloading, MainThreadDispatcher.LifecycleState,
                    "inline execution does not leave the terminal state");
                Assert.AreEqual(3, ran);
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                RestoreLiveDispatcher(oldHost);
            }
        }

        // Ends when the condition holds or the bound passes; the caller asserts which.
        private static IEnumerator WaitWithinBound(Func<bool> condition)
        {
            var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
            while (!condition() && Time.realtimeSinceStartup < deadline)
                yield return null;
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

        private static bool ContainsHook(PlayerLoopSystem system)
        {
            if (system.type != null && system.type.Name == HookTypeName)
                return true;

            var children = system.subSystemList;
            if (children == null)
                return false;

            for (var i = 0; i < children.Length; i++)
            {
                if (ContainsHook(children[i]))
                    return true;
            }

            return false;
        }
    }
}
