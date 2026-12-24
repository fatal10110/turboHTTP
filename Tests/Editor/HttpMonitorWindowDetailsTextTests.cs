using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Editor;
using TurboHTTP.Observability;
using TurboHTTP.Testing;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #1011: the window builds body texts, header rows and list row labels once instead of on every OnGUI
    /// event, caps what it draws, and copies the whole captured text with the export's redaction.
    /// </summary>
    [TestFixture]
    public class HttpMonitorWindowDetailsTextTests
    {
        private const string BodySecret = "BODY-SECRET-1011";
        private const string HeaderSecret = "HEADER-SECRET-1011";
        private const string QuerySecret = "QUERY-SECRET-1011";
        private const string ErrorSecret = "ERROR-SECRET-1011";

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
            MonitorInterceptor.RedactionPolicy = _savedPolicy;
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
        }

        [Test]
        public void DetailsTexts_AreBuiltOncePerSelection_AndRebuiltOnSelectionMaskOrPolicyChange()
        {
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();
            _window.SelectedEvent = CreateEvent("first", 100);
            var texts = ReadAll();
            AssertAllSame(texts, ReadAll());
            StringAssert.Contains("first", _window.GetResponseBodyDisplay().Text);

            _window.SelectedEvent = CreateEvent("second", 100);
            var second = ReadAll();
            AssertNoneSame(texts, second);
            AssertAllSame(second, ReadAll());
            StringAssert.Contains("second", _window.GetResponseBodyDisplay().Text);

            _window.MaskConfidentialHeaders = !_window.MaskConfidentialHeaders;
            var toggled = ReadAll();
            AssertNoneSame(second, toggled);
            AssertAllSame(toggled, ReadAll());

            MonitorInterceptor.RedactionPolicy = RedactionPolicy.Default.WithSensitiveHeaders("X-Other");
            AssertNoneSame(toggled, ReadAll());
        }

        [Test]
        public void LargeBodies_AreCappedOnScreen_AndCopiedWholeAndRedacted()
        {
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();
            _window.SelectedEvent = CreateEvent("start", 100000);

            foreach (var display in new[]
                     {
                         _window.GetRequestBodyDisplay(), _window.GetResponseBodyDisplay(), _window.GetRawDisplay()
                     })
            {
                Assert.IsTrue(display.IsCapped);
                Assert.That(display.Text.Length, Is.LessThanOrEqualTo(HttpMonitorWindow.MaxDisplayedChars));
            }

            var raw = _window.GetRawText();
            StringAssert.Contains("HTTP/1.1 200 OK", raw, "a long request body does not push out the response");
            StringAssert.Contains("--- Error ---", raw);

            var copies = new[]
            {
                _window.GetFullRequestBodyForCopy(), _window.GetFullResponseBodyForCopy(), _window.GetFullRawTextForCopy()
            };
            foreach (var copy in copies)
            {
                Assert.That(copy.Length, Is.GreaterThan(100000));
                StringAssert.Contains("\"end\":1}", copy, "the copy holds the end of the body");
                StringAssert.Contains(RedactionPolicy.RedactedValue, copy);
                foreach (var secret in new[] { BodySecret, HeaderSecret, QuerySecret, ErrorSecret })
                    Assert.That(copy, Does.Not.Contain(secret));
            }
        }

        [Test]
        public void SmallBodies_AreShownWhole()
        {
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();
            _window.SelectedEvent = CreateEvent("small", 10);

            Assert.IsFalse(_window.GetRequestBodyDisplay().IsCapped);
            Assert.IsFalse(_window.GetResponseBodyDisplay().IsCapped);
            Assert.IsFalse(_window.GetRawDisplay().IsCapped);
            Assert.AreEqual(_window.SelectedEvent.GetResponseBodyAsString(), _window.GetResponseBodyDisplay().Text);
        }

        [Test]
        public void MaskToggle_MasksHeaderRowsAndRawText()
        {
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();
            _window.SelectedEvent = CreateEvent("mask", 10);

            _window.MaskConfidentialHeaders = false;
            Assert.AreEqual(HeaderSecret, HeaderValue(_window.GetRequestHeaderRows(), "Authorization"));

            _window.MaskConfidentialHeaders = true;
            Assert.AreEqual(RedactionPolicy.RedactedValue, HeaderValue(_window.GetRequestHeaderRows(), "Authorization"));
            Assert.AreEqual(RedactionPolicy.RedactedValue, HeaderValue(_window.GetResponseHeaderRows(), "Set-Cookie"));
            Assert.That(_window.GetRawText(), Does.Not.Contain(HeaderSecret));
        }

        [Test]
        public void RowLabels_AreBuiltWithTheFilteredCache_OncePerEvent()
        {
            var longUrl = "https://example.test/" + new string('p', 100);
            CaptureRequest(longUrl);
            _window = ScriptableObject.CreateInstance<HttpMonitorWindow>();
            _window.BuildFilteredCacheIfNeeded();

            Assert.AreEqual(1, _window.FilteredRowLabels.Count);
            var labels = _window.FilteredRowLabels[0];
            Assert.AreEqual(longUrl.Substring(0, 69) + "...", labels.Url);
            Assert.AreEqual("200", labels.Status);
            StringAssert.IsMatch("^[0-9]+ms$", labels.Time);

            CaptureRequest("https://example.test/newer");
            _window.PumpPendingCapture();
            _window.RefreshHistoryCacheIfDirty();
            _window.BuildFilteredCacheIfNeeded();

            Assert.AreEqual(2, _window.FilteredRowLabels.Count);
            Assert.AreEqual("https://example.test/newer", _window.FilteredRowLabels[0].Url);
            Assert.AreSame(labels, _window.FilteredRowLabels[1], "a rebuild reuses the labels of a known event");
        }

        [Test]
        public void Repaint_ReusesTheBodyTextOfAFiveMegabyteCapture()
        {
            _window = EditorWindow.GetWindow<HttpMonitorWindow>();
            _windowShown = true;
            _window.SendEvent(new Event { type = EventType.Repaint }); // reads the (empty) history
            _window.SelectedEvent = CreateEvent("large", 5 * 1024 * 1024);
            _window.SelectedTab = 1;
            Assert.IsFalse(_window.HasCachedResponseBody);

            _window.SendEvent(new Event { type = EventType.Repaint });
            Assert.IsTrue(_window.HasCachedResponseBody, "OnGUI drew the Response tab from the cache");
            var display = _window.GetResponseBodyDisplay();

            for (int i = 0; i < 3; i++)
                _window.SendEvent(new Event { type = EventType.Repaint });

            Assert.AreSame(display, _window.GetResponseBodyDisplay());
        }

        private object[] ReadAll()
        {
            return new object[]
            {
                _window.GetRequestBodyDisplay(),
                _window.GetResponseBodyDisplay(),
                _window.GetRawDisplay(),
                _window.GetRequestHeaderRows(),
                _window.GetResponseHeaderRows()
            };
        }

        private static void AssertAllSame(object[] expected, object[] actual)
        {
            for (int i = 0; i < expected.Length; i++)
                Assert.AreSame(expected[i], actual[i], "text " + i);
        }

        private static void AssertNoneSame(object[] before, object[] after)
        {
            for (int i = 0; i < before.Length; i++)
                Assert.AreNotSame(before[i], after[i], "text " + i);
        }

        private static string HeaderValue(KeyValuePair<string, string>[] rows, string name)
        {
            foreach (var row in rows)
            {
                if (row.Key == name)
                    return row.Value;
            }

            return null;
        }

        // An event captured with redaction off; the body secret sits at the end of a JSON body.
        private static HttpMonitorEvent CreateEvent(string marker, int fillerLength)
        {
            var body = Encoding.UTF8.GetBytes(
                "{\"marker\":\"" + marker + "\",\"filler\":\"" + new string('x', fillerLength) +
                "\",\"password\":\"" + BodySecret + "\",\"end\":1}");
            return new HttpMonitorEvent(
                id: marker,
                timestamp: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                method: "POST",
                url: "https://api.example.test/items?access_token=" + QuerySecret,
                requestHeaders: new Dictionary<string, string>
                {
                    { "Content-Type", "application/json" },
                    { "Authorization", HeaderSecret }
                },
                requestBody: body,
                requestBodyCaptureNote: string.Empty,
                originalRequestBodySize: body.Length,
                isRequestBodyTruncated: false,
                isRequestBodyBinary: false,
                statusCode: 200,
                statusText: "OK",
                responseHeaders: new Dictionary<string, string>
                {
                    { "Content-Type", "application/json" },
                    { "Set-Cookie", HeaderSecret }
                },
                responseBody: body,
                originalResponseBodySize: body.Length,
                isResponseBodyTruncated: false,
                isResponseBodyBinary: false,
                elapsedTime: TimeSpan.FromMilliseconds(5),
                timeline: new List<HttpMonitorTimelineEvent>(),
                error: "failed at https://cdn.example.test/o?code=" + ErrorSecret,
                errorType: null,
                failureKind: HttpMonitorFailureKind.None);
        }

        private static void CaptureRequest(string url)
        {
            var options = new UHttpClientOptions
            {
                Transport = new MockTransport(HttpStatusCode.OK),
                Interceptors = new List<IHttpInterceptor> { new MonitorInterceptor() },
            };
            using (var client = new UHttpClient(options))
            {
                BoundedRun.Run(async () =>
                {
                    using (await client.Get(url).SendBufferedAsync().ConfigureAwait(false))
                    {
                    }
                });
            }
        }
    }
}
