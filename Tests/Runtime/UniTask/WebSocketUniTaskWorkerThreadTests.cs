#if TURBOHTTP_UNITASK
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.UniTask;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.UniTaskAdapter
{
    /// <summary>
    /// Every Task-based WebSocket UniTask adapter works when called from a thread-pool thread, which has no
    /// SynchronizationContext (#943). Task.AsUniTask() threw there after the operation had already started.
    /// The fake client's operations complete asynchronously, so the adapter has to wait for them.
    /// </summary>
    [TestFixture]
    public class WebSocketUniTaskWorkerThreadTests
    {
        private static readonly Uri Endpoint = new Uri("wss://example.test/socket");

        [Test]
        public void ConnectAsUniTask_OnWorkerThread_Connects()
        {
            OnWorkerThread(async client =>
            {
                await client.ConnectAsUniTask(Endpoint);

                Assert.That(client.Calls, Is.EqualTo(new[] { "connect " + Endpoint }));
            });
        }

        [Test]
        public void ConnectAsUniTask_WithOptions_OnWorkerThread_Connects()
        {
            var options = new WebSocketConnectionOptions();
            OnWorkerThread(async client =>
            {
                await client.ConnectAsUniTask(Endpoint, options);

                Assert.That(client.Calls, Is.EqualTo(new[] { "connect-options " + Endpoint }));
                Assert.That(client.LastOptions, Is.SameAs(options));
            });
        }

        [Test]
        public void SendAsUniTask_Text_OnWorkerThread_SendsOnce()
        {
            OnWorkerThread(async client =>
            {
                await client.SendAsUniTask("hello");

                Assert.That(client.Calls, Is.EqualTo(new[] { "send-text hello" }));
            });
        }

        [Test]
        public void SendAsUniTask_Memory_OnWorkerThread_SendsOnce()
        {
            OnWorkerThread(async client =>
            {
                await client.SendAsUniTask(new ReadOnlyMemory<byte>(new byte[] { 1, 2, 3 }));

                Assert.That(client.Calls, Is.EqualTo(new[] { "send-memory 3" }));
            });
        }

        [Test]
        public void SendAsUniTask_ByteArray_OnWorkerThread_SendsOnce()
        {
            OnWorkerThread(async client =>
            {
                await client.SendAsUniTask(new byte[] { 1, 2 });

                Assert.That(client.Calls, Is.EqualTo(new[] { "send-bytes 2" }));
            });
        }

        [Test]
        public void CloseAsUniTask_OnWorkerThread_Closes()
        {
            OnWorkerThread(async client =>
            {
                await client.CloseAsUniTask(WebSocketCloseCode.GoingAway, "bye");

                Assert.That(client.Calls, Is.EqualTo(new[] { "close GoingAway bye" }));
            });
        }

        private static void OnWorkerThread(Func<AsyncCompletionClient, Task> body)
        {
            Task.Run(async () =>
            {
                Assert.That(SynchronizationContext.Current, Is.Null, "a thread-pool thread has no SynchronizationContext");
                using var client = new AsyncCompletionClient();
                await body(client);
            }).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Records each call and completes it only after a yield, so the returned Task is still pending when
        /// the adapter receives it.
        /// </summary>
        private sealed class AsyncCompletionClient : IWebSocketClient
        {
            private readonly List<string> _calls = new List<string>();

            public IReadOnlyList<string> Calls
            {
                get
                {
                    lock (_calls)
                        return _calls.ToArray();
                }
            }

            public WebSocketConnectionOptions LastOptions { get; private set; }

            public event Action OnConnected { add { } remove { } }
            public event Action<WebSocketMessage> OnMessage { add { } remove { } }
            public event Action<WebSocketException> OnError { add { } remove { } }
            public event Action<WebSocketCloseCode, string> OnClosed { add { } remove { } }
            public event Action<WebSocketMetrics> OnMetricsUpdated { add { } remove { } }
            public event Action<ConnectionQuality> OnConnectionQualityChanged { add { } remove { } }

            public WebSocketState State => default;
            public string SubProtocol => null;
            public WebSocketMetrics Metrics => default;
            public WebSocketHealthSnapshot Health => default;

            public Task ConnectAsync(Uri uri, CancellationToken ct = default)
            {
                return CompleteLater("connect " + uri);
            }

            public Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default)
            {
                LastOptions = options;
                return CompleteLater("connect-options " + uri);
            }

            public Task SendAsync(string message, CancellationToken ct = default)
            {
                return CompleteLater("send-text " + message);
            }

            public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
            {
                return CompleteLater("send-memory " + data.Length);
            }

            public Task SendAsync(byte[] data, CancellationToken ct = default)
            {
                return CompleteLater("send-bytes " + data.Length);
            }

            public ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct = default)
            {
                throw new NotSupportedException();
            }

            public IAsyncEnumerable<WebSocketMessage> ReceiveAllAsync(CancellationToken ct = default)
            {
                throw new NotSupportedException();
            }

            public Task CloseAsync(
                WebSocketCloseCode code = WebSocketCloseCode.NormalClosure,
                string reason = null,
                CancellationToken ct = default)
            {
                return CompleteLater("close " + code + " " + reason);
            }

            public void Abort()
            {
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync()
            {
                return default;
            }

            private async Task CompleteLater(string call)
            {
                lock (_calls)
                    _calls.Add(call);
                await Task.Yield();
            }
        }
    }
}
#endif
