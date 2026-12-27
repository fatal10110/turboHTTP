using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1112: the main-thread bridge takes its own hold on a message that its client releases when the handlers return
    /// (<see cref="WebSocketConnectionOptions.DeliverPooledMessages"/>). These paths dispatch nothing, so they need no
    /// engine; the dispatched ones are in <c>UnityWebSocketPooledDeliveryTests</c>.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketBridgePooledHoldTests
    {
        private const int PayloadSize = 1000;

        private InMemoryWebSocketPeer _peer;
        private WebSocketClient _client;
        private long _baseline;

        [SetUp]
        public void SetUp()
        {
            _peer = new InMemoryWebSocketPeer();
            _client = new WebSocketClient(_peer);
            PoolLeakCheck.DrainFinalizers(); // the pool counters are process-wide (#1988)
            _baseline = ActiveCount;
        }

        [TearDown]
        public void TearDown()
        {
            _client.Dispose();
            _peer.Dispose();
        }

        [Test]
        public void HeldMessages_OutliveTheClientsRelease_AndGoBackOnceOnDispose()
        {
            var bridge = new UnityWebSocketBridge(_client, bufferMessagesUntilSubscribed: true);
            Pump(messages: 3);
            Assert.AreEqual(3, bridge.PendingMessageCount);
            Assert.AreEqual(_baseline + 3, ActiveCount, "the bridge owns the held buffers");

            bridge.Dispose();
            Assert.AreEqual(_baseline, ActiveCount);
        }

        [Test]
        public void HeldMessages_PastTheBound_AreReleasedOldestFirst()
        {
            using var bridge = new UnityWebSocketBridge(_client, bufferMessagesUntilSubscribed: true);
            int dropped = 0;
            bridge.OnMessageDropped += () => dropped++;
            Pump(UnityWebSocketBridge.MaxPendingMessages + 2);

            Assert.AreEqual(2, dropped);
            Assert.AreEqual(_baseline + UnityWebSocketBridge.MaxPendingMessages, ActiveCount);
        }

        [Test]
        public void HeldMessages_EndedByAPullReceive_AreReleasedAndReported()
        {
            using var bridge = new UnityWebSocketBridge(_client, bufferMessagesUntilSubscribed: true);
            int dropped = 0;
            bridge.OnMessageDropped += () => dropped++;
            Pump(messages: 2);

            // The client never connected, so the receive itself is refused after the hold ended.
            AssertAsync.ThrowsAsync<InvalidOperationException>(async () => await bridge.ReceiveAsync());

            Assert.AreEqual(2, dropped, "in this mode the pull queue does not have them");
            Assert.AreEqual(0, bridge.PendingMessageCount);
            Assert.AreEqual(_baseline, ActiveCount);
        }

        [Test]
        public void BridgeWithoutSubscriber_LeavesTheMessageToTheClientsOtherHandlers()
        {
            using var bridge = new UnityWebSocketBridge(_client);
            int length = 0;
            _client.OnMessage += message => length = message.Data.Length;
            Pump(messages: 1);

            Assert.AreEqual(PayloadSize, length);
            Assert.AreEqual(_baseline, ActiveCount);
        }

        private static long ActiveCount => ByteArrayPool.GetDiagnostics().ActiveCount;

        /// <summary>Runs the client's own pump on this thread: the source completes synchronously.</summary>
        private void Pump(int messages)
        {
            int produced = 0;
            var pump = _client.Receiver.PumpAsync(
                _ => produced++ < messages
                    ? new ValueTask<WebSocketMessage>(new WebSocketMessage(
                        WebSocketMessageType.Binary, ByteArrayPool.Rent(PayloadSize), PayloadSize, text: null))
                    : throw new WebSocketException(WebSocketError.ConnectionClosed, "end"),
                WebSocketMessageQueue.Create(new WebSocketConnectionOptions()),
                deliverPooledMessages: true,
                onMessageReceived: null,
                CancellationToken.None);
            Assert.IsTrue(pump.IsCompleted);
        }
    }
}
