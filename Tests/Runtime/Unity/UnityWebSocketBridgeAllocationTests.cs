using System;
using System.Collections;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #969: a WebSocket message costs no allocation between the client's OnMessage and the subscriber's handler on
    /// the main thread. <c>MainThreadDispatchAllocationTests</c> checks the same path without the engine.
    /// </summary>
    public class UnityWebSocketBridgeAllocationTests
    {
        // Raised and drained in one frame, in batches the pool of work items covers, so that a per-message object is
        // far larger than what the rest of the frame allocates.
        private const int MessagesPerBatch = 32;
        private const int BatchesPerRound = 100;
        private const int Rounds = 5;

        [UnityTest]
        public IEnumerator DispatchedMessage_AllocatesNothing()
        {
            var dispatcher = MainThreadDispatcher.Instance;
            var defaults = MainThreadDispatcher.GetSettings();
            var settings = defaults.Clone();
            settings.UserQueueCapacity = MessagesPerBatch * 2;
            settings.MaxItemsPerFrame = MessagesPerBatch * 2;
            settings.MaxWorkTimeMs = 60_000;
            MainThreadDispatcher.Configure(settings);

            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            using var meter = new AllocationMeter();
            try
            {
                yield return meter.Calibrate();

                int delivered = 0;
                bridge.OnMessage += _ => delivered++;
                var message = new WebSocketMessage(
                    WebSocketMessageType.Binary, new byte[1], length: 1, text: null, returnToPool: false);

                RunRound(fake, message, dispatcher);
                Assert.AreEqual(MessagesPerBatch * BatchesPerRound, delivered, "every batch is drained at once");

                var rounds = new AllocationRounds();
                if (!meter.IsPrecise)
                {
                    yield return null;
                    for (var i = 0; i < Rounds; i++)
                    {
                        yield return null;
                        rounds.AddIdleFrame(meter.Allocated);
                    }
                }

                for (var round = 0; round < Rounds; round++)
                {
                    yield return null;
                    meter.Begin();
                    RunRound(fake, message, dispatcher);
                    meter.End();
                    yield return null;
                    rounds.AddRound(meter.Allocated, MessagesPerBatch * BatchesPerRound);
                }

                TestContext.Out.WriteLine("counter=" + meter.Name + " " + rounds.Describe());
                if (rounds.Judge(0) == AllocationVerdict.Unresolved)
                {
                    TestRequirements.IgnoreEnvironment(
                        "Other work in the measured frames hides what a dispatched message allocates. " +
                        rounds.Describe());
                }

                ReliabilityBudgets.Current.AssertWithin(
                    "websocket.bridge_message_allocated", rounds.BytesPerUnit, 0, "bytes");
            }
            finally
            {
                MainThreadDispatcher.Configure(defaults);
                bridge.Dispose();
            }
        }

        private static void RunRound(
            ScriptedWebSocketClient client,
            WebSocketMessage message,
            MainThreadDispatcher dispatcher)
        {
            for (var batch = 0; batch < BatchesPerRound; batch++)
            {
                for (var i = 0; i < MessagesPerBatch; i++)
                    client.EmitMessage(message);
                dispatcher.DrainQueueWithinFrameBudget();
            }
        }
    }
}
