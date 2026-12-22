using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Session lifecycle of <see cref="ResilientWebSocketClient"/>: a new ConnectAsync never shares state with the
    /// previous session's pump or reconnect loop (#1100), a reconnect loop that faults still ends the session
    /// (#1104), and a send without an open connection is a usage error only before the first connect (#1113).
    /// </summary>
    [TestFixture]
    public sealed class ResilientClientLifecycleTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/resilient-lifecycle");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // 1001 Going Away: a close code the default policy reconnects on.
        private static readonly byte[] GoingAwayPayload = { 0x03, 0xE9 };

        [Test]
        public void AbortThenConnect_PreviousPumpNeverReconnectsOrTearsDownNewConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new PeerPerConnectTransport();
                await using var client = new ResilientWebSocketClient(transport);
                using var releasePump = new ManualResetEventSlim(false);

                int reconnecting = 0, closed = 0, errors = 0, messages = 0;
                client.OnReconnecting += (_, __) => Interlocked.Increment(ref reconnecting);
                client.OnClosed += (_, __) => Interlocked.Increment(ref closed);
                client.OnError += _ => Interlocked.Increment(ref errors);

                // The first message parks the first connection's pump inside OnMessage, so it observes the abort
                // only after the next ConnectAsync has started: the interleaving the issue describes.
                var pumpParked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnMessage += _ =>
                {
                    if (Interlocked.Increment(ref messages) != 1)
                        return;

                    pumpParked.TrySetResult(true);
                    releasePump.Wait(Guard);
                };

                var options = CreateOptions(maxRetries: 3, delay: TimeSpan.FromMilliseconds(1));
                await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

                await transport.Peer(0).SendTextAsync("first").ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(pumpParked.Task, Guard,
                    "The first message never reached OnMessage.").ConfigureAwait(false);

                client.Abort();
                var connect = client.ConnectAsync(TestUri, options, CancellationToken.None);
                releasePump.Set();
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(connect, Guard,
                    "ConnectAsync after Abort did not complete.").ConfigureAwait(false);

                Assert.AreEqual(0, Volatile.Read(ref reconnecting),
                    "The aborted connection's pump started a reconnect against the new session.");
                Assert.AreEqual(0, Volatile.Read(ref errors), "The aborted connection's pump raised OnError.");
                Assert.AreEqual(1, Volatile.Read(ref closed), "Only Abort may raise OnClosed.");
                Assert.AreEqual(2, transport.ConnectCount, "The new connection was torn down and replaced.");
                Assert.AreEqual(WebSocketState.Open, client.State);

                // The new session's connection and queue are intact.
                await transport.Peer(1).SendTextAsync("second").ConfigureAwait(false);
                var receive = client.ReceiveAsync(CancellationToken.None).AsTask();
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(receive, Guard,
                    "The new session's receive queue did not deliver.").ConfigureAwait(false);
                using (var message = receive.Result)
                    Assert.AreEqual("second", message.Text);

                await client.SendAsync("ping-new", CancellationToken.None).ConfigureAwait(false);
            });
        }

        [Test]
        public void DuringReconnectBackoff_ConnectThrowsAndSendThrowsConnectionClosed()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new PeerPerConnectTransport();
                await using var client = new ResilientWebSocketClient(transport);

                // #1113: before the first connect a send is a usage error.
                AssertAsync.ThrowsAsync<InvalidOperationException>(async () =>
                    await client.SendAsync("not-connected", CancellationToken.None).ConfigureAwait(false));

                var reconnecting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnReconnecting += (_, __) => reconnecting.TrySetResult(true);

                // A long backoff holds the loop in its delay; CloseAsync below cancels it.
                var options = CreateOptions(maxRetries: 1, delay: TimeSpan.FromMinutes(10));
                await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

                await transport.Peer(0).SendFrameAsync(WebSocketOpcode.Close, GoingAwayPayload, fin: true)
                    .ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(reconnecting.Task, Guard,
                    "The reconnect loop did not start.").ConfigureAwait(false);
                Assert.AreEqual(WebSocketState.Connecting, client.State);

                // #1100: a running reconnect loop owns the session.
                AssertAsync.ThrowsAsync<InvalidOperationException>(async () =>
                    await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false), Guard);

                // #1113: the reconnect window is a network outcome with the close status, not a usage error.
                var text = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.SendAsync("during-backoff", CancellationToken.None).ConfigureAwait(false));
                Assert.AreEqual(WebSocketError.ConnectionClosed, text.Error);
                Assert.AreEqual(WebSocketCloseCode.GoingAway, text.CloseCode);

                var binary = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.SendAsync(new byte[] { 1 }, CancellationToken.None).ConfigureAwait(false));
                Assert.AreEqual(WebSocketError.ConnectionClosed, binary.Error);

                await client.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None)
                    .ConfigureAwait(false);

                // #1113: after the caller's close the session stays a closed one.
                var afterClose = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.SendAsync("after-close", CancellationToken.None).ConfigureAwait(false));
                Assert.AreEqual(WebSocketError.ConnectionClosed, afterClose.Error);
                Assert.AreEqual(WebSocketCloseCode.NormalClosure, afterClose.CloseCode);
                Assert.AreEqual(1, transport.ConnectCount, "CloseAsync must stop the pending reconnect.");
            });
        }

        [Test]
        public void ReconnectLoopFault_CompletesQueueAndRaisesClosed()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new PeerPerConnectTransport();
                await using var client = new ResilientWebSocketClient(transport);

                var closed = new TaskCompletionSource<WebSocketCloseCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnClosed += (code, _) => closed.TrySetResult(code);

                // The close-code predicate throws inside the loop's ShouldReconnect check: an unexpected fault the
                // loop does not handle itself. (A delay above Task.Delay's limit no longer reaches the loop: the
                // policy rejects it, #1142.)
                var options = new WebSocketConnectionOptions().AllowLoopbackCleartext()
                    .WithReconnection(new WebSocketReconnectPolicy(
                    maxRetries: 1,
                    initialDelay: TimeSpan.FromMilliseconds(1),
                    maxDelay: TimeSpan.FromMilliseconds(1),
                    backoffMultiplier: 1.0,
                    jitterFactor: 0.0,
                    reconnectOnCloseCode: _ => throw new InvalidOperationException("Injected reconnect-loop fault.")));
                await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

                var receive = client.ReceiveAsync(CancellationToken.None).AsTask();
                await transport.Peer(0).SendFrameAsync(WebSocketOpcode.Close, GoingAwayPayload, fin: true)
                    .ConfigureAwait(false);

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(closed.Task, Guard,
                    "A faulted reconnect loop left the session without OnClosed.").ConfigureAwait(false);
                Assert.AreEqual(WebSocketCloseCode.GoingAway, closed.Task.Result);

                var receiveError = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await receive.ConfigureAwait(false), Guard);
                Assert.AreEqual(WebSocketError.ConnectionClosed, receiveError.Error);
                Assert.AreNotEqual(WebSocketState.Connecting, client.State, "The faulted loop was not released.");
            });
        }

        private static WebSocketConnectionOptions CreateOptions(int maxRetries, TimeSpan delay)
        {
            return new WebSocketConnectionOptions().AllowLoopbackCleartext()
                .WithReconnection(new WebSocketReconnectPolicy(
                maxRetries: maxRetries,
                initialDelay: delay,
                maxDelay: delay,
                backoffMultiplier: 1.0,
                jitterFactor: 0.0));
        }

        private sealed class PeerPerConnectTransport : IWebSocketTransport
        {
            private readonly object _gate = new object();
            private readonly List<InMemoryWebSocketPeer> _peers = new List<InMemoryWebSocketPeer>();

            public int ConnectCount
            {
                get
                {
                    lock (_gate)
                        return _peers.Count;
                }
            }

            public InMemoryWebSocketPeer Peer(int index)
            {
                lock (_gate)
                    return _peers[index];
            }

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                var peer = new InMemoryWebSocketPeer();
                lock (_gate)
                    _peers.Add(peer);
                return peer.ConnectAsync(uri, options, ct);
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    foreach (var peer in _peers)
                        peer.Dispose();
                    _peers.Clear();
                }
            }
        }
    }
}
