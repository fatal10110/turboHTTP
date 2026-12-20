using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1057: the live capture limit, the stored <see cref="HttpMonitorEvent.IsResponseBodyBinary"/>
    /// classification and the logging preview read one binary content-type table, so they agree for every
    /// entry of it (application/wasm included) and for a repeated Content-Type field.
    /// </summary>
    [TestFixture]
    public class MonitorBinaryClassifierTests
    {
        private const int PreviewBytes = 1024;
        private const int TextLimitBytes = 16 * 1024;
        private const int BodyBytes = 4096;

        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;
        private RedactionPolicy _savedRedactionPolicy;
        private int _savedMaxCaptureSizeBytes;
        private int _savedBinaryPreviewBytes;
        private long _savedMaxTotalCaptureBytes;
        private int _savedHistoryCapacity;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            _savedRedactionPolicy = MonitorInterceptor.RedactionPolicy;
            _savedMaxCaptureSizeBytes = MonitorInterceptor.MaxCaptureSizeBytes;
            _savedBinaryPreviewBytes = MonitorInterceptor.BinaryPreviewBytes;
            _savedMaxTotalCaptureBytes = MonitorInterceptor.MaxTotalCaptureBytes;
            _savedHistoryCapacity = MonitorInterceptor.HistoryCapacity;

            MonitorInterceptor.CaptureEnabled = true;
            MonitorInterceptor.CaptureWithoutViewer = true;
            // No body redaction: a JSON or form body of filler bytes would be replaced by the placeholder.
            MonitorInterceptor.RedactionPolicy = RedactionPolicy.None;
            MonitorInterceptor.MaxTotalCaptureBytes = 32L * 1024 * 1024;
            MonitorInterceptor.MaxCaptureSizeBytes = TextLimitBytes;
            MonitorInterceptor.BinaryPreviewBytes = PreviewBytes;
            MonitorInterceptor.HistoryCapacity = 1000;
            MonitorInterceptor.ClearHistory();
        }

        [TearDown]
        public void TearDown()
        {
            MonitorInterceptor.ClearHistory();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
            MonitorInterceptor.RedactionPolicy = _savedRedactionPolicy;
            MonitorInterceptor.MaxCaptureSizeBytes = _savedMaxCaptureSizeBytes;
            MonitorInterceptor.BinaryPreviewBytes = _savedBinaryPreviewBytes;
            MonitorInterceptor.MaxTotalCaptureBytes = _savedMaxTotalCaptureBytes;
            MonitorInterceptor.HistoryCapacity = _savedHistoryCapacity;
        }

        private static IEnumerable<TestCaseData> ContentTypeCases()
        {
            yield return new TestCaseData(new[] { "application/wasm" }, true);
            foreach (var prefix in MonitorBinaryContent.BinaryPrefixes)
                yield return new TestCaseData(new[] { prefix + "x-test" }, true);
            foreach (var marker in MonitorBinaryContent.BinaryMarkers)
                yield return new TestCaseData(new[] { marker }, true);
            foreach (var marker in MonitorBinaryContent.TextMarkers)
                yield return new TestCaseData(new[] { "application/" + marker }, false);

            yield return new TestCaseData(new[] { "text/plain; charset=utf-8" }, false);
            yield return new TestCaseData(new[] { "application/vnd.unity+json" }, false);
            yield return new TestCaseData(new[] { "image/svg+xml" }, false);
            yield return new TestCaseData(new[] { "application/x-unknown" }, false);
            yield return new TestCaseData(Array.Empty<string>(), false);
            // A repeated field: the stored event joins the values, and the live limit classifies the same string.
            yield return new TestCaseData(new[] { "image/png", "application/json" }, false);
            yield return new TestCaseData(new[] { "application/wasm", "application/octet-stream" }, true);
        }

        [TestCaseSource(nameof(ContentTypeCases))]
        public void CaptureLimit_StoredClassification_AndLogPreview_Agree(string[] contentTypes, bool expectedBinary)
        {
            var headers = new HttpHeaders();
            foreach (var contentType in contentTypes)
                headers.Add("Content-Type", contentType);

            var liveLimit = MonitorSettings.GetBufferedResponseCaptureLimit(headers);
            var evt = CaptureBufferedTextResponse(headers);

            Assert.AreEqual(expectedBinary ? PreviewBytes : TextLimitBytes, liveLimit, "live capture limit");
            Assert.AreEqual(expectedBinary, evt.IsResponseBodyBinary, "stored classification");
            Assert.AreEqual(expectedBinary ? PreviewBytes : BodyBytes, evt.ResponseBody.Length, "stored body length");
            Assert.AreEqual(expectedBinary, evt.IsResponseBodyTruncated, "stored truncation");

            var preview = new StringBuilder();
            LoggingInterceptor.AppendBodyPreview(
                preview,
                Encoding.ASCII.GetBytes("abc"),
                3,
                truncated: false,
                contentType: contentTypes.Length == 0 ? null : string.Join(", ", contentTypes));
            Assert.AreEqual(expectedBinary, preview.ToString().StartsWith("<binary", StringComparison.Ordinal), "log preview");
        }

        [Test]
        public void DetectionSample_IsTheBoundOfTheNulSniff()
        {
            var body = new byte[MonitorBinaryContent.DetectionSampleBytes + 1];
            for (var i = 0; i < body.Length; i++)
                body[i] = (byte)'a';

            body[MonitorBinaryContent.DetectionSampleBytes] = 0;
            Assert.IsFalse(MonitorBinaryContent.IsLikelyBinaryPayload(body, null), "a NUL after the sample is not sniffed");

            body[MonitorBinaryContent.DetectionSampleBytes - 1] = 0;
            Assert.IsTrue(MonitorBinaryContent.IsLikelyBinaryPayload(body, null), "a NUL inside the sample is");
        }

        private static HttpMonitorEvent CaptureBufferedTextResponse(HttpHeaders headers)
        {
            var body = new byte[BodyBytes];
            for (var i = 0; i < body.Length; i++)
                body[i] = (byte)'a';

            AssertAsync.Run(async () =>
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/asset"));
                var handler = new MonitorHandler(new NullHandler(), request);
                var context = new RequestContext(request);
                handler.OnRequestStart(request, context);
                await handler.OnResponseStartAsync(200, headers, new MockResponseBodySource(body), context);
            });

            var history = new List<HttpMonitorEvent>();
            MonitorInterceptor.GetHistorySnapshot(history);
            Assert.AreEqual(1, history.Count);
            return history[0];
        }

        private sealed class NullHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
