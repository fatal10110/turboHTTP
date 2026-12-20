using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #90: backpressure drops are detected by type (not by message text), counted through OnMessageDropped
    /// without an exception log per drop, and lifecycle callbacks are never dropped.
    /// Events are emitted from the main thread with inline execution off, so every enqueue happens before the
    /// dispatcher drains anything: the saturation is deterministic.
    /// #947: callbacks raised on the main thread are queued like worker-thread ones, never run inline.
    /// </summary>
    public class UnityWebSocketBridgeDispatchTests
    {
        private const int MaxFrames = 300;
        private const float WaitBoundSeconds = 10f;

        [UnityTest]
        public IEnumerator Reject_DroppedMessagesRaiseOnMessageDropped_AndOnClosedIsStillDelivered()
        {
            _ = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(Saturating(MainThreadBackpressurePolicy.Reject, capacity: 1));

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                int delivered = 0;
                int dropped = 0;
                int closed = 0;
                int closedThread = -1;
                WebSocketCloseCode closedCode = default;
                int mainThread = Thread.CurrentThread.ManagedThreadId;

                bridge.OnMessage += m =>
                {
                    delivered++;
                    m.Dispose();
                };
                bridge.OnMessageDropped += () => Interlocked.Increment(ref dropped);
                bridge.OnClosed += (code, reason) =>
                {
                    closed++;
                    closedCode = code;
                    closedThread = Thread.CurrentThread.ManagedThreadId;
                };

                for (int i = 0; i < 8; i++)
                    fake.EmitMessage("m" + i);

                fake.EmitClosed(WebSocketCloseCode.NormalClosure, "bye");

                for (int frame = 0; frame < MaxFrames && (delivered < 1 || closed < 1); frame++)
                    yield return null;

                yield return null;

                Assert.AreEqual(7, Volatile.Read(ref dropped), "The 7 rejected messages raise OnMessageDropped.");
                Assert.AreEqual(1, delivered, "Only the queued message is delivered.");
                Assert.AreEqual(1, closed, "OnClosed is delivered once although the user queue is full.");
                Assert.AreEqual(WebSocketCloseCode.NormalClosure, closedCode);
                Assert.AreEqual(mainThread, closedThread, "OnClosed runs on the main thread.");
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                bridge.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator DropOldest_EvictedMessagesRaiseOnMessageDropped_AndEvictedOnClosedIsRedelivered()
        {
            _ = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(Saturating(MainThreadBackpressurePolicy.DropOldest, capacity: 2));

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                int delivered = 0;
                int dropped = 0;
                int closed = 0;
                int errors = 0;

                bridge.OnMessage += m =>
                {
                    delivered++;
                    m.Dispose();
                };
                bridge.OnMessageDropped += () => Interlocked.Increment(ref dropped);
                bridge.OnError += e => errors++;
                bridge.OnClosed += (code, reason) => closed++;

                // Queue [m3, m4]: m0, m1, m2 evicted.
                for (int i = 0; i < 5; i++)
                    fake.EmitMessage("m" + i);

                // OnError then OnClosed evict m3, m4: queue [error, closed].
                fake.EmitError("boom");
                fake.EmitClosed(WebSocketCloseCode.GoingAway, "late");

                // Two more messages evict OnError and OnClosed themselves: both move to the control lane.
                fake.EmitMessage("m5");
                fake.EmitMessage("m6");

                // An eviction faults the evicted item's task, whose continuations run on the thread pool
                // (the dispatcher's completion sources run continuations asynchronously): OnMessageDropped
                // and the control-lane re-dispatch arrive off the frame loop. A fast player loop (a headless
                // standalone player has no frame cap) can run any number of frames before them, so wait for
                // the drop count itself, bounded in time rather than in frames (#411).
                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (Time.realtimeSinceStartup < deadline &&
                       (delivered < 2 || closed < 1 || errors < 1 || Volatile.Read(ref dropped) < 5))
                    yield return null;

                yield return null;
                yield return null;

                Assert.AreEqual(5, Volatile.Read(ref dropped), "m0-m4 are evicted and reported; lifecycle callbacks are not drops.");
                Assert.AreEqual(2, delivered, "m5 and m6 are delivered.");
                Assert.AreEqual(1, errors, "The evicted OnError is re-dispatched exactly once.");
                Assert.AreEqual(1, closed, "The evicted OnClosed is re-dispatched exactly once.");
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                bridge.Dispose();
            }
        }

        [UnityTest]
        public IEnumerator DropOldest_EvictedWork_FaultsWithTypedRejection_NotCancellation()
        {
            _ = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(Saturating(MainThreadBackpressurePolicy.DropOldest, capacity: 1));
            try
            {
                var first = MainThreadDispatcher.ExecuteAsync(() => { });
                var second = MainThreadDispatcher.ExecuteAsync(() => { });

                for (int frame = 0; frame < MaxFrames && !(first.IsCompleted && second.IsCompleted); frame++)
                    yield return null;

                Assert.IsTrue(first.IsFaulted, "The evicted item faults instead of reporting a caller cancellation.");
                var rejection = first.Exception?.GetBaseException() as MainThreadDispatchRejectedException;
                Assert.IsNotNull(rejection);
                Assert.AreEqual(MainThreadDispatchRejectionReason.DroppedOldest, rejection.Reason);
                Assert.IsTrue(second.Status == System.Threading.Tasks.TaskStatus.RanToCompletion);
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
            }
        }

        [UnityTest]
        public IEnumerator SustainedFlood_DropsInTwoDrainCycles_LogOneWarning()
        {
            _ = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(Saturating(MainThreadBackpressurePolicy.Reject, capacity: 1));

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            bridge.DropWarningInterval = TimeSpan.FromHours(1);
            int warnings = 0;
            Application.LogCallback onLog = (condition, stackTrace, type) =>
            {
                if (type == LogType.Warning && condition.Contains("[TurboHTTP] Dropping Unity WebSocket callbacks"))
                    Interlocked.Increment(ref warnings);
            };
            Application.logMessageReceivedThreaded += onLog;
            try
            {
                int delivered = 0;
                int dropped = 0;
                bridge.OnMessage += m =>
                {
                    delivered++;
                    m.Dispose();
                };
                bridge.OnMessageDropped += () => Interlocked.Increment(ref dropped);

                for (int cycle = 1; cycle <= 2; cycle++)
                {
                    for (int i = 0; i < 8; i++)
                        fake.EmitMessage("c" + cycle + "m" + i);

                    for (int frame = 0; frame < MaxFrames && delivered < cycle; frame++)
                        yield return null;

                    Assert.AreEqual(cycle, delivered, "One message per cycle fits in the queue and is delivered.");
                }

                Assert.AreEqual(14, Volatile.Read(ref dropped), "Both cycles drop 7 messages each.");
                Assert.AreEqual(1, Volatile.Read(ref warnings), "A sustained flood logs one warning per interval, not one per drain.");
            }
            finally
            {
                Application.logMessageReceivedThreaded -= onLog;
                MainThreadDispatcher.Configure(defaults);
                bridge.Dispose();
            }
        }

        [Test]
        public void Reject_QueueFull_ThrowsTypedRejection_ThatIsAnInvalidOperationException()
        {
            var settings = Saturating(MainThreadBackpressurePolicy.Reject, capacity: 1);
            var queue = new MainThreadWorkQueue(settings);
            Assert.IsTrue(queue.EnqueueAsync(new NoopWorkItem(), MainThreadDispatcherWorkKind.User, default)
                .IsCompletedSuccessfully);

            var rejected = queue.EnqueueAsync(new NoopWorkItem(), MainThreadDispatcherWorkKind.User, default);
            Assert.IsTrue(rejected.IsFaulted, "Reject fails the call at once, without waiting");
            var rejection = rejected.AsTask().Exception.InnerException;
            Assert.IsInstanceOf<MainThreadDispatchRejectedException>(rejection);
            Assert.IsInstanceOf<InvalidOperationException>(rejection);
            Assert.AreEqual(
                MainThreadDispatchRejectionReason.QueueFull,
                ((MainThreadDispatchRejectedException)rejection).Reason);
        }

        // #947: a callback raised on the main thread waits behind the callbacks a worker thread queued
        // before it, so main-thread and worker-thread raises deliver in the same order.
        [UnityTest]
        public IEnumerator LifecycleRaisedOnMainThread_IsDeliveredAfterMessagesQueuedFromWorker()
        {
            return DeliversInRaiseOrder(lifecycleOnMainThread: true);
        }

        [UnityTest]
        public IEnumerator LifecycleRaisedOnWorker_IsDeliveredAfterMessagesQueuedFromWorker()
        {
            return DeliversInRaiseOrder(lifecycleOnMainThread: false);
        }

        private static IEnumerator DeliversInRaiseOrder(bool lifecycleOnMainThread)
        {
            _ = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            var inlineAllowed = defaults.Clone();
            inlineAllowed.AllowInlineExecutionOnMainThread = true;
            MainThreadDispatcher.Configure(inlineAllowed);

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                // Mutated only by the callbacks, which run on the main thread.
                var delivered = new List<string>();
                bridge.OnMessage += m =>
                {
                    delivered.Add(m.Text);
                    m.Dispose();
                };
                bridge.OnError += e => delivered.Add("error");
                bridge.OnClosed += (code, reason) => delivered.Add("closed:" + (int)code);

                // Queued by a worker; no frame passes until the assertions below, so nothing drains.
                RunOnWorker(() =>
                {
                    for (int i = 0; i < 3; i++)
                        fake.EmitMessage("m" + i);
                });

                Action raiseLifecycle = () =>
                {
                    fake.EmitError("boom");
                    fake.EmitClosed(WebSocketCloseCode.NormalClosure, "bye");
                    UnityWebSocketBridge.DispatchLifecycle(() => delivered.Add("disconnected"), "OnDisconnected");
                };

                if (lifecycleOnMainThread)
                    raiseLifecycle();
                else
                    RunOnWorker(raiseLifecycle);

                Assert.AreEqual(0, delivered.Count, "No callback runs inline; all wait for the dispatcher drain.");

                var expected = new[] { "m0", "m1", "m2", "error", "closed:1000", "disconnected" };
                for (int frame = 0; frame < MaxFrames && delivered.Count < expected.Length; frame++)
                    yield return null;

                CollectionAssert.AreEqual(expected, delivered, "Lifecycle callbacks follow the messages queued before them.");
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                bridge.Dispose();
            }
        }

        private static void RunOnWorker(Action action)
        {
            Exception failure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            worker.Start();
            worker.Join();
            if (failure != null)
                Assert.Fail("Raising on the worker thread failed: " + failure);
        }

        private static MainThreadDispatcherSettings Saturating(MainThreadBackpressurePolicy policy, int capacity)
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = capacity,
                BackpressurePolicy = policy,
                MaxPendingWaiters = 8,
                WaitTimeout = TimeSpan.FromMilliseconds(10),
                AllowInlineExecutionOnMainThread = false
            };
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
