using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Editor;
using TurboHTTP.Observability;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #1011: measures what a repaint of the HTTP Monitor allocates with a 5 MB capture selected. Allocations are
    /// counted with the profiler's <c>GC.Alloc</c> samples of this thread, and bytes with its "GC Allocated In Frame"
    /// counter: Unity's Mono reads 0 from the per-thread byte counter (#426). The crash guards of the runtime tests'
    /// counter concern players only, and this file runs only in the Editor.
    /// </summary>
    [TestFixture]
    public class HttpMonitorRepaintAllocationTests
    {
        private const int BodyBytes = 5 * 1024 * 1024;
        private const int SmallBodyBytes = 100;
        private const int Repeats = 10;
        private const int ProbeBytes = 512 * 1024;

        private const int RequestTab = 0;
        private const int ResponseTab = 1;
        private const int RawTab = 3;

        // The tabs that show a body.
        private static readonly int[] BodyTabs = { ResponseTab, RawTab, RequestTab };

        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;
        private RedactionPolicy _savedPolicy;
        private HttpMonitorWindow _window;
        private bool _windowShown;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            _savedPolicy = MonitorInterceptor.RedactionPolicy;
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
            MonitorInterceptor.RedactionPolicy = _savedPolicy;
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
        }

        // Needs no graphics device: the calls a repaint of each tab makes for its texts, without the drawing.
        [Test]
        public void RepaintTexts_AfterTheFirst_AllocateNothing()
        {
            RequireAllocationSamples();
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();

            foreach (var tab in BodyTabs)
            {
                _window.SelectedEvent = CreateEvent("tab" + tab, BodyBytes);
                Action repaint = () => ReadTexts(tab);

                var first = CountAllocations(repaint);
                var after = 0;
                for (var i = 0; i < Repeats; i++)
                    after += CountAllocations(repaint);

                Record("unity_monitor_texts_first_allocs_tab" + tab, first, "allocations");
                Record("unity_monitor_texts_repeat_allocs_tab" + tab, after, "allocations");
                Assert.Greater(first, 0, "the counter sees the first build, tab " + tab);
                Assert.AreEqual(0, after, "allocations of " + Repeats + " later repaints, tab " + tab);
            }
        }

        // The whole OnGUI, as Layout and Repaint run it.
        [UnityTest]
        public IEnumerator Repaint_WithAFiveMegabyteCapture_AllocatesNoBodyString()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("[env] Drawing the window needs a graphics device; the texts test runs without one.");
            RequireAllocationSamples();

            _window = EditorWindow.GetWindow<HttpMonitorWindow>();
            _windowShown = true;
            var repaint = new Event { type = EventType.Repaint };
            Action send = () => _window.SendEvent(repaint);
            send(); // reads the (empty) history

            using var bytes = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            var countsBytes = false;
            if (bytes.Valid)
            {
                yield return null;
                GC.KeepAlive(new byte[ProbeBytes]);
                yield return null;
                countsBytes = bytes.LastValue >= ProbeBytes;
            }

            long idleBytes = long.MaxValue;
            if (countsBytes)
            {
                for (var i = 0; i < Repeats; i++)
                {
                    yield return null;
                    idleBytes = Math.Min(idleBytes, bytes.LastValue);
                }

                Record("unity_monitor_idle_frame_bytes", idleBytes, "bytes");
            }

            foreach (var tab in BodyTabs)
            {
                foreach (var size in new[] { BodyBytes, SmallBodyBytes })
                {
                    var suffix = (size == BodyBytes ? "_5mb_tab" : "_small_tab") + tab;
                    _window.SelectedEvent = CreateEvent("size" + size + "tab" + tab, size);
                    _window.SelectedTab = tab;
                    send(); // the first repaint builds the texts
                    if (tab == ResponseTab)
                        Assert.IsTrue(_window.HasCachedResponseBody, "OnGUI drew the Response tab");
                    if (tab == RawTab)
                        Assert.IsTrue(_window.HasCachedRawText, "OnGUI drew the Raw tab");
                    send();

                    Record("unity_monitor_repaint_allocs" + suffix, CountAllocations(send), "allocations");
                    if (!countsBytes)
                        continue;

                    // The smallest of several frames: the Editor's own work only adds to a frame.
                    long repaintBytes = long.MaxValue;
                    for (var i = 0; i < Repeats; i++)
                    {
                        yield return null;
                        send();
                        yield return null;
                        repaintBytes = Math.Min(repaintBytes, bytes.LastValue);
                    }

                    Record("unity_monitor_repaint_bytes" + suffix, repaintBytes, "bytes");
                    // A body string made again is two bytes per character of the 5 MB body.
                    Assert.Less(repaintBytes - idleBytes, BodyBytes, "bytes of one repaint above an idle frame, tab " + tab);
                }
            }

            if (!countsBytes)
                Assert.Ignore("[env] The GC Allocated In Frame counter does not report allocations here.");
        }

        // The calls DrawRequestTab, DrawResponseTab and DrawRawTab make after OnGUI's two refreshes.
        private void ReadTexts(int tab)
        {
            _window.RefreshHistoryCacheIfDirty();
            _window.BuildFilteredCacheIfNeeded();
            switch (tab)
            {
                case RequestTab:
                    _window.GetRequestHeaderRows();
                    _window.GetRequestBodyDisplay();
                    break;
                case ResponseTab:
                    _window.GetResponseHeaderRows();
                    _window.GetResponseBodyDisplay();
                    break;
                default:
                    _window.GetRawDisplay();
                    break;
            }
        }

        private static void RequireAllocationSamples()
        {
            Action nothing = () => { };
            Action something = () => GC.KeepAlive(new byte[64]);
            if (CountAllocations(nothing) != 0 || CountAllocations(something) < 1)
                Assert.Ignore("[env] The profiler's GC.Alloc samples do not count allocations here.");
        }

        // As the test framework's AllocatingGCMemory constraint reads it. The delegate is made by the caller, so
        // only what it does is counted.
        private static int CountAllocations(Action action)
        {
            var recorder = Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            recorder.enabled = true;
            try
            {
                action();
            }
            finally
            {
                recorder.enabled = false;
                recorder.CollectFromAllThreads();
            }

            return recorder.sampleBlockCount;
        }

        private static void Record(string name, long value, string unit)
        {
            TestContext.Out.WriteLine(
                "TURBOHTTP_METRIC name=" + name + " value=" + value.ToString(CultureInfo.InvariantCulture) +
                " unit=" + unit + " profile=editor");
        }

        // The same text in both bodies.
        private static HttpMonitorEvent CreateEvent(string id, int fillerLength)
        {
            var body = Encoding.UTF8.GetBytes("{\"filler\":\"" + new string('x', fillerLength) + "\"}");
            var headers = new Dictionary<string, string> { { "Content-Type", "application/json" } };
            return new HttpMonitorEvent(
                id: id,
                timestamp: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                method: "POST",
                url: "https://api.example.test/items",
                requestHeaders: headers,
                requestBody: body,
                requestBodyCaptureNote: string.Empty,
                originalRequestBodySize: body.Length,
                isRequestBodyTruncated: false,
                isRequestBodyBinary: false,
                statusCode: 200,
                statusText: "OK",
                responseHeaders: headers,
                responseBody: body,
                originalResponseBodySize: body.Length,
                isResponseBodyTruncated: false,
                isResponseBodyBinary: false,
                elapsedTime: TimeSpan.FromMilliseconds(5),
                timeline: new List<HttpMonitorTimelineEvent>(),
                error: string.Empty,
                errorType: null,
                failureKind: HttpMonitorFailureKind.None);
        }
    }
}
