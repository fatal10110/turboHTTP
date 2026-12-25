using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1872: the monitor redacts JSON and form bodies whose Content-Type is missing or names no media type.
    /// #1891: such a body is replaced whole while it still carries a content coding.
    /// </summary>
    [TestFixture]
    public sealed class MonitorUntypedBodyTests
    {
        private const string Secret = "SECRET-VALUE-1872";
        private const string JsonBody = "{\"access_token\":\"" + Secret + "\"}";
        private const string FormBody = "user=a&password=" + Secret;

        [SetUp]
        public void SetUp()
        {
            Reset();
        }

        [TearDown]
        public void TearDown()
        {
            Reset();
        }

        [Test]
        public void Form_WithoutAMediaType_IsRedacted([Values(null, "", "form", "form, x")] string contentType)
        {
            Assert.AreEqual(
                "user=a&password=%5BREDACTED%5D&p%61ssword=%5BREDACTED%5D",
                Redact("user=a&password=" + Secret + "&p%61ssword=" + Secret, contentType));
        }

        [Test]
        public void Json_WhoseContentTypeNamesNoMediaType_IsRedacted([Values("json", "json; charset=utf-8", ",")] string contentType)
        {
            Assert.AreEqual(
                "{\"access_token\":\"[REDACTED]\"}", Redact("{\"access_token\":\"" + Secret + "\"}", contentType));
        }

        [Test]
        public void TruncatedForm_WithoutContentType_IsRedacted()
        {
            Assert.AreEqual("a=1&password=%5BREDACTED%5D", Redact("a=1&password=SECR", null, isTruncated: true));
        }

        [Test]
        public void Form_WithoutContentType_UnderAContentCoding_IsReplaced()
        {
            Assert.AreEqual("[REDACTED]", Redact("password=" + Secret, null, contentEncoding: "br"));
        }

        [Test]
        public void GzipBody_WithoutContentType_IsReplacedInTheCapture(
            [Values(JsonBody, FormBody)] string text, [Values] bool truncated)
        {
            if (truncated)
                MonitorInterceptor.BinaryPreviewBytes = 16;

            var evt = Capture(Gzip(text), null, "gzip");

            Assert.AreEqual(RedactionPolicy.RedactedValue, Text(evt.RequestBody));
            Assert.AreEqual(RedactionPolicy.RedactedValue, Text(evt.ResponseBody));
            Assert.IsFalse(evt.IsRequestBodyBinary);
            Assert.IsFalse(evt.IsResponseBodyBinary);
            Assert.AreEqual(truncated, evt.IsRequestBodyTruncated);
            Assert.AreEqual(truncated, evt.IsResponseBodyTruncated);
        }

        [Test]
        public void GzipBody_WithoutContentType_KeptByTheCapturePolicy_IsReplacedOutsideTheMonitor(
            [Values(JsonBody, FormBody)] string text)
        {
            MonitorInterceptor.RedactionPolicy = RedactionPolicy.None;
            var body = Gzip(text);

            var evt = Capture(body, null, "gzip");

            CollectionAssert.AreEqual(body, evt.RequestBody.ToArray());
            CollectionAssert.AreEqual(body, evt.ResponseBody.ToArray());
            Assert.AreEqual(RedactionPolicy.RedactedValue, evt.GetRedactedRequestBodyAsString());
            Assert.AreEqual(RedactionPolicy.RedactedValue, evt.GetRedactedResponseBodyAsString());
        }

        [TestCase(null, "br")]
        [TestCase(null, "x-unknown")]
        [TestCase(null, "identity, GZIP")]
        [TestCase("", "gzip")]
        [TestCase("json", "gzip")]
        public void CodedBody_WithoutAMediaType_IsReplaced(string contentType, string contentEncoding)
        {
            // Neither JSON nor a form to look at, and not valid data of the coding it names.
            Assert.AreEqual("[REDACTED]", Redact("\u0001\u0002 opaque", contentType, contentEncoding: contentEncoding));
            Assert.AreEqual(
                "[REDACTED]", Redact("\u0001\u0002", contentType, isTruncated: true, contentEncoding: contentEncoding));
        }

        [Test]
        public void IdentityOrEmptyContentEncoding_IsNoCoding([Values("", " ", ",", "identity", "Identity, ")] string contentEncoding)
        {
            Assert.IsNull(Redact("plain text", null, contentEncoding: contentEncoding));
            Assert.AreEqual(
                "{\"access_token\":\"[REDACTED]\"}", Redact(JsonBody, null, contentEncoding: contentEncoding));
        }

        [Test]
        public void CodedBody_OfAMediaTypeThatIsNotRedacted_IsKeptByteForByte(
            [Values("text/plain", "image/png", "application/octet-stream")] string contentType,
            [Values("gzip", "br")] string contentEncoding)
        {
            var body = Gzip(JsonBody);

            var evt = Capture(body, contentType, contentEncoding);

            CollectionAssert.AreEqual(body, evt.RequestBody.ToArray());
            CollectionAssert.AreEqual(body, evt.ResponseBody.ToArray());
        }

        [TestCase(null, "a=1&b=2")]
        [TestCase("json", "a=1&b=2")]
        [TestCase(null, "The password=x is wrong")]
        [TestCase(null, "\u0001&password=x")]
        [TestCase("text/plain", "password=x")]
        public void OtherBody_IsKept(string contentType, string body)
        {
            Assert.IsNull(Redact(body, contentType));
        }

        // Not a [TestCase] argument: an IL2CPP player drops a NUL at the end of an attribute string. A literal in a
        // method body keeps it (#1514, #1906).
        [Test]
        public void BodyWithTrailingNul_IsKept()
        {
            Assert.IsNull(Redact("password=x" + (char)0, contentType: null));
        }

        // Null when the body is kept as it is.
        private static string Redact(
            string body, string contentType, bool isTruncated = false, string contentEncoding = null)
        {
            var headers = new Dictionary<string, string>();
            if (contentType != null)
                headers["Content-Type"] = contentType;
            if (contentEncoding != null)
                headers["Content-Encoding"] = contentEncoding;
            return MonitorBodyRedaction.TryRedact(
                Encoding.UTF8.GetBytes(body), headers, isTruncated, int.MaxValue, out var redacted)
                ? Encoding.UTF8.GetString(redacted)
                : null;
        }

        // Sends the body as the request and gets the same body back as the response.
        private static HttpMonitorEvent Capture(byte[] body, string contentType, string contentEncoding)
        {
            var transport = new MockTransport();
            transport.EnqueueResponse(HttpStatusCode.OK, Headers(contentType, contentEncoding), body);
            var request = new UHttpRequest(
                HttpMethod.POST, new Uri("https://api.example.test/items"), Headers(contentType, contentEncoding), body);

            using (MonitorInterceptor.AttachViewer())
            {
                AssertAsync.Run(async () =>
                {
                    var pipeline = new TestInterceptorPipeline(
                        new IHttpInterceptor[] { new MonitorInterceptor() }, transport);
                    await pipeline.ExecuteAsync(request, new RequestContext(request));
                });
            }

            var snapshot = new List<HttpMonitorEvent>();
            MonitorInterceptor.GetHistorySnapshot(snapshot);
            Assert.AreEqual(1, snapshot.Count);
            return snapshot[0];
        }

        private static HttpHeaders Headers(string contentType, string contentEncoding)
        {
            var headers = new HttpHeaders();
            if (contentType != null)
                headers.Set("Content-Type", contentType);
            headers.Set("Content-Encoding", contentEncoding);
            return headers;
        }

        private static byte[] Gzip(string text)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                gzip.Write(bytes, 0, bytes.Length);
            }

            return output.ToArray();
        }

        private static string Text(ReadOnlyMemory<byte> body)
        {
            return Encoding.UTF8.GetString(body.ToArray());
        }

        private static void Reset()
        {
            MonitorInterceptor.CaptureEnabled = true;
            MonitorInterceptor.CaptureWithoutViewer = false;
            MonitorInterceptor.RedactionPolicy = null;
            MonitorInterceptor.HeaderValueTransform = null;
            MonitorInterceptor.DiagnosticLogger = null;
            MonitorInterceptor.HistoryCapacity = 1000;
            MonitorInterceptor.MaxCaptureSizeBytes = 5 * 1024 * 1024;
            MonitorInterceptor.BinaryPreviewBytes = 64 * 1024;
            MonitorInterceptor.MaxTotalCaptureBytes = 32L * 1024 * 1024;
            MonitorInterceptor.ClearHistory();
        }
    }
}
