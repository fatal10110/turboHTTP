using System;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Main-thread queue shedding and recovery: low-memory shedding faults with
    /// <see cref="MainThreadDispatchRejectedException"/> so a shed WebSocket lifecycle callback still
    /// runs through the control lane (#972); Wait-policy waiters that time out or are canceled leave the
    /// waiter list (#973); worker-thread dispatch recovers after an unexpected destroy without a
    /// main-thread access (#1356). Waits are bounded so a regression fails instead of hanging.
    /// </summary>
    public class MainThreadDispatcherSheddingTests
    {
        private const string DispatcherObjectName = "[TurboHTTP MainThreadDispatcher]";
        private const int FrameBound = 10;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
        private const float WaitBoundSeconds = 10f;

        // #972: the dispatcher's low-memory shed is a rejection, not a cancellation.
        [UnityTest]
        public IEnumerator LowMemory_ShedQueuedUserWork_FaultsWithLowMemoryRejection()
        {
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(QueuedOnly(capacity: 8));
            try
            {
                var ran = 0;
                var queued = MainThreadDispatcher.ExecuteAsync(() => { Interlocked.Increment(ref ran); });
                Assert.IsFalse(queued.IsCompleted, "the work is queued, not run inline");

                MainThreadDispatcher.HandleLowMemory();

                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (!queued.IsCompleted && Time.realtimeSinceStartup < deadline)
                    yield return null;

                Assert.IsTrue(queued.IsFaulted, "shed work faults; status was " + queued.Status);
                Assert.IsFalse(queued.IsCanceled, "a shed is told apart from the caller's cancellation");
                var rejected = queued.Exception.GetBaseException() as MainThreadDispatchRejectedException;
                Assert.IsNotNull(rejected, queued.Exception.ToString());
                Assert.AreEqual(MainThreadDispatchRejectionReason.LowMemory, rejected.Reason);
                Assert.AreEqual(0, Volatile.Read(ref ran), "shed work never runs");
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
            }
        }

        // #972: a lifecycle callback shed by low memory moves to the control lane and still runs.
        [UnityTest]
        public IEnumerator LowMemory_ShedOnClosed_StillRunsThroughControlLane()
        {
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(QueuedOnly(capacity: 8));

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                var closed = 0;
                var closedThread = -1;
                var mainThread = Thread.CurrentThread.ManagedThreadId;
                bridge.OnClosed += (code, reason) =>
                {
                    closed++;
                    closedThread = Thread.CurrentThread.ManagedThreadId;
                };

                // Emitted on the main thread with inline execution off: OnClosed sits in the user queue,
                // and nothing drains before the shed below (no frame passes in between).
                fake.EmitClosed(WebSocketCloseCode.NormalClosure, "bye");
                Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth,
                    "OnClosed is queued on the user lane");

                MainThreadDispatcher.HandleLowMemory();
                Assert.AreEqual(0, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth,
                    "low-memory shedding dropped the queued OnClosed");

                // The shed faults the item's task, whose continuation (the control-lane re-dispatch)
                // runs on the thread pool, so bound the wait in time rather than in frames (#411).
                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (closed < 1 && Time.realtimeSinceStartup < deadline)
                    yield return null;

                yield return null;

                Assert.AreEqual(1, closed, "the shed OnClosed is delivered once through the control lane");
                Assert.AreEqual(mainThread, closedThread, "OnClosed runs on the main thread");
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                bridge.Dispose();
            }
        }

        // #972: a queued texture decode shed by low memory faults with the rejection, not a cancellation.
        [Test]
        public void TextureDecodeScheduler_LowMemoryShed_FaultsWithLowMemoryRejection()
        {
            var scheduler = TextureDecodeScheduler.Shared;
            var saved = scheduler.GetOptions();
            Assert.AreEqual(0, scheduler.GetMetrics().ActiveWorkers, "no decode is running before the test");
            Assert.AreEqual(0, scheduler.GetMetrics().QueueDepth, "no decode is queued before the test");

            var blocker = new TaskCompletionSource<Texture2D>();
            scheduler.Configure(new TextureDecodeSchedulerOptions { MaxConcurrentDecodes = 1, MaxQueuedDecodes = 8 });
            try
            {
                var running = scheduler.ScheduleAsync(_ => blocker.Task, CancellationToken.None);
                var shed = scheduler.ScheduleAsync(_ => Task.FromResult<Texture2D>(null), CancellationToken.None);
                var kept = scheduler.ScheduleAsync(_ => Task.FromResult<Texture2D>(null), CancellationToken.None);
                Assert.AreEqual(2, scheduler.GetMetrics().QueueDepth, "two decodes wait behind the running one");

                // Sheds half of the queue, oldest first.
                scheduler.OnLowMemory();

                Assert.IsTrue(shed.IsFaulted, "the shed decode faults; status was " + shed.Status);
                Assert.IsFalse(shed.IsCanceled);
                var rejected = shed.Exception.GetBaseException() as MainThreadDispatchRejectedException;
                Assert.IsNotNull(rejected, shed.Exception.ToString());
                Assert.AreEqual(MainThreadDispatchRejectionReason.LowMemory, rejected.Reason);
                Assert.IsFalse(running.IsCompleted, "the running decode is not shed");
                Assert.IsFalse(kept.IsCompleted, "only half of the queue is shed");
            }
            finally
            {
                blocker.TrySetResult(null);
                scheduler.Configure(saved);
            }
        }

        // #973: canceled waiters leave the waiter list, so the limit counts only live waiters.
        [Test]
        public void WaitPolicy_CanceledWaitersLeaveTheList_NewCallerWaitsInsteadOfWaiterLimitReached()
        {
            var queue = new MainThreadWorkQueue(WaitSettings(TimeSpan.FromMinutes(10)));
            Assert.IsTrue(queue.EnqueueAsync(new NoopWorkItem(), MainThreadDispatcherWorkKind.User, default)
                .IsCompletedSuccessfully, "fills the single user slot");

            using (var cts1 = new CancellationTokenSource())
            using (var cts2 = new CancellationTokenSource())
            {
                var first = Enqueue(queue, cts1.Token);
                var second = Enqueue(queue, cts2.Token);
                Assert.IsFalse(first.IsCompleted);
                Assert.IsFalse(second.IsCompleted);
                Assert.AreEqual(2, queue.SnapshotMetrics().WaiterDepth);

                cts1.Cancel();
                cts2.Cancel();
                Assert.IsTrue(SpinWait.SpinUntil(() => first.IsCompleted && second.IsCompleted, Bound));
                Assert.IsTrue(first.IsCanceled, first.Status.ToString());
                Assert.IsTrue(second.IsCanceled, second.Status.ToString());
                Assert.AreEqual(0, queue.SnapshotMetrics().WaiterDepth, "canceled waiters left the list");

                AssertNewCallerWaitsForSpace(queue);
            }
        }

        // #973: timed-out waiters leave the waiter list, so a paused drain does not exhaust the limit.
        [Test]
        public void WaitPolicy_TimedOutWaitersLeaveTheList_NewCallerWaitsInsteadOfWaiterLimitReached()
        {
            var settings = WaitSettings(TimeSpan.FromMilliseconds(20));
            var queue = new MainThreadWorkQueue(settings);
            Assert.IsTrue(queue.EnqueueAsync(new NoopWorkItem(), MainThreadDispatcherWorkKind.User, default)
                .IsCompletedSuccessfully, "fills the single user slot");

            // Nothing drains the queue (a paused main thread): both waiters time out.
            var first = Enqueue(queue, default);
            var second = Enqueue(queue, default);
            Assert.IsTrue(SpinWait.SpinUntil(() => first.IsCompleted && second.IsCompleted, Bound));
            AssertRejected(first, MainThreadDispatchRejectionReason.WaitTimedOut);
            AssertRejected(second, MainThreadDispatchRejectionReason.WaitTimedOut);
            Assert.AreEqual(0, queue.SnapshotMetrics().WaiterDepth, "timed-out waiters left the list");

            // A long timeout for the next caller, so its pending state below does not race its own timer.
            settings.WaitTimeout = TimeSpan.FromMinutes(10);
            queue.Reconfigure(settings);
            AssertNewCallerWaitsForSpace(queue);
        }

        // #1356: the PlayerLoop hook recreates the dispatcher after an unexpected destroy, so worker
        // dispatch recovers although no main-thread code touches the dispatcher.
        [UnityTest]
        public IEnumerator DestroyedDispatcher_WorkerDispatchRecoversWithoutMainThreadAccess()
        {
            if (!Application.isPlaying)
                TestRequirements.IgnoreEnvironment("The PlayerLoop recovery runs only in Play Mode.");

            var old = MainThreadDispatcher.Instance;
            Assert.IsNotNull(old);
            yield return null;

            var ran = 0;
            try
            {
                UnityEngine.Object.DestroyImmediate(old.gameObject);
                Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);

                // Only frames pass: reading the lifecycle state creates nothing.
                for (var i = 0; i < FrameBound &&
                                MainThreadDispatcher.LifecycleState != MainThreadDispatcherLifecycleState.Ready; i++)
                    yield return null;
                Assert.AreEqual(MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState,
                    "the PlayerLoop hook recreated the dispatcher");

                var fromWorker = Task.Run(() => MainThreadDispatcher.ExecuteAsync(() => { Interlocked.Increment(ref ran); }));
                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (!fromWorker.IsCompleted && Time.realtimeSinceStartup < deadline)
                    yield return null;

                Assert.AreEqual(TaskStatus.RanToCompletion, fromWorker.Status, fromWorker.Exception?.ToString());
                Assert.AreEqual(1, Volatile.Read(ref ran));
                Assert.AreNotSame(old, MainThreadDispatcher.Instance);
            }
            finally
            {
                RestoreLiveDispatcher(null);
            }
        }

        // #1356: terminal states stay final; the recovery creates no GameObject during reload or quit.
        [UnityTest]
        public IEnumerator Reloading_PlayerLoopRecoveryCreatesNoDispatcherObject()
        {
            return TerminalStateStaysFinal(MainThreadDispatcherLifecycleState.Reloading);
        }

        [UnityTest]
        public IEnumerator QuitAfterDestroy_PlayerLoopRecoveryCreatesNoDispatcherObject()
        {
            return TerminalStateStaysFinal(MainThreadDispatcherLifecycleState.Disposing);
        }

        private static IEnumerator TerminalStateStaysFinal(MainThreadDispatcherLifecycleState terminal)
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            yield return null;

            try
            {
                if (terminal == MainThreadDispatcherLifecycleState.Disposing)
                {
                    // The object is destroyed first, so it never sees OnApplicationQuit: the quitting
                    // handler alone makes the quit terminal.
                    UnityEngine.Object.DestroyImmediate(oldHost);
                    Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);
                    MainThreadDispatcher.HandleApplicationQuitting();
                }
                else
                {
                    MainThreadDispatcher.BeginShutdown("shedding test: simulated domain reload", terminal);
                    UnityEngine.Object.DestroyImmediate(oldHost);
                }

                Assert.AreEqual(terminal, MainThreadDispatcher.LifecycleState);

                for (var i = 0; i < FrameBound; i++)
                    yield return null;

                Assert.AreEqual(terminal, MainThreadDispatcher.LifecycleState, "a terminal state is never left");
                Assert.IsNull(GameObject.Find(DispatcherObjectName), "no dispatcher object was recreated");
            }
            finally
            {
                RestoreLiveDispatcher(oldHost);
            }
        }

        private static void AssertNewCallerWaitsForSpace(MainThreadWorkQueue queue)
        {
            var next = Enqueue(queue, default);
            Assert.IsFalse(next.IsCompleted,
                "the new caller waits for space; status was " + next.Status + " " + next.Exception);
            Assert.AreEqual(1, queue.SnapshotMetrics().WaiterDepth);

            // Draining one item signals the waiter, which then takes the freed slot.
            Assert.IsTrue(queue.TryDequeue(out _));
            Assert.IsTrue(SpinWait.SpinUntil(() => next.IsCompleted, Bound));
            Assert.AreEqual(TaskStatus.RanToCompletion, next.Status, next.Exception?.ToString());
            Assert.AreEqual(1, queue.SnapshotMetrics().UserQueueDepth);
            Assert.AreEqual(0, queue.SnapshotMetrics().WaiterDepth);
        }

        private static void AssertRejected(Task task, MainThreadDispatchRejectionReason reason)
        {
            Assert.IsTrue(task.IsFaulted, task.Status.ToString());
            var rejected = task.Exception.GetBaseException() as MainThreadDispatchRejectedException;
            Assert.IsNotNull(rejected, task.Exception.ToString());
            Assert.AreEqual(reason, rejected.Reason);
        }

        private static Task Enqueue(MainThreadWorkQueue queue, CancellationToken cancellationToken)
        {
            return queue.EnqueueAsync(new NoopWorkItem(), MainThreadDispatcherWorkKind.User, cancellationToken).AsTask();
        }

        private static MainThreadDispatcherSettings WaitSettings(TimeSpan waitTimeout)
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = 1,
                BackpressurePolicy = MainThreadBackpressurePolicy.Wait,
                MaxPendingWaiters = 2,
                WaitTimeout = waitTimeout
            };
        }

        private static MainThreadDispatcherSettings QueuedOnly(int capacity)
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = capacity,
                BackpressurePolicy = MainThreadBackpressurePolicy.Reject,
                LowMemoryDropCount = capacity,
                AllowInlineExecutionOnMainThread = false
            };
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

        private sealed class NoopWorkItem : IMainThreadDispatchWorkItem
        {
            public void Execute()
            {
            }

            public void Fail(Exception exception)
            {
            }
        }
    }
}
