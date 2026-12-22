using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #946: UnityWebSocketClient.ConfigureOptions (headers, TLS backend, proxy) and the close reason of
    /// UnityWebSocketClient.OnClosed.
    /// </summary>
    public class UnityWebSocketClientOptionsTests
    {
        private const int MaxFrames = 300;

        private GameObject _go;
        private UnityWebSocketClient _component;
        private List<ScriptedWebSocketClient> _clients;
        private List<WebSocketConnectionOptions> _connectOptions;
        private List<string> _closed;

        [SetUp]
        public void SetUp()
        {
            _ = MainThreadDispatcher.Instance;
            _clients = new List<ScriptedWebSocketClient>();
            _connectOptions = new List<WebSocketConnectionOptions>();
            _closed = new List<string>();

            _go = new GameObject("ws-client-options");
            _component = _go.AddComponent<UnityWebSocketClient>();
            _component.ConfiguredUri = "ws://127.0.0.1:9/options";
            _component.ClientFactory = options =>
            {
                var client = new ScriptedWebSocketClient();
                lock (_clients)
                {
                    _connectOptions.Add(options);
                    _clients.Add(client);
                }

                return client;
            };
            _component.OnDisconnectedEvent.AddListener(code => _closed.Add("event " + code));
            _component.OnClosed += reason => _closed.Add((int)reason.Code + ":" + reason.Description);
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null)
                Object.DestroyImmediate(_go);
        }

        [UnityTest]
        public IEnumerator ConfigureOptions_SetsHeadersTlsBackendAndProxy_OnTopOfTheInspectorSettings()
        {
            TimeSpan inspectorPing = TimeSpan.Zero;
            _component.ConfigureOptions = options =>
            {
                inspectorPing = options.PingInterval;
                options.CustomHeaders.Set("Authorization", "Bearer test-token");
                options.TlsBackend = TlsBackend.SslStream;
                options.ProxySettings = new WebSocketProxySettings(new Uri("http://proxy.test:8080"));
                options.PingInterval = TimeSpan.FromSeconds(7);
            };

            var connect = _component.ConnectAsync();
            yield return WaitFor(() => connect.IsCompleted);
            Assert.AreEqual(TaskStatus.RanToCompletion, connect.Status);

            Assert.AreEqual(1, _connectOptions.Count);
            var used = _connectOptions[0];
            Assert.AreEqual("Bearer test-token", used.CustomHeaders.Get("Authorization"));
            Assert.AreEqual(TlsBackend.SslStream, used.TlsBackend);
            Assert.AreEqual(new Uri("http://proxy.test:8080"), used.ProxySettings.ProxyUri);
            Assert.AreEqual(TimeSpan.FromSeconds(25), inspectorPing, "The callback sees the inspector settings.");
            Assert.AreEqual(TimeSpan.FromSeconds(7), used.PingInterval, "The callback wins over them.");

            string serialized = JsonUtility.ToJson(_component);
            StringAssert.Contains("_autoConnect", serialized);
            StringAssert.DoesNotContain("ConfigureOptions", serialized);
        }

        [UnityTest]
        public IEnumerator ConfigureOptions_RunsOnTheCallingThread_OncePerConnectAttempt()
        {
            int calls = 0;
            int callThread = 0;
            _component.ConfigureOptions = _ =>
            {
                calls++;
                callThread = Thread.CurrentThread.ManagedThreadId;
            };

            var connect = _component.ConnectAsync();
            yield return WaitFor(() => connect.IsCompleted);
            Assert.AreEqual(1, calls);

            var again = _component.ConnectAsync();
            yield return WaitFor(() => again.IsCompleted);
            Assert.AreEqual(1, calls, "Already connected: there is no connect to configure.");

            // The next connect waits for this slow close and then continues on the thread pool; the callback must
            // not wait with it.
            _clients[0].HoldClose();
            var disconnect = _component.DisconnectAsync();
            callThread = 0;
            var reconnect = _component.ConnectAsync();
            Assert.AreEqual(2, calls, "Called before ConnectAsync returns.");
            Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, callThread);

            _ = _component.ConnectAsync();
            Assert.AreEqual(2, calls, "A call that joins the connect in flight does not configure it again.");

            _clients[0].ReleaseClose();
            yield return WaitFor(() => disconnect.IsCompleted && reconnect.IsCompleted);
            Assert.AreEqual(TaskStatus.RanToCompletion, reconnect.Status);
            Assert.AreEqual(2, calls);
        }

        [UnityTest]
        public IEnumerator ConfigureOptions_Throws_ConnectFails_AndTheLogOmitsTheCallbackMessage()
        {
            var failure = new FormatException("bad token: test-secret");
            _component.ConfigureOptions = _ => throw failure;

            var connect = _component.ConnectAsync();
            yield return WaitFor(() => connect.IsCompleted);
            Assert.IsTrue(connect.IsFaulted);
            var error = connect.Exception.InnerException;
            Assert.IsInstanceOf<InvalidOperationException>(error);
            Assert.AreSame(failure, error.InnerException);
            Assert.AreEqual(0, _clients.Count, "No client is created.");

            LogAssert.Expect(
                LogType.Error,
                "[TurboHTTP] UnityWebSocketClient connect failed: ConfigureOptions threw FormatException; see the inner exception.");
            Assert.DoesNotThrow(() => _component.Connect());
            yield return null;

            _component.ConfigureOptions = null;
            var retry = _component.ConnectAsync();
            yield return WaitFor(() => retry.IsCompleted);
            Assert.AreEqual(TaskStatus.RanToCompletion, retry.Status, "A failed callback leaves the component usable.");
        }

        [UnityTest]
        public IEnumerator OnClosed_CarriesCodeAndDescription_OncePerConnection()
        {
            var connect = _component.ConnectAsync();
            yield return WaitFor(() => connect.IsCompleted);

            // The fake echoes the reason of CloseAsync: what the component sends does not name a component state.
            var disconnect = _component.DisconnectAsync();
            yield return WaitFor(() => disconnect.IsCompleted && _closed.Count >= 2);
            yield return null;
            CollectionAssert.AreEqual(new[] { "event 1001", "1001:Client disconnected." }, _closed);

            _closed.Clear();
            var second = _component.ConnectAsync();
            yield return WaitFor(() => second.IsCompleted);
            _clients[1].EmitClosed(WebSocketCloseCode.NormalClosure, "server done");
            yield return WaitFor(() => _closed.Count >= 2);
            yield return null;
            CollectionAssert.AreEqual(new[] { "event 1000", "1000:server done" }, _closed);
        }

        [Test]
        public void CloseReason_DescriptionIsNeverNull()
        {
            Assert.AreEqual(string.Empty, default(UnityWebSocketCloseReason).Description);
            Assert.AreEqual(string.Empty, new UnityWebSocketCloseReason(WebSocketCloseCode.AbnormalClosure, null).Description);
        }

        private static IEnumerator WaitFor(Func<bool> condition)
        {
            for (int frame = 0; frame < MaxFrames && !condition(); frame++)
                yield return null;

            Assert.IsTrue(condition(), "Condition not reached within " + MaxFrames + " frames.");
        }
    }
}
