using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1802 through the real drain: messages that wait for user-queue space are delivered in the order they were
    /// raised, also when more are raised while the drain frees slots. MainThreadWaitOrderTests covers the queue.
    /// </summary>
    public class UnityWebSocketWaitOrderTests
    {
        private const int Messages = 24;
        private const int MaxFrames = 300;

        [UnityTest]
        public IEnumerator Wait_FullUserQueue_DeliversMessagesInTheOrderRaised()
        {
            _ = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            MainThreadDispatcher.Configure(new MainThreadDispatcherSettings
            {
                UserQueueCapacity = 1,
                BackpressurePolicy = MainThreadBackpressurePolicy.Wait,
                MaxPendingWaiters = Messages,
                WaitTimeout = TimeSpan.FromHours(1),
                MaxItemsPerFrame = 1,
                AllowInlineExecutionOnMainThread = false
            });

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                // Mutated only by the callback, which runs on the main thread.
                var delivered = new List<string>();
                bridge.OnMessage += m =>
                {
                    delivered.Add(m.Text);
                    m.Dispose();
                };

                // Two messages per frame against one delivery, so there are always waiters while more arrive.
                var raised = 0;
                for (var frame = 0; frame < MaxFrames && delivered.Count < Messages; frame++)
                {
                    if (raised < Messages)
                    {
                        var first = raised;
                        raised += 2;
                        var raise = Task.Run(() =>
                        {
                            fake.EmitMessage("m" + first);
                            fake.EmitMessage("m" + (first + 1));
                        });
                        while (!raise.IsCompleted)
                            yield return null;
                        Assert.IsNull(raise.Exception, raise.Exception?.ToString());
                    }

                    Assert.LessOrEqual(MainThreadDispatcher.GetMetrics().Queue.UserQueueDepth, 1);
                    yield return null;
                }

                CollectionAssert.AreEqual(Enumerable.Range(0, Messages).Select(i => "m" + i), delivered);
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                bridge.Dispose();
            }
        }
    }
}
