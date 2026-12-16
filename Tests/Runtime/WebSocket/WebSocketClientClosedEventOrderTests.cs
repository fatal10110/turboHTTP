using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1336: OnClosed follows the last OnMessage of a connection, and is still raised exactly once when the
    /// listener cannot reach its end (a pull-queue wait), on Abort and on a failed connect.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketClientClosedEventOrderTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/closed-order");
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        [Test]
        public void LastHandlerRemovedAfterDeferredClose_RaisesOnClosed()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                using var connectionClosed = new ManualResetEventSlim(false);
                var events = new ConcurrentQueue<string>();
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                Action<WebSocketMessage> handler = null;
                handler = message =>
                {
                    using (message)
                    {
                        if (message.Text == "m1")
                        {
                            // m2 waits in the connection's hand-off; the Closed transition deferred OnClosed to the
                            // listener, which then takes m2 in pull mode and finds the delivery queue full (m0, m1).
                            if (!connectionClosed.Wait(Timeout))
                                events.Enqueue("no-closed-transition");

                            client.OnMessage -= handler;
                        }

                        events.Enqueue(message.Text);
                    }
                };
                client.OnMessage += handler;
                client.OnClosed += (_, __) =>
                {
                    events.Enqueue("closed");
                    closed.TrySetResult(true);
                };

                await client.ConnectAsync(
                        TestUri, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 2), CancellationToken.None)
                    .ConfigureAwait(false);
                SignalOnConnectionClosed(client, connectionClosed);

                await peer.SendManyTextAsync(3).ConfigureAwait(false);
                await peer.SendFrameAsync(WebSocketOpcode.Close, new byte[] { 0x03, 0xE8 }, fin: true)
                    .ConfigureAwait(false);

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                        closed.Task, Timeout, "OnClosed was not raised after the last handler was removed.")
                    .ConfigureAwait(false);

                CollectionAssert.AreEqual(new[] { "m0", "m1", "closed" }, events.ToArray());
            });
        }

        [Test]
        public void HandlerAddedWhileListenerWaitsOnFullPullQueue_RaisesOnClosed()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnClosed += (_, __) => closed.TrySetResult(true);

                await client.ConnectAsync(
                        TestUri, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 1), CancellationToken.None)
                    .ConfigureAwait(false);

                // Pull mode: m0 fills the delivery queue, the listener waits to enqueue m1.
                await peer.SendManyTextAsync(2).ConfigureAwait(false);
                await WaitUntilAsync(
                        () => WaitingWriters(client) == 1,
                        "The listener did not wait on the full pull queue.")
                    .ConfigureAwait(false);

                client.OnMessage += message => message.Dispose();
                await peer.SendFrameAsync(WebSocketOpcode.Close, new byte[] { 0x03, 0xE8 }, fin: true)
                    .ConfigureAwait(false);

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                        closed.Task, Timeout, "OnClosed waited for a listener blocked on the pull queue.")
                    .ConfigureAwait(false);
            });
        }

        [Test]
        public void Abort_WhileListenerInsideOnMessage_RaisesOnClosedBeforeReturningAndOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var client = new WebSocketClient(peer);
                using var release = new ManualResetEventSlim(false);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int closedCount = 0;
                client.OnMessage += message =>
                {
                    using (message)
                    {
                        entered.TrySetResult(true);
                        release.Wait(Timeout);
                    }
                };
                client.OnClosed += (_, __) => Interlocked.Increment(ref closedCount);

                try
                {
                    await client.ConnectAsync(
                            TestUri, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 2), CancellationToken.None)
                        .ConfigureAwait(false);
                    await peer.SendTextAsync("m0").ConfigureAwait(false);
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                            entered.Task, Timeout, "OnMessage was not raised.")
                        .ConfigureAwait(false);

                    client.Abort();
                    Assert.AreEqual(1, Volatile.Read(ref closedCount), "Abort returned before OnClosed was raised.");
                }
                finally
                {
                    release.Set();
                    // Dispose awaits the listener, whose end is the gate's other party.
                    await client.DisposeAsync().ConfigureAwait(false);
                }

                Assert.AreEqual(1, Volatile.Read(ref closedCount), "OnClosed was raised more than once.");
            });
        }

        [Test]
        public void FailedConnect_WithOnMessageHandler_RaisesOnClosedOnce()
        {
            AssertAsync.Run(async () =>
            {
                await using var client = new WebSocketClient(new FailingTransport());
                int closedCount = 0;
                client.OnMessage += message => message.Dispose();
                client.OnClosed += (_, __) => Interlocked.Increment(ref closedCount);

                Exception error = null;
                try
                {
                    await client.ConnectAsync(
                            TestUri, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 2), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                Assert.IsNotNull(error, "ConnectAsync should have failed.");
                Assert.AreEqual(1, Volatile.Read(ref closedCount), "A failed connect must raise OnClosed once.");
            });
        }

        private static void SignalOnConnectionClosed(WebSocketClient client, ManualResetEventSlim signal)
        {
            // Subscribed after the client's own handler, so it runs after the client has seen the transition.
            client.Connection.StateChanged += (_, state) =>
            {
                if (state == WebSocketState.Closed)
                    signal.Set();
            };
        }

        private static int WaitingWriters(WebSocketClient client)
        {
            var queue = client.Receiver.Queue;
            var field = queue.GetType().GetField("_waitingWriters", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "BoundedAsyncQueue._waitingWriters was renamed.");
            return (int)field.GetValue(queue);
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, string message)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate())
            {
                if (deadline.Elapsed > Timeout)
                    Assert.Fail(message);

                // Polling a state predicate under a deadline, not a sleep used as synchronization.
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        private sealed class FailingTransport : IWebSocketTransport
        {
            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                return Task.FromException<Stream>(new IOException("connect refused (test)"));
            }

            public void Dispose()
            {
            }
        }
    }
}
