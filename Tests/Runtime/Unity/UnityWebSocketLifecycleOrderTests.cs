using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1478: under user-lane backpressure a lifecycle callback is still delivered (#90) and keeps its
    /// order: it runs after the messages queued before it, not ahead of them on the control lane. The
    /// worker thread is joined before the first yield, so every dispatch happens before the drain.
    /// </summary>
    public class UnityWebSocketLifecycleOrderTests
    {
        private const int MaxFrames = 300;

        [UnityTest]
        public IEnumerator Reject_SaturatedUserLane_OnClosedRunsAfterTheQueuedMessage()
        {
            return DeliversClosedAfterQueuedMessage(MainThreadBackpressurePolicy.Reject, new[] { "m0", "closed" });
        }

        [UnityTest]
        public IEnumerator Wait_SaturatedUserLane_OnClosedRunsAfterTheQueuedMessage()
        {
            // One waiter slot: m1 takes it, so OnClosed meets the waiter limit, like a rejection.
            return DeliversClosedAfterQueuedMessage(MainThreadBackpressurePolicy.Wait, new[] { "m0", "closed" });
        }

        private static IEnumerator DeliversClosedAfterQueuedMessage(
            MainThreadBackpressurePolicy policy,
            string[] expectedPrefix)
        {
            _ = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(new MainThreadDispatcherSettings
            {
                UserQueueCapacity = 1,
                BackpressurePolicy = policy,
                MaxPendingWaiters = 1,
                WaitTimeout = TimeSpan.FromHours(1),
                AllowInlineExecutionOnMainThread = false
            });

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                // Mutated only by the callbacks, which run on the main thread.
                var delivered = new List<string>();
                var closed = 0;
                bridge.OnMessage += m =>
                {
                    delivered.Add(m.Text);
                    m.Dispose();
                };
                bridge.OnClosed += (code, reason) =>
                {
                    delivered.Add("closed");
                    closed++;
                };

                RunOnWorker(() =>
                {
                    fake.EmitMessage("m0");
                    fake.EmitMessage("m1");
                    fake.EmitClosed(WebSocketCloseCode.NormalClosure, "bye");
                });

                Assert.AreEqual(0, delivered.Count, "nothing drains before the first frame");
                Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth,
                    "the user lane stays at its capacity");

                for (int frame = 0; frame < MaxFrames && closed < 1; frame++)
                    yield return null;

                Assert.AreEqual(1, closed, "OnClosed is delivered once although the user lane was full");
                Assert.GreaterOrEqual(delivered.Count, expectedPrefix.Length);
                CollectionAssert.AreEqual(
                    expectedPrefix,
                    delivered.GetRange(0, expectedPrefix.Length),
                    "OnClosed follows the message queued before it");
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
    }
}
