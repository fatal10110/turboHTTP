#if NETCOREAPP
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using TurboHTTP.Tests.WebSocket;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// What one fire-and-forget main-thread dispatch allocates from the raising call to the drained callback (#969).
    /// The engine-free harness only: the dispatcher object is created without running a constructor, and the raising
    /// thread is not the recorded main thread, so no native engine call is made. The budget on the live dispatcher is
    /// <c>UnityWebSocketBridgeAllocationTests</c>.
    /// </summary>
    [TestFixture]
    public sealed class MainThreadDispatchAllocationTests
    {
        private object _savedInstance;
        private object _savedState;
        private object _savedMainThreadId;
        private MainThreadDispatcher _dispatcher;
        private InMemoryWebSocketPeer _peer;
        private UnityWebSocketBridge _bridge;
        private Action<WebSocketMessage> _raiseMessage;

        [SetUp]
        public void SetUp()
        {
            _savedInstance = Field("_instance").GetValue(null);
            _savedState = Field("_state").GetValue(null);
            _savedMainThreadId = Field("_mainThreadManagedId").GetValue(null);

            _dispatcher = (MainThreadDispatcher)RuntimeHelpers.GetUninitializedObject(typeof(MainThreadDispatcher));
            Field("_instance").SetValue(null, _dispatcher);
            Field("_state").SetValue(null, (int)MainThreadDispatcherLifecycleState.Ready);
            Field("_mainThreadManagedId").SetValue(null, int.MaxValue);

            _peer = new InMemoryWebSocketPeer();
            _bridge = new UnityWebSocketBridge(new WebSocketClient(_peer));

            // The handler the bridge subscribes to its client, called without a client's own receive cost.
            var handler = typeof(UnityWebSocketBridge).GetMethod(
                "HandleMessage", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(handler);
            _raiseMessage = (Action<WebSocketMessage>)handler.CreateDelegate(typeof(Action<WebSocketMessage>), _bridge);
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            _peer.Dispose();
            Field("_mainThreadManagedId").SetValue(null, _savedMainThreadId);
            Field("_state").SetValue(null, _savedState);
            Field("_instance").SetValue(null, _savedInstance);
        }

        [Test]
        public void BridgeMessage_AllocatesNothing()
        {
            int delivered = 0;
            _bridge.OnMessage += m => delivered += m.Length;
            var message = new WebSocketMessage(
                WebSocketMessageType.Binary, new byte[1], length: 1, text: null, returnToPool: false);

            var bytes = ThreadAllocations.PerRun(() =>
            {
                _raiseMessage(message);
                _dispatcher.DrainQueueWithinFrameBudget();
            });

            TestContext.Out.WriteLine("bridge_message bytes=" + bytes);
            Assert.Greater(delivered, 0);
            Assert.AreEqual(0, bytes);
        }

        // DeliverPooledMessages: the hold on the buffer is two objects per message (the second message and the
        // count of its holders); the dispatch adds nothing to them. Both sections also create the client's message.
        [Test]
        public void BridgeMessage_ReleasedAfterHandlers_AllocatesOnlyTheBufferHold()
        {
            int delivered = 0;
            _bridge.OnMessage += m => delivered += m.Length;
            var payload = new byte[1];

            WebSocketMessage Pooled() => new WebSocketMessage(
                WebSocketMessageType.Binary, payload, length: 1, text: null, returnToPool: false)
            {
                IsReleasedAfterHandlers = true
            };

            var hold = ThreadAllocations.PerRun(() =>
            {
                var message = Pooled();
                var shared = message.ShareBuffer();
                message.Dispose();
                shared.Dispose();
            });
            var bytes = ThreadAllocations.PerRun(() =>
            {
                var message = Pooled();
                _raiseMessage(message);
                message.Dispose();
                _dispatcher.DrainQueueWithinFrameBudget();
            });

            TestContext.Out.WriteLine("bridge_pooled_message bytes=" + bytes + " hold=" + hold);
            Assert.Greater(delivered, 0);
            Assert.AreEqual(hold, bytes);
        }

        [Test]
        public void Enqueue_AllocatesNothing()
        {
            int ran = 0;
            Action action = () => ran++;

            var bytes = ThreadAllocations.PerRun(() =>
            {
                MainThreadDispatcher.Enqueue(action);
                _dispatcher.DrainQueueWithinFrameBudget();
            });

            TestContext.Out.WriteLine("dispatcher_enqueue bytes=" + bytes);
            Assert.Greater(ran, 0);
            Assert.AreEqual(0, bytes);
        }

        private static FieldInfo Field(string name)
        {
            var field = typeof(MainThreadDispatcher).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(field, name);
            return field;
        }
    }
}
#endif
