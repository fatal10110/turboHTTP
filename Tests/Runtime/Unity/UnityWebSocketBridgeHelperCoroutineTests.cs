using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Tests.WebSocket;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1378: the result of <c>UHttpClient.WebSocketBridge(...)</c> gives the bridge-only members without a cast.
    /// The engine-free part is in <c>WebSocketBridgeHelperTests</c>.
    /// </summary>
    public class UnityWebSocketBridgeHelperCoroutineTests
    {
        private const float WaitBoundSeconds = 10f;

        [TearDown]
        public void TearDown()
        {
            WebSocketTransportFactory.Reset();
            RawSocketWebSocketTransport.EnsureRegistered();
        }

        [UnityTest]
        public IEnumerator WebSocketBridge_ReceiveAsCoroutine_WithoutCast_DeliversTheMessage()
        {
            _ = MainThreadDispatcher.Instance;

            using var peer = new InMemoryWebSocketPeer();
            WebSocketTransportFactory.Register(_ => peer);
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                Proxy = new ProxySettings { UseEnvironmentVariables = false }
            }.AllowLoopbackCleartext());

            UnityWebSocketBridge bridge = null;
            Exception failure = null;
            var connect = ConnectAsync();

            async Task ConnectAsync()
            {
                try
                {
                    bridge = await client.WebSocketBridge("ws://localhost/bridge-helper").ConfigureAwait(false);
                    await peer.SendTextAsync("hello").ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            yield return WaitUntilBounded(() => connect.IsCompleted);
            Assert.IsTrue(connect.IsCompleted, "the connect did not finish");
            Assert.IsNull(failure, failure?.ToString());

            var host = new GameObject("ws-bridge-helper").AddComponent<WebSocketCoroutineHost>();
            try
            {
                var received = new List<string>();
                using var handle = bridge.ReceiveAsCoroutine(message => received.Add(message.Text), callbackOwner: host);
                host.StartCoroutine(handle);

                yield return WaitUntilBounded(() => received.Count > 0);
                CollectionAssert.AreEqual(new[] { "hello" }, received);
            }
            finally
            {
                bridge.Dispose();
                UnityEngine.Object.DestroyImmediate(host.gameObject);
            }
        }

        private static IEnumerator WaitUntilBounded(Func<bool> condition)
        {
            float deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
            yield return new WaitUntil(() => condition() || Time.realtimeSinceStartup > deadline);
        }
    }
}
