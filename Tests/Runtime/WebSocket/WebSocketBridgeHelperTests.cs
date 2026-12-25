using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1378: <c>UHttpClient.WebSocketBridge(...)</c> returns the bridge typed, and <c>UHttpClient.WebSocket(...)</c>
    /// goes through the same connect. No engine is needed; the coroutine member is covered by
    /// <c>UnityWebSocketBridgeHelperCoroutineTests</c>.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketBridgeHelperTests
    {
        private const string Url = "ws://localhost/bridge-helper";
        private static readonly Uri TestUri = new Uri(Url);

        private InMemoryWebSocketPeer _peer;
        private UHttpClient _http;

        [SetUp]
        public void SetUp()
        {
            _peer = null;
            WebSocketTransportFactory.Register(_ => _peer = new InMemoryWebSocketPeer());
            _http = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                // No proxy from the machine's HTTP(S)_PROXY variables.
                Proxy = new ProxySettings { UseEnvironmentVariables = false }
            }.AllowLoopbackCleartext());
        }

        [TearDown]
        public void TearDown()
        {
            WebSocketTransportFactory.Reset();
            RawSocketWebSocketTransport.EnsureRegistered();
            _http.Dispose();
            _peer?.Dispose();
        }

        [Test]
        public void WebSocketBridge_BridgeOnlyEvent_NeedsNoCast()
        {
            AssertAsync.Run(async () =>
            {
                const int Extra = 3;
                await using var bridge = await _http.WebSocketBridge(TestUri).ConfigureAwait(false);

                int dropped = 0;
                var allDropped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bridge.OnMessageDropped += () =>
                {
                    if (Interlocked.Increment(ref dropped) == Extra)
                        allDropped.TrySetResult(true);
                };

                // No OnMessage subscriber yet: the helper's bridge holds up to its bound and drops the oldest.
                await _peer.SendManyTextAsync(UnityWebSocketBridge.MaxPendingMessages + Extra).ConfigureAwait(false);
                await allDropped.Task.ConfigureAwait(false);

                Assert.AreEqual(UnityWebSocketBridge.MaxPendingMessages, bridge.PendingMessageCount);
            });
        }

        [Test]
        public void EveryOverload_ConnectsAndConfiguresOnce()
        {
            AssertAsync.Run(async () =>
            {
                int configured = 0;
                Action<WebSocketConnectionOptions> configure = options =>
                {
                    Assert.IsTrue(options.AllowCleartext, "configure must see the inherited options");
                    configured++;
                };

                await AssertOpenAsync(_http.WebSocketBridge(Url)).ConfigureAwait(false);
                await AssertOpenAsync(_http.WebSocketBridge(TestUri)).ConfigureAwait(false);
                Assert.AreEqual(0, configured);
                await AssertOpenAsync(_http.WebSocketBridge(Url, configure)).ConfigureAwait(false);
                Assert.AreEqual(1, configured);
                await AssertOpenAsync(_http.WebSocketBridge(TestUri, configure)).ConfigureAwait(false);
                Assert.AreEqual(2, configured);

                await AssertOpenAsync(_http.WebSocket(Url)).ConfigureAwait(false);
                await AssertOpenAsync(_http.WebSocket(TestUri)).ConfigureAwait(false);
                Assert.AreEqual(2, configured);
                await AssertOpenAsync(_http.WebSocket(Url, configure)).ConfigureAwait(false);
                Assert.AreEqual(3, configured);
                await AssertOpenAsync(_http.WebSocket(TestUri, configure)).ConfigureAwait(false);
                Assert.AreEqual(4, configured);
            });
        }

        [Test]
        public void InvalidArguments_ThrowSynchronously_FromBothHelpers()
        {
            Action<WebSocketConnectionOptions> noConfigure = null; // not const: that crashes UnityLinker (#1898)
            var relative = new Uri("/relative", UriKind.Relative);

            AssertThrows<ArgumentNullException>("client", () => UnityWebSocketExtensions.WebSocketBridge(null, TestUri));
            AssertThrows<ArgumentNullException>("client", () => UnityWebSocketExtensions.WebSocketBridge(null, Url));
            AssertThrows<ArgumentException>("url", () => _http.WebSocketBridge(" "));
            AssertThrows<ArgumentException>("url", () => _http.WebSocketBridge("not a url", _ => { }));
            AssertThrows<ArgumentNullException>("uri", () => _http.WebSocketBridge((Uri)null));
            AssertThrows<ArgumentException>("uri", () => _http.WebSocketBridge(relative));
            AssertThrows<ArgumentNullException>("configure", () => _http.WebSocketBridge(TestUri, noConfigure));
            AssertThrows<ArgumentNullException>("configure", () => _http.WebSocketBridge(Url, noConfigure));

            AssertThrows<ArgumentNullException>("client", () => UnityWebSocketExtensions.WebSocket(null, TestUri));
            AssertThrows<ArgumentNullException>("client", () => UnityWebSocketExtensions.WebSocket(null, Url));
            AssertThrows<ArgumentException>("url", () => _http.WebSocket(" "));
            AssertThrows<ArgumentException>("url", () => _http.WebSocket("not a url", _ => { }));
            AssertThrows<ArgumentNullException>("uri", () => _http.WebSocket((Uri)null));
            AssertThrows<ArgumentException>("uri", () => _http.WebSocket(relative));
            AssertThrows<ArgumentNullException>("configure", () => _http.WebSocket(TestUri, noConfigure));
            AssertThrows<ArgumentNullException>("configure", () => _http.WebSocket(Url, noConfigure));

            Assert.IsNull(_peer, "nothing may connect");
        }

        [Test]
        public void ConnectFailure_ReachesTheCallerUnchanged_FromBothHelpers()
        {
            AssertAsync.Run(async () =>
            {
                var refusal = new IOException("refused by the test");
                WebSocketTransportFactory.Register(_ => new RefusingTransport(refusal));

                var typed = await FailureOf(_http.WebSocketBridge(TestUri)).ConfigureAwait(false);
                var untyped = await FailureOf(_http.WebSocket(TestUri)).ConfigureAwait(false);

                Assert.IsInstanceOf<WebSocketException>(typed);
                Assert.IsInstanceOf<WebSocketException>(untyped);
                Assert.AreSame(refusal, typed.GetBaseException());
                Assert.AreSame(refusal, untyped.GetBaseException());
            });
        }

        [Test]
        public void CanceledConnect_CancelsTheTask_FromBothHelpers()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                var typed = _http.WebSocketBridge(TestUri, cts.Token);
                var untyped = _http.WebSocket(TestUri, cts.Token);

                Assert.IsInstanceOf<OperationCanceledException>(await FailureOf(typed).ConfigureAwait(false));
                Assert.IsInstanceOf<OperationCanceledException>(await FailureOf(untyped).ConfigureAwait(false));
                Assert.IsTrue(typed.IsCanceled);
                Assert.IsTrue(untyped.IsCanceled);
            });
        }

        private async Task AssertOpenAsync<T>(Task<T> connect) where T : IWebSocketClient
        {
            await using var client = await connect.ConfigureAwait(false);
            Assert.IsInstanceOf<UnityWebSocketBridge>(client);
            Assert.AreEqual(WebSocketState.Open, client.State);
            _peer.Dispose();
        }

        private static void AssertThrows<T>(string parameter, TestDelegate call) where T : ArgumentException
        {
            Assert.AreEqual(parameter, Assert.Throws<T>(call).ParamName);
        }

        private static async Task<Exception> FailureOf(Task connect)
        {
            try
            {
                await connect.ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private sealed class RefusingTransport : IWebSocketTransport
        {
            private readonly Exception _refusal;

            public RefusingTransport(Exception refusal) => _refusal = refusal;

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct) =>
                Task.FromException<Stream>(_refusal);

            public void Dispose()
            {
            }
        }
    }
}
