using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #948: <c>OnBinaryReceivedEvent</c> gets the array of a detached message itself, and a copy of a pooled one, so a
    /// listener may keep what it gets.
    /// </summary>
    public class UnityWebSocketBinaryHandOverTests
    {
        private const int MaxFrames = 300;

        private GameObject _go;
        private UnityWebSocketClient _component;
        private ScriptedWebSocketClient _client;
        private List<byte[]> _received;

        [SetUp]
        public void SetUp()
        {
            _ = MainThreadDispatcher.Instance;
            _received = new List<byte[]>();
            _client = new ScriptedWebSocketClient();

            _go = new GameObject("ws-client-binary");
            _component = _go.AddComponent<UnityWebSocketClient>();
            _component.ConfiguredUri = "ws://127.0.0.1:9/binary";
            _component.ClientFactory = _ => _client;
            _component.OnBinaryReceivedEvent.AddListener(bytes => _received.Add(bytes));
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null)
                Object.DestroyImmediate(_go);
        }

        [UnityTest]
        public IEnumerator BinaryMessages_KeepTheirPayload_AndNeverAliasAPooledBuffer()
        {
            var connect = _component.ConnectAsync();
            yield return WaitFor(() => connect.IsCompleted);
            Assert.AreEqual(TaskStatus.RanToCompletion, connect.Status);

            var exact = new byte[] { 1, 2, 3 };
            byte[] pooled = ByteArrayPool.Rent(16);
            for (int i = 0; i < pooled.Length; i++)
                pooled[i] = (byte)(i + 10);

            _client.EmitMessage(Binary(exact, exact.Length, returnToPool: false));
            _client.EmitMessage(Binary(pooled, 4, returnToPool: true));
            _client.EmitMessage(Binary(null, 0, returnToPool: false));
            yield return WaitFor(() => _received.Count >= 3);

            Assert.AreEqual(3, _received.Count);
            Assert.AreSame(exact, _received[0], "a detached message's array is handed over, not copied");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, _received[0]);

            Assert.AreNotSame(pooled, _received[1]);
            Array.Clear(pooled, 0, pooled.Length);
            CollectionAssert.AreEqual(new byte[] { 10, 11, 12, 13 }, _received[1], "independent of the pooled buffer");
            Assert.AreEqual(0, _received[2].Length);
        }

        private static WebSocketMessage Binary(byte[] buffer, int length, bool returnToPool)
        {
            return new WebSocketMessage(WebSocketMessageType.Binary, buffer, length, text: null, returnToPool);
        }

        private static IEnumerator WaitFor(Func<bool> condition)
        {
            for (int frame = 0; frame < MaxFrames && !condition(); frame++)
                yield return null;
        }
    }
}
