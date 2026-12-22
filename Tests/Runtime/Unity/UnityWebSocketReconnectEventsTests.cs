using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #946: the bridge finds the reconnect events through <see cref="IWebSocketReconnectEvents"/>, so a wrapper
    /// around a reconnecting client keeps them and a client without them works as before.
    /// </summary>
    public class UnityWebSocketReconnectEventsTests
    {
        private const int MaxFrames = 300;

        [SetUp]
        public void SetUp()
        {
            _ = MainThreadDispatcher.Instance;
        }

        [UnityTest]
        public IEnumerator DecoratedClient_ReconnectEventsReachTheBridge_UntilDispose()
        {
            var client = new ReconnectingDecorator(new ScriptedWebSocketClient());
            var bridge = new UnityWebSocketBridge(client);
            var raised = Record(bridge);

            client.EmitReconnecting(2, TimeSpan.FromSeconds(3));
            client.EmitReconnected();
            yield return WaitFor(() => raised.Count >= 2);

            CollectionAssert.AreEqual(new[] { "reconnecting 2 3s", "reconnected" }, raised);

            bridge.Dispose();
            Assert.IsFalse(client.HasReconnectSubscribers, "Dispose unsubscribes from the wrapped client.");
        }

        [UnityTest]
        public IEnumerator BridgeOverBridge_ForwardsReconnectEvents()
        {
            var client = new ReconnectingDecorator(new ScriptedWebSocketClient());
            using var outer = new UnityWebSocketBridge(new UnityWebSocketBridge(client));
            var raised = Record(outer);

            client.EmitReconnecting(1, TimeSpan.FromSeconds(1));
            client.EmitReconnected();
            yield return WaitFor(() => raised.Count >= 2);

            CollectionAssert.AreEqual(new[] { "reconnecting 1 1s", "reconnected" }, raised);
        }

        [UnityTest]
        public IEnumerator NonResilientClient_KeepsItsOwnEvents_AndRaisesNoReconnectEvents()
        {
            var client = new ScriptedWebSocketClient();
            Assert.IsNotInstanceOf<IWebSocketReconnectEvents>(client);

            using var bridge = new UnityWebSocketBridge(client);
            var raised = Record(bridge);
            bridge.OnConnected += () => raised.Add("connected");
            bridge.OnClosed += (code, reason) => raised.Add("closed " + (int)code);

            var connect = bridge.ConnectAsync(new Uri("ws://127.0.0.1:9/plain"));
            client.EmitClosed(WebSocketCloseCode.NormalClosure, "done");
            yield return WaitFor(() => connect.IsCompleted && raised.Count >= 2);

            CollectionAssert.AreEqual(new[] { "connected", "closed 1000" }, raised);
        }

        private static List<string> Record(IWebSocketReconnectEvents source)
        {
            var raised = new List<string>();
            source.OnReconnecting += (attempt, delay) => raised.Add("reconnecting " + attempt + " " + (int)delay.TotalSeconds + "s");
            source.OnReconnected += () => raised.Add("reconnected");
            return raised;
        }

        private static IEnumerator WaitFor(Func<bool> condition)
        {
            for (int frame = 0; frame < MaxFrames && !condition(); frame++)
                yield return null;

            Assert.IsTrue(condition(), "Condition not reached within " + MaxFrames + " frames.");
        }

        /// <summary>A wrapper that is not a ResilientWebSocketClient but reports reconnects.</summary>
        private sealed class ReconnectingDecorator : IWebSocketClient, IWebSocketReconnectEvents
        {
            private readonly IWebSocketClient _inner;

            public ReconnectingDecorator(IWebSocketClient inner)
            {
                _inner = inner;
            }

            public event Action<int, TimeSpan> OnReconnecting;
            public event Action OnReconnected;

            public event Action OnConnected
            {
                add => _inner.OnConnected += value;
                remove => _inner.OnConnected -= value;
            }

            public event Action<WebSocketMessage> OnMessage
            {
                add => _inner.OnMessage += value;
                remove => _inner.OnMessage -= value;
            }

            public event Action<WebSocketException> OnError
            {
                add => _inner.OnError += value;
                remove => _inner.OnError -= value;
            }

            public event Action<WebSocketCloseCode, string> OnClosed
            {
                add => _inner.OnClosed += value;
                remove => _inner.OnClosed -= value;
            }

            public event Action<WebSocketMetrics> OnMetricsUpdated
            {
                add => _inner.OnMetricsUpdated += value;
                remove => _inner.OnMetricsUpdated -= value;
            }

            public event Action<ConnectionQuality> OnConnectionQualityChanged
            {
                add => _inner.OnConnectionQualityChanged += value;
                remove => _inner.OnConnectionQualityChanged -= value;
            }

            public bool HasReconnectSubscribers => OnReconnecting != null || OnReconnected != null;
            public WebSocketState State => _inner.State;
            public string SubProtocol => _inner.SubProtocol;
            public WebSocketMetrics Metrics => _inner.Metrics;
            public WebSocketHealthSnapshot Health => _inner.Health;

            public void EmitReconnecting(int attempt, TimeSpan delay) => OnReconnecting?.Invoke(attempt, delay);

            public void EmitReconnected() => OnReconnected?.Invoke();

            public Task ConnectAsync(Uri uri, CancellationToken ct = default) => _inner.ConnectAsync(uri, ct);

            public Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default) =>
                _inner.ConnectAsync(uri, options, ct);

            public Task SendAsync(string message, CancellationToken ct = default) => _inner.SendAsync(message, ct);

            public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => _inner.SendAsync(data, ct);

            public Task SendAsync(byte[] data, CancellationToken ct = default) => _inner.SendAsync(data, ct);

            public ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct = default) => _inner.ReceiveAsync(ct);

            public IAsyncEnumerable<WebSocketMessage> ReceiveAllAsync(CancellationToken ct = default) =>
                _inner.ReceiveAllAsync(ct);

            public Task CloseAsync(
                WebSocketCloseCode code = WebSocketCloseCode.NormalClosure,
                string reason = null,
                CancellationToken ct = default) => _inner.CloseAsync(code, reason, ct);

            public void Abort() => _inner.Abort();

            public void Dispose() => _inner.Dispose();

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }
}
