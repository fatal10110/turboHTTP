using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1570: who disposes an <see cref="IWebSocketTransport"/>. A transport the client obtained from
    /// <see cref="WebSocketTransportFactory"/> serves one connect and is disposed by the client exactly once; a
    /// transport the caller supplied is never disposed by the client, on any path.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketTransportLifetimeTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/transport-lifetime");
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        private readonly List<TrackingTransport> _created = new List<TrackingTransport>();

        // The index of the factory transport whose connect fails; -1: none.
        private int _failingIndex;

        // Runs inside the factory call, before it returns its transport; null: nothing.
        private Action _duringCreate;

        [SetUp]
        public void SetUp()
        {
            _created.Clear();
            _failingIndex = -1;
            _duringCreate = null;
            WebSocketTransportFactory.Register(_ =>
            {
                _duringCreate?.Invoke();
                lock (_created)
                {
                    var transport = new TrackingTransport { FailConnect = _created.Count == _failingIndex };
                    _created.Add(transport);
                    return transport;
                }
            });
        }

        [TearDown]
        public void TearDown()
        {
            WebSocketTransportFactory.Reset();
            RawSocketWebSocketTransport.EnsureRegistered();
            foreach (var transport in _created)
                transport.ClosePeers();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FactoryTransport_ServesOneConnect_DisposedAtNextConnectAndClientDispose(bool disposeAsync)
        {
            AssertAsync.Run(async () =>
            {
                var client = new WebSocketClient();
                try
                {
                    await ConnectAsync(client).ConfigureAwait(false);
                    CollectionAssert.AreEqual(new[] { 0 }, FactoryDisposals());

                    await CloseAsync(client).ConfigureAwait(false);
                    await ConnectAsync(client).ConfigureAwait(false);
                    CollectionAssert.AreEqual(new[] { 1, 0 }, FactoryDisposals(),
                        "The second connect takes a new transport and releases the first.");
                }
                finally
                {
                    await DisposeAsync(client, disposeAsync).ConfigureAwait(false);
                }

                CollectionAssert.AreEqual(new[] { 1, 1 }, FactoryDisposals());
                CollectionAssert.AreEqual(new[] { 1, 1 }, FactoryConnects());
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FactoryTransport_ConnectFails_DisposedOnceBeforeConnectAsyncThrows(bool disposeAsync)
        {
            AssertAsync.Run(async () =>
            {
                _failingIndex = 0;
                var client = new WebSocketClient();
                try
                {
                    AssertAsync.ThrowsAsync<WebSocketException>(() => ConnectAsync(client));
                    CollectionAssert.AreEqual(new[] { 1 }, FactoryDisposals());
                }
                finally
                {
                    await DisposeAsync(client, disposeAsync).ConfigureAwait(false);
                }

                CollectionAssert.AreEqual(new[] { 1 }, FactoryDisposals());
            });
        }

        [Test]
        public void FactoryTransport_ClientDisposedWhileConnectCreatesIt_DisposedOnceAndNotUsed()
        {
            AssertAsync.Run(async () =>
            {
                var client = new WebSocketClient();
                // Dispose completes before the client has the transport, so only the connect can release it.
                _duringCreate = client.Dispose;

                AssertAsync.ThrowsAsync<ObjectDisposedException>(() => ConnectAsync(client));

                CollectionAssert.AreEqual(new[] { 1 }, FactoryDisposals());
                CollectionAssert.AreEqual(new[] { 0 }, FactoryConnects());
                await client.DisposeAsync().ConfigureAwait(false);
                CollectionAssert.AreEqual(new[] { 1 }, FactoryDisposals());
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SuppliedTransport_ReconnectFailedConnectAndClientDispose_NeverDisposed(bool disposeAsync)
        {
            AssertAsync.Run(async () =>
            {
                var transport = new TrackingTransport();
                try
                {
                    var client = new WebSocketClient(transport);
                    try
                    {
                        await ConnectAsync(client).ConfigureAwait(false);
                        await CloseAsync(client).ConfigureAwait(false);

                        transport.FailConnect = true;
                        AssertAsync.ThrowsAsync<WebSocketException>(() => ConnectAsync(client));

                        transport.FailConnect = false;
                        await ConnectAsync(client).ConfigureAwait(false);
                    }
                    finally
                    {
                        await DisposeAsync(client, disposeAsync).ConfigureAwait(false);
                    }

                    Assert.AreEqual(3, transport.Connects);
                    Assert.AreEqual(0, transport.Disposals);
                    CollectionAssert.IsEmpty(FactoryDisposals(), "The factory is not used with a supplied transport.");
                }
                finally
                {
                    transport.ClosePeers();
                }
            });
        }

        [Test]
        public void ResilientClient_FactoryTransport_OnePerAttemptEachDisposedOnce()
        {
            AssertAsync.Run(async () =>
            {
                // Attempt 0 connects, reconnect attempt 1 fails, reconnect attempt 2 connects.
                _failingIndex = 1;
                await using (var client = new ResilientWebSocketClient())
                {
                    await ConnectAndReconnectAsync(client, () => Factory(0).Peer(0)).ConfigureAwait(false);
                    CollectionAssert.AreEqual(new[] { 1, 1, 0 }, FactoryDisposals());
                }

                CollectionAssert.AreEqual(new[] { 1, 1, 1 }, FactoryDisposals());
                CollectionAssert.AreEqual(new[] { 1, 1, 1 }, FactoryConnects());
            });
        }

        [Test]
        public void ResilientClient_SuppliedTransport_SharedByAttemptsAndNeverDisposed()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new TrackingTransport();
                try
                {
                    await using (var client = new ResilientWebSocketClient(transport))
                        await ConnectAndReconnectAsync(client, () => transport.Peer(0)).ConfigureAwait(false);

                    Assert.AreEqual(2, transport.Connects);
                    Assert.AreEqual(0, transport.Disposals);
                }
                finally
                {
                    transport.ClosePeers();
                }
            });
        }

        private static async Task ConnectAndReconnectAsync(
            ResilientWebSocketClient client,
            Func<InMemoryWebSocketPeer> firstPeer)
        {
            var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnReconnected += () => reconnected.TrySetResult(true);

            var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 8)
                .WithReconnection(new WebSocketReconnectPolicy(
                    maxRetries: 3,
                    initialDelay: TimeSpan.FromMilliseconds(1),
                    maxDelay: TimeSpan.FromMilliseconds(1),
                    backoffMultiplier: 1.0,
                    jitterFactor: 0.0));
            await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

            // 1001 Going Away: the default close-code filter reconnects.
            await firstPeer().SendFrameAsync(WebSocketOpcode.Close, new byte[] { 0x03, 0xE9 }, fin: true)
                .ConfigureAwait(false);
            await WebSocketReceiveBackpressureTests.WaitWithTimeout(reconnected.Task, Guard,
                "The client did not reconnect.").ConfigureAwait(false);
        }

        private static Task ConnectAsync(WebSocketClient client)
        {
            return client.ConnectAsync(TestUri, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 8));
        }

        private static Task CloseAsync(WebSocketClient client)
        {
            return client.CloseAsync(WebSocketCloseCode.NormalClosure, string.Empty, CancellationToken.None);
        }

        private static async Task DisposeAsync(WebSocketClient client, bool disposeAsync)
        {
            if (disposeAsync)
                await client.DisposeAsync().ConfigureAwait(false);
            else
                client.Dispose();
        }

        private TrackingTransport Factory(int index)
        {
            lock (_created)
                return _created[index];
        }

        private int[] FactoryDisposals()
        {
            lock (_created)
                return _created.ConvertAll(transport => transport.Disposals).ToArray();
        }

        private int[] FactoryConnects()
        {
            lock (_created)
                return _created.ConvertAll(transport => transport.Connects).ToArray();
        }

        /// <summary>
        /// Opens a new in-memory peer per connect and counts connects and disposals. Disposing it leaves the
        /// streams it returned open, as the <see cref="IWebSocketTransport"/> contract allows.
        /// </summary>
        private sealed class TrackingTransport : IWebSocketTransport
        {
            private readonly List<InMemoryWebSocketPeer> _peers = new List<InMemoryWebSocketPeer>();
            private int _connects;
            private int _disposals;
            private volatile bool _failConnect;

            public bool FailConnect
            {
                get => _failConnect;
                set => _failConnect = value;
            }

            public int Connects => Volatile.Read(ref _connects);

            public int Disposals => Volatile.Read(ref _disposals);

            public InMemoryWebSocketPeer Peer(int index)
            {
                lock (_peers)
                    return _peers[index];
            }

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                Interlocked.Increment(ref _connects);
                if (FailConnect)
                    return Task.FromException<Stream>(new IOException("Connection refused."));

                var peer = new InMemoryWebSocketPeer();
                lock (_peers)
                    _peers.Add(peer);
                return peer.ConnectAsync(uri, options, ct);
            }

            public void Dispose()
            {
                Interlocked.Increment(ref _disposals);
            }

            public void ClosePeers()
            {
                lock (_peers)
                {
                    foreach (var peer in _peers)
                        peer.Dispose();
                }
            }
        }
    }
}
