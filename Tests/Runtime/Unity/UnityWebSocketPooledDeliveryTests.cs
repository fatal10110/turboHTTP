using System;
using System.Collections;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1112: a message the client releases when its handlers return (<c>DeliverPooledMessages</c>) stays owned by the
    /// bridge until the main-thread handler returned, and its buffer goes back to the pool exactly once. The paths that
    /// dispatch nothing are in <c>WebSocketBridgePooledHoldTests</c>, which needs no engine.
    /// </summary>
    public class UnityWebSocketPooledDeliveryTests
    {
        private const int PayloadSize = 1000;
        private const float WaitBoundSeconds = 10f;
        private const string HandlerError = "pooled handler failed";

        private ScriptedWebSocketClient _client;
        private long _baseline;

        [SetUp]
        public void SetUp()
        {
            _ = MainThreadDispatcher.Instance;
            _client = new ScriptedWebSocketClient();
            PoolLeakCheck.DrainFinalizers(); // the pool counters are process-wide (#1988)
            _baseline = ActiveCount;
        }

        [UnityTest]
        public IEnumerator Bridge_KeepsTheBufferUntilTheMainThreadHandlerReturned()
        {
            return DeliverOne(handlerThrows: false);
        }

        [UnityTest]
        public IEnumerator Bridge_ThrowingMainThreadHandler_ReleasesTheBufferOnce()
        {
            return DeliverOne(handlerThrows: true);
        }

        private IEnumerator DeliverOne(bool handlerThrows)
        {
            using var bridge = new UnityWebSocketBridge(_client);
            byte[] seen = null;
            byte lastByte = 0;
            long activeInHandler = 0;
            WebSocketMessage delivered = null;
            bridge.OnMessage += message =>
            {
                delivered = message;
                activeInHandler = ActiveCount;
                Assert.IsTrue(MemoryMarshal.TryGetArray(message.Data, out var data));
                seen = data.Array;
                lastByte = message.Data.Span[PayloadSize - 1];
                if (handlerThrows)
                    throw new InvalidOperationException(HandlerError);
            };

            // The failed handler is logged after the buffer went back.
            int logged = 0;
            Application.LogCallback onLog = (condition, stackTrace, type) =>
            {
                if (type == LogType.Exception && condition.Contains(HandlerError))
                    Interlocked.Increment(ref logged);
            };
            Application.logMessageReceivedThreaded += onLog;
            if (handlerThrows)
                LogAssert.Expect(LogType.Exception, new Regex(HandlerError));

            var array = EmitLikeTheClient();
            Assert.IsNull(delivered, "the handler runs later, on the main thread");
            Assert.AreEqual(_baseline + 1, ActiveCount, "the bridge holds the buffer after the client released it");

            yield return WaitFor(() => delivered != null && ActiveCount == _baseline &&
                (!handlerThrows || Volatile.Read(ref logged) != 0));
            Application.logMessageReceivedThreaded -= onLog;

            Assert.IsNotNull(delivered);
            Assert.AreSame(array, seen, "no copy");
            Assert.AreEqual(7, lastByte);
            Assert.AreEqual(_baseline + 1, activeInHandler);
            Assert.AreEqual(_baseline, ActiveCount, "returned once");
            Assert.IsTrue(delivered.Data.IsEmpty, "released after the handler");
        }

        [UnityTest]
        public IEnumerator Bridge_HoldBeforeSubscription_DeliversValidData()
        {
            using var bridge = new UnityWebSocketBridge(_client, bufferMessagesUntilSubscribed: true);
            EmitLikeTheClient();
            Assert.AreEqual(1, bridge.PendingMessageCount);
            Assert.AreEqual(_baseline + 1, ActiveCount);

            int length = 0;
            bridge.OnMessage += message => length = message.Data.Length;
            yield return WaitFor(() => length != 0 && ActiveCount == _baseline);

            Assert.AreEqual(PayloadSize, length);
            Assert.AreEqual(_baseline, ActiveCount);
        }

        private static long ActiveCount => ByteArrayPool.GetDiagnostics().ActiveCount;

        /// <summary>Raises OnMessage with a pooled message and disposes it after the handlers, like the client's pump.</summary>
        private byte[] EmitLikeTheClient()
        {
            var array = ByteArrayPool.Rent(PayloadSize);
            array[PayloadSize - 1] = 7;
            using var message = new WebSocketMessage(WebSocketMessageType.Binary, array, PayloadSize, text: null)
            {
                IsReleasedAfterHandlers = true
            };
            _client.EmitMessage(message);
            return array;
        }

        private static IEnumerator WaitFor(Func<bool> condition)
        {
            // Bounded in time: worker-thread continuations can take any number of frames (#411).
            float deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
            while (Time.realtimeSinceStartup < deadline && !condition())
                yield return null;
        }
    }
}
