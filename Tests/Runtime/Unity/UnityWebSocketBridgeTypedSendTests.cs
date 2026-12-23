using System;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Tests.WebSocket;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>#1114: a typed text send through the bridge puts the serializer's UTF-8 bytes on the wire unchanged.</summary>
    public class UnityWebSocketBridgeTypedSendTests
    {
        // Guard only: a failing test ends here instead of hanging.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [Test]
        public void TypedTextSend_ReachesTheWireUnchanged()
        {
            _ = MainThreadDispatcher.Instance;
            const string text = "a\u00E9\u20AC\U0001F600";

            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var client = new WebSocketClient(peer);
                await client.ConnectAsync(
                    new Uri("ws://localhost/bridge-typed-send"),
                    WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4),
                    CancellationToken.None).ConfigureAwait(false);
                using var bridge = new UnityWebSocketBridge(client);

                await bridge.SendAsync(text, RawStringSerializer.Instance).ConfigureAwait(false);

                var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Text, frame.Opcode);
                CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(text), frame.Payload);
            });
        }
    }
}
