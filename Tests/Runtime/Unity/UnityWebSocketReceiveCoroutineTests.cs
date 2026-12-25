using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #177: Unity never disposes a stopped coroutine's enumerator, so the handle returned by
    /// ReceiveAsCoroutine must release the lifecycle binding and the pending receive itself.
    /// </summary>
    public class UnityWebSocketReceiveCoroutineTests
    {
        private const int MaxFrames = 300;
        private const float WaitBoundSeconds = 30f;

        [UnityTest]
        public IEnumerator StopCoroutine_ThenDispose_CancelsPendingReceive()
        {
            _ = MainThreadDispatcher.Instance;
            var go = new GameObject("ws-coroutine-host");
            var host = go.AddComponent<WebSocketCoroutineHost>();
            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                var received = new List<string>();
                var handle = bridge.ReceiveAsCoroutine(m => received.Add(m.Text), callbackOwner: host);
                var running = host.StartCoroutine(handle);

                yield return null;
                Assert.IsTrue(fake.CompleteReceive(ScriptedWebSocketClient.CreateTextMessage("one")));
                for (int frame = 0; frame < MaxFrames && received.Count < 1; frame++)
                    yield return null;

                CollectionAssert.AreEqual(new[] { "one" }, received);
                var pendingToken = fake.ReceiveToken;
                Assert.IsTrue(pendingToken.CanBeCanceled);
                Assert.IsFalse(pendingToken.IsCancellationRequested, "The next receive is pending.");

                host.StopCoroutine(running);
                yield return null;
                Assert.IsFalse(pendingToken.IsCancellationRequested, "Unity does not dispose a stopped coroutine.");

                handle.Dispose();

                Assert.IsTrue(handle.IsDisposed);
                Assert.IsTrue(pendingToken.IsCancellationRequested, "Dispose cancels the abandoned receive.");
                Assert.IsFalse(handle.MoveNext());
            }
            finally
            {
                bridge.Dispose();
                Object.DestroyImmediate(go);
            }
        }

        [UnityTest]
        public IEnumerator DestroyingTheOwner_CancelsPendingReceive_WithoutDispose()
        {
            _ = MainThreadDispatcher.Instance;
            var go = new GameObject("ws-coroutine-owner");
            var host = go.AddComponent<WebSocketCoroutineHost>();
            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                var handle = bridge.ReceiveAsCoroutine(m => m.Dispose(), callbackOwner: host);
                host.StartCoroutine(handle);

                yield return null;
                var pendingToken = fake.ReceiveToken;
                Assert.IsFalse(pendingToken.IsCancellationRequested);

                Object.Destroy(go);
                go = null;
                for (int frame = 0; frame < MaxFrames && !pendingToken.IsCancellationRequested; frame++)
                    yield return null;

                Assert.IsTrue(pendingToken.IsCancellationRequested, "Owner destruction cancels the pending receive.");
                handle.Dispose();
            }
            finally
            {
                bridge.Dispose();
                if (go != null)
                    Object.DestroyImmediate(go);
            }
        }

        [UnityTest]
        public IEnumerator ThrowingOnMessage_EndsAndDisposesTheHandle()
        {
            _ = MainThreadDispatcher.Instance;
            var go = new GameObject("ws-coroutine-throwing");
            var host = go.AddComponent<WebSocketCoroutineHost>();
            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                int calls = 0;
                var handle = bridge.ReceiveAsCoroutine(
                    m =>
                    {
                        calls++;
                        throw new InvalidOperationException("user callback failed");
                    },
                    callbackOwner: host);
                host.StartCoroutine(handle);

                yield return null;
                var pendingToken = fake.ReceiveToken;
                LogAssert.Expect(LogType.Exception, new Regex("user callback failed"));
                Assert.IsTrue(fake.CompleteReceive(ScriptedWebSocketClient.CreateTextMessage("boom")));
                for (int frame = 0; frame < MaxFrames && !handle.IsDisposed; frame++)
                    yield return null;

                Assert.AreEqual(1, calls);
                Assert.IsTrue(handle.IsDisposed, "Unity stops a throwing coroutine without disposing it; the handle does.");
                Assert.IsTrue(pendingToken.IsCancellationRequested, "The receive token is released with the handle.");
                Assert.IsFalse(handle.MoveNext());
            }
            finally
            {
                bridge.Dispose();
                Object.DestroyImmediate(go);
            }
        }

        [UnityTest]
        public IEnumerator Dispose_WithAReceivedUndeliveredMessage_DisposesIt_WithoutDelivery()
        {
            _ = MainThreadDispatcher.Instance;
            var go = new GameObject("ws-coroutine-undelivered");
            var host = go.AddComponent<WebSocketCoroutineHost>();
            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                int calls = 0;
                var handle = bridge.ReceiveAsCoroutine(m => calls++, callbackOwner: host);
                var running = host.StartCoroutine(handle);

                yield return null;
                var message = ScriptedWebSocketClient.CreateTextMessage("late");
                Assert.AreEqual(4, message.Length);

                // Same frame: the receive completes, then the caller stops and disposes the coroutine.
                Assert.IsTrue(fake.CompleteReceive(message));
                host.StopCoroutine(running);
                handle.Dispose();

                for (int frame = 0; frame < MaxFrames && message.Length != 0; frame++)
                    yield return null;

                Assert.AreEqual(0, message.Length, "The message received after the stop is disposed.");
                Assert.AreEqual(0, calls, "It is never delivered.");
            }
            finally
            {
                bridge.Dispose();
                Object.DestroyImmediate(go);
            }
        }

        // #951: without an onError callback a receive failure is logged, not swallowed.
        [UnityTest]
        public IEnumerator ReceiveFailure_WithoutOnError_IsLogged_AndEndsTheCoroutine()
        {
            _ = MainThreadDispatcher.Instance;
            var go = new GameObject("ws-coroutine-fault-log");
            var host = go.AddComponent<WebSocketCoroutineHost>();
            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                var handle = bridge.ReceiveAsCoroutine(m => m.Dispose(), callbackOwner: host);
                host.StartCoroutine(handle);
                yield return null;

                LogAssert.Expect(LogType.Exception, new Regex(@"receive failed \(951 log\)"));
                using var logged = new ErrorLogRecorder(includeWarnings: true);
                Assert.IsTrue(fake.FailReceive(
                    new WebSocketException(WebSocketError.ConnectionClosed, "receive failed (951 log)")));

                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                yield return new WaitUntil(() =>
                    (handle.IsDisposed && logged.Errors.Count != 0) || Time.realtimeSinceStartup > deadline);

                Assert.IsTrue(handle.IsDisposed, "The failed receive ends the coroutine.");
                Assert.IsFalse(handle.MoveNext());
                Assert.AreEqual(1, logged.Errors.Count,
                    "the failure is logged once and nothing else: " + string.Join(" | ", logged.Errors));
                StringAssert.Contains("receive failed (951 log)", logged.Errors[0]);
            }
            finally
            {
                bridge.Dispose();
                Object.DestroyImmediate(go);
            }
        }

        // #951: with an onError callback the failure goes to the callback only, never also to the log.
        [UnityTest]
        public IEnumerator ReceiveFailure_WithOnError_InvokesCallback_WithoutLogging()
        {
            _ = MainThreadDispatcher.Instance;
            var go = new GameObject("ws-coroutine-fault-callback");
            var host = go.AddComponent<WebSocketCoroutineHost>();
            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                var errors = new List<Exception>();
                var handle = bridge.ReceiveAsCoroutine(m => m.Dispose(), errors.Add, callbackOwner: host);
                host.StartCoroutine(handle);
                yield return null;

                var failure = new WebSocketException(WebSocketError.ConnectionClosed, "receive failed (951 callback)");
                using var logged = new ErrorLogRecorder(includeWarnings: true);
                Assert.IsTrue(fake.FailReceive(failure));

                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                yield return new WaitUntil(() => errors.Count != 0 || Time.realtimeSinceStartup > deadline);

                Assert.AreEqual(1, errors.Count, "onError is called once.");
                Assert.AreSame(failure, errors[0]);
                Assert.IsTrue(handle.IsDisposed, "The failed receive ends the coroutine.");
                logged.AssertNone("the failure goes to onError only");
            }
            finally
            {
                bridge.Dispose();
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Dispose_BeforeFirstMoveNext_IsSafe_AndEndsTheCoroutine()
        {
            var fake = new ScriptedWebSocketClient();
            var bridge = new UnityWebSocketBridge(fake);
            try
            {
                var handle = bridge.ReceiveAsCoroutine(m => m.Dispose());
                handle.Dispose();
                handle.Dispose();

                Assert.IsFalse(handle.MoveNext());
                Assert.IsTrue(handle.IsDisposed);
            }
            finally
            {
                bridge.Dispose();
            }
        }
    }
}
