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
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #1010: the details panel closes its layout group when nothing is selected, and the Raw tab text is
    /// built once per selected event instead of on every OnGUI event.
    /// </summary>
    [TestFixture]
    public class HttpMonitorWindowDetailsPanelTests
    {
        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;
        private HttpMonitorWindow _window;
        private bool _windowShown;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            MonitorInterceptor.CaptureEnabled = true;
            MonitorInterceptor.CaptureWithoutViewer = true;
            MonitorInterceptor.ClearHistory();
        }

        [TearDown]
        public void TearDown()
        {
            if (_window != null)
            {
                // Close() throws in batch mode on a window that was never shown (#1642).
                if (_windowShown)
                    _window.Close();
                if (_window != null)
                    Object.DestroyImmediate(_window);
            }

            _window = null;
            _windowShown = false;
            MonitorInterceptor.ClearHistory();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
        }

        [Test]
        public void RawText_IsBuiltOncePerSelectedEvent()
        {
            var events = CaptureRequests("https://example.test/first", "https://example.test/second");
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();

            _window.SelectedEvent = events[0];
            var first = _window.GetRawText();
            Assert.That(first, Does.Contain("/first"));
            Assert.AreSame(first, _window.GetRawText(), "the same selection reuses the cached text");

            _window.SelectedEvent = events[1];
            var second = _window.GetRawText();
            Assert.That(second, Does.Contain("/second"));
            Assert.AreSame(second, _window.GetRawText());

            _window.MaskConfidentialHeaders = !_window.MaskConfidentialHeaders;
            Assert.AreNotSame(second, _window.GetRawText(), "the mask toggle rebuilds the text");

            _window.SelectedEvent = null;
            Assert.AreEqual(string.Empty, _window.GetRawText());
            Assert.IsFalse(_window.HasCachedRawText, "clearing the selection drops the cached text");
        }

        [Test]
        public void NothingSelected_OnGui_KeepsLayoutGroupsBalanced()
        {
            var events = CaptureRequests("https://example.test/only");
            _window = EditorWindow.GetWindow<HttpMonitorWindow>();
            _windowShown = true;
            _window.SelectedEvent = events[0];
            _window.GetRawText();
            Assert.IsTrue(_window.HasCachedRawText);

            // The history no longer holds the event, so OnGUI drops the selection and draws the empty panel.
            MonitorInterceptor.ClearHistory();
            _window.SelectedEvent = null;
            _window.SendEvent(new Event { type = EventType.Repaint });

            Assert.IsFalse(_window.HasCachedRawText, "OnGUI ran the details panel with nothing selected");
            // An unbalanced Begin/EndVertical logs "Invalid GUILayout state" (an error) at the end of OnGUI.
            LogAssert.NoUnexpectedReceived();
        }

        private static List<HttpMonitorEvent> CaptureRequests(params string[] urls)
        {
            var options = new UHttpClientOptions
            {
                Transport = new MockTransport(HttpStatusCode.OK),
                Interceptors = new List<IHttpInterceptor> { new MonitorInterceptor() },
            };
            using (var client = new UHttpClient(options))
            {
                // The Editor test assembly has no async test runner helper (see HttpMonitorWindowRefreshTests).
                Task.Run(async () =>
                {
                    foreach (var url in urls)
                    {
                        using (await client.Get(url).SendBufferedAsync().ConfigureAwait(false))
                        {
                        }
                    }
                }).GetAwaiter().GetResult();
            }

            var history = new List<HttpMonitorEvent>();
            MonitorInterceptor.GetHistorySnapshot(history);
            Assert.AreEqual(urls.Length, history.Count, "every request was captured");
            return history;
        }
    }
}
