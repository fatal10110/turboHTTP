using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1101: <see cref="WebSocketClient"/> and <see cref="ResilientWebSocketClient"/> share one receive front end,
    /// so a pull consumer sees the same behavior on both: InvalidOperationException before ConnectAsync and the
    /// peer's close code after a server close. #1099: a client holds one delivery queue, so a stalled pull consumer
    /// buffers at most ReceiveQueueMaxBytes plus the one message the connection hands off to it.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketReceiveFrontEndTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/receive-front-end");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        public enum ClientKind
        {
            Plain,
            Resilient
        }

        [Test]
        public void ReceiveAsync_BeforeConnect_ThrowsInvalidOperation([Values] ClientKind kind)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = CreateClient(kind, peer);

                try
                {
                    using var message = await client.ReceiveAsync().ConfigureAwait(false);
                    Assert.Fail("ReceiveAsync before ConnectAsync returned a message.");
                }
                catch (InvalidOperationException)
                {
                    // Expected: a usage error, not a NullReferenceException.
                }
            });
        }

        [Test]
        public void ReceiveAsync_AfterServerClose4001_ReportsCloseCodeAndReason([Values] ClientKind kind)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = CreateClient(kind, peer);
                var closed = new TaskCompletionSource<WebSocketCloseCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnClosed += (code, _) => closed.TrySetResult(code);

                await client.ConnectAsync(
                        TestUri, new WebSocketConnectionOptions().AllowLoopbackCleartext(), CancellationToken.None)
                    .ConfigureAwait(false);

                // Server close frame (unmasked): code 4001 (0x0FA1), reason "bye".
                await peer.SendRawAsync(new byte[] { 0x88, 0x05, 0x0F, 0xA1, (byte)'b', (byte)'y', (byte)'e' })
                    .ConfigureAwait(false);

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(closed.Task, Guard,
                    "The peer's close frame was not processed.").ConfigureAwait(false);
                Assert.AreEqual((WebSocketCloseCode)4001, closed.Task.Result);

                using var timeout = new CancellationTokenSource(Guard);
                WebSocketException error = null;
                try
                {
                    using var message = await client.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    Assert.Fail("Expected ConnectionClosed after the peer's close, got a message.");
                }
                catch (WebSocketException ex)
                {
                    error = ex;
                }

                Assert.IsNotNull(error, "Expected a WebSocketException after the peer's close.");
                Assert.AreEqual(WebSocketError.ConnectionClosed, error.Error);
                Assert.AreEqual((WebSocketCloseCode)4001, error.CloseCode, "The pull consumer lost the close code.");
                Assert.AreEqual("bye", error.CloseReason);
            });
        }

        [Test]
        public void StalledPullConsumer_BuffersOneBudgetPlusHandOff_ThenReceivesEveryMessage([Values] ClientKind kind)
        {
            AssertAsync.Run(async () =>
            {
                const int MessageSize = 100;
                const int BudgetMessages = 10;
                const int Budget = MessageSize * BudgetMessages;
                const int MessageCount = 30;

                using var peer = new InMemoryWebSocketPeer();
                await using var client = CreateClient(kind, peer);

                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 100);
                options.ReceiveQueueMaxBytes = Budget;
                await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

                for (int i = 0; i < MessageCount; i++)
                {
                    var payload = new byte[MessageSize];
                    payload[0] = (byte)i;
                    await peer.SendFrameAsync(WebSocketOpcode.Binary, payload, fin: true).ConfigureAwait(false);
                }

                // Nobody pulls: the delivery queue fills to the byte budget, then the read loop parks.
                var receiver = GetReceiver(client);
                await WebSocketCloseSemanticsTests.WaitUntilAsync(
                    () => receiver.QueuedBytes >= Budget && (GetConnection(client)?.IsReceiveLoopParked ?? false),
                    "The delivery queue never filled to the byte budget with the read loop parked.").ConfigureAwait(false);

                var connection = GetConnection(client);
                long total = receiver.QueuedBytes + connection.ReceiveQueueBytes;
                Assert.AreEqual(Budget, receiver.QueuedBytes, "The delivery queue exceeded ReceiveQueueMaxBytes.");
                Assert.LessOrEqual(connection.ReceiveQueueCount, 1,
                    "The connection buffers messages beyond the one-message hand-off.");
                Assert.LessOrEqual(total, Budget + MessageSize,
                    "A stalled consumer buffers more than one receive budget (plus the hand-off message).");

                // Lossless and in order once the consumer pulls again.
                using var timeout = new CancellationTokenSource(Guard);
                for (int i = 0; i < MessageCount; i++)
                {
                    using var message = await client.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    Assert.AreEqual(MessageSize, message.Length);
                    Assert.AreEqual((byte)i, message.Data.Span[0], "Message " + i + " was lost or reordered.");
                }
            });
        }

        private static IWebSocketClient CreateClient(ClientKind kind, IWebSocketTransport transport)
        {
            return kind == ClientKind.Plain
                ? (IWebSocketClient)new WebSocketClient(transport)
                : new ResilientWebSocketClient(transport);
        }

        private static WebSocketReceiveFrontEnd GetReceiver(IWebSocketClient client)
        {
            return client is WebSocketClient plain
                ? plain.Receiver
                : ((ResilientWebSocketClient)client).Receiver;
        }

        private static WebSocketConnection GetConnection(IWebSocketClient client)
        {
            return client is WebSocketClient plain
                ? plain.Connection
                : ((ResilientWebSocketClient)client).CurrentConnection;
        }
    }
}
