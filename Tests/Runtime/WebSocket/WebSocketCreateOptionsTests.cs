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
    /// #1109: <see cref="WebSocketClient.Create"/> binds its options to the client, so
    /// <see cref="IWebSocketClient.ConnectAsync(Uri, CancellationToken)"/> connects with them. The peer answers
    /// with permessage-deflate, which a client that offered no compression rejects (RFC 7692 section 5), so a
    /// completed connect proves the bound compression option was offered.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketCreateOptionsTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/create-options");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        private const string DeflateResponse =
            "permessage-deflate; server_no_context_takeover; client_no_context_takeover";

        [Test]
        public void Create_CompressionAndReconnectPolicy_ConnectWithUriHonoursBoth()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new PeerPerConnectTransport(DeflateResponse);
                var options = new WebSocketConnectionOptions().AllowLoopbackCleartext()
                    .WithRequiredCompression()
                    .WithReconnection(new WebSocketReconnectPolicy(
                        maxRetries: 3,
                        initialDelay: TimeSpan.FromMilliseconds(1),
                        maxDelay: TimeSpan.FromMilliseconds(1),
                        backoffMultiplier: 1.0,
                        jitterFactor: 0.0));

                await using var client = WebSocketClient.Create(options, transport);
                Assert.IsInstanceOf<ResilientWebSocketClient>(client, "An enabled reconnect policy creates a ResilientWebSocketClient.");
                var reconnectEvents = client as IWebSocketReconnectEvents;
                Assert.IsNotNull(reconnectEvents, "The reconnect events are available without the concrete type (#946).");

                var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                reconnectEvents.OnReconnected += () => reconnected.TrySetResult(true);

                // Later changes to the caller's options do not reach the bound copy.
                options.ReconnectPolicy = WebSocketReconnectPolicy.None;

                await client.ConnectAsync(TestUri, CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(WebSocketState.Open, client.State);

                // 1001 Going Away: the bound policy reconnects, with compression offered again (peer 1).
                await transport.Peer(0).SendFrameAsync(WebSocketOpcode.Close, new byte[] { 0x03, 0xE9 }, fin: true)
                    .ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(reconnected.Task, Guard,
                    "The reconnect policy bound by Create was not applied.").ConfigureAwait(false);

                Assert.AreEqual(2, transport.ConnectCount);
                await transport.Peer(1).SendTextAsync("after-reconnect").ConfigureAwait(false);
                var receive = client.ReceiveAsync(CancellationToken.None).AsTask();
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(receive, Guard,
                    "The reconnected session did not deliver.").ConfigureAwait(false);
                using (var message = receive.Result)
                    Assert.AreEqual("after-reconnect", message.Text);
            });
        }

        [Test]
        public void Create_CompressionWithoutReconnect_ConnectWithUriNegotiatesCompression()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new PeerPerConnectTransport(DeflateResponse);
                await using var client = WebSocketClient.Create(
                    new WebSocketConnectionOptions().AllowLoopbackCleartext().WithRequiredCompression(),
                    transport);
                Assert.IsInstanceOf<WebSocketClient>(client);

                await client.ConnectAsync(TestUri, CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(WebSocketState.Open, client.State);

                await transport.Peer(0).SendTextAsync("compressed-session").ConfigureAwait(false);
                using var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual("compressed-session", message.Text);
            });
        }

        [Test]
        public void Create_ExplicitConnectOptions_ReplaceBoundOptions()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new PeerPerConnectTransport(DeflateResponse);
                await using var client = WebSocketClient.Create(
                    new WebSocketConnectionOptions().AllowLoopbackCleartext().WithRequiredCompression(),
                    transport);

                // Options passed to ConnectAsync win: no compression offered, so the deflate answer is rejected.
                var error = AssertAsync.ThrowsAsync<WebSocketException>(async () =>
                    await client.ConnectAsync(
                            TestUri, new WebSocketConnectionOptions().AllowLoopbackCleartext(), CancellationToken.None)
                        .ConfigureAwait(false));
                Assert.AreEqual(WebSocketError.ExtensionNegotiationFailed, error.Error, error.ToString());
                Assert.AreNotEqual(WebSocketState.Open, client.State, error.Message);
            });
        }

        private sealed class PeerPerConnectTransport : IWebSocketTransport
        {
            private readonly object _gate = new object();
            private readonly List<InMemoryWebSocketPeer> _peers = new List<InMemoryWebSocketPeer>();
            private readonly string _extensionsHeader;

            public PeerPerConnectTransport(string extensionsHeader)
            {
                _extensionsHeader = extensionsHeader;
            }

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
                var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = _extensionsHeader };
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
