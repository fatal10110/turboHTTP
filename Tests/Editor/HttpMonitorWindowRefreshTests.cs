using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Editor;
using TurboHTTP.Observability;
using TurboHTTP.Testing;
using UnityEditor;
using UnityEngine;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #1013: a capture from a pool thread only sets the window's pending flag; no EditorApplication delegate
    /// is changed off the main thread, and the main-thread <see cref="EditorApplication.update"/> pump
    /// refreshes the window.
    /// </summary>
    [TestFixture]
    public class HttpMonitorWindowRefreshTests
    {
        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;
        private HttpMonitorWindow _window;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            MonitorInterceptor.CaptureEnabled = true;
            MonitorInterceptor.CaptureWithoutViewer = false;
            MonitorInterceptor.ClearHistory();
        }

        [TearDown]
        public void TearDown()
        {
            if (_window != null)
                UnityEngine.Object.DestroyImmediate(_window);

            _window = null;
            MonitorInterceptor.ClearHistory();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
        }

        [Test]
        public void CaptureFromPoolThread_TouchesNoEditorDelegate_AndThePumpRefreshes()
        {
            // OnEnable attaches the window as a viewer (capture runs) and subscribes the pump.
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();
            Assert.IsTrue(IsPumpSubscribed(_window), "OnEnable subscribes the main-thread pump");
            Assert.IsFalse(_window.IsHistoryDirty, "OnEnable refreshed the history");

            EditorApplication.CallbackFunction mainThreadDelayCall = () => { };
            EditorApplication.delayCall += mainThreadDelayCall;
            try
            {
                var delayCallBefore = EditorApplication.delayCall;
                var updateBefore = EditorApplication.update;

                CaptureOneRequestOnPoolThread();

                Assert.AreSame(delayCallBefore, EditorApplication.delayCall, "a pool-thread capture must not change delayCall");
                Assert.AreSame(updateBefore, EditorApplication.update, "a pool-thread capture must not change update");
                Assert.IsTrue(_window.HasPendingUiRefresh, "the capture is pending for the pump");
            }
            finally
            {
                EditorApplication.delayCall -= mainThreadDelayCall;
            }

            _window.PumpPendingCapture();

            Assert.IsFalse(_window.HasPendingUiRefresh);
            Assert.IsTrue(_window.IsHistoryDirty, "the pump marks the history for refresh");

            UnityEngine.Object.DestroyImmediate(_window);
            _window = null;
            Assert.IsFalse(IsPumpSubscribedToAnyDestroyedWindow(), "OnDisable removes the pump");
        }

        private static void CaptureOneRequestOnPoolThread()
        {
            var options = new UHttpClientOptions
            {
                Transport = new MockTransport(HttpStatusCode.OK),
                Interceptors = new List<IHttpInterceptor> { new MonitorInterceptor() },
            };
            using (var client = new UHttpClient(options))
            {
                // The Editor test assembly has no async test runner helper; the capture (and so the window's
                // OnRequestCaptured) runs on a pool thread, as with a real transport.
                Task.Run(async () =>
                {
                    using (await client.Get("https://example.test/pool").SendBufferedAsync().ConfigureAwait(false))
                    {
                    }
                }).GetAwaiter().GetResult();
            }

            Assert.AreEqual(1, MonitorInterceptor.HistoryCount, "the request was captured");
        }

        private static bool IsPumpSubscribed(HttpMonitorWindow window)
        {
            var update = EditorApplication.update;
            if (update == null)
                return false;

            foreach (var handler in update.GetInvocationList())
            {
                if (ReferenceEquals(handler.Target, window)
                    && handler.Method.Name == nameof(HttpMonitorWindow.PumpPendingCapture))
                    return true;
            }

            return false;
        }

        private static bool IsPumpSubscribedToAnyDestroyedWindow()
        {
            var update = EditorApplication.update;
            if (update == null)
                return false;

            foreach (var handler in update.GetInvocationList())
            {
                if (handler.Target is HttpMonitorWindow window
                    && window == null
                    && handler.Method.Name == nameof(HttpMonitorWindow.PumpPendingCapture))
                    return true;
            }

            return false;
        }
    }
}
