using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1368: the Monitor redacts <c>multipart/form-data</c> parts whose Content-Disposition name
    /// (RFC 7578 section 4.2) is a sensitive form field, and keeps a malformed, truncated or over-limit
    /// multipart body only as the placeholder.
    /// </summary>
    public class MonitorMultipartRedactionTests
    {
        private const string Password = "pw-SECRET-77e";
        private const string Boundary = "XyZ-boundary";
        private const string ContentType = "multipart/form-data; boundary=" + Boundary;
        private const string Placeholder = "[REDACTED]";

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
        public void CapturedMultipartRequest_PasswordPartIsRedacted_OtherPartsKept()
        {
            var body = "--" + Boundary + "\r\n" +
                       "Content-Disposition: form-data; name=\"username\"\r\n\r\n" +
                       "alice\r\n" +
                       "--" + Boundary + "\r\n" +
                       "Content-Disposition: form-data; name=\"password\"\r\n\r\n" +
                       Password + "\r\n" +
                       "--" + Boundary + "--\r\n";

            var evt = Capture(body, ContentType);

            var text = evt.GetRequestBodyAsString();
            Assert.That(text, Does.Not.Contain(Password));
            Assert.AreEqual(body.Replace(Password, Placeholder), text);
        }

        [Test]
        public void QuotedName_FilePartsAndFilenameStar_PreambleAndEpilogue_AreHandled()
        {
            var body = "preamble text\r\n" +
                       "--" + Boundary + "\r\n" +
                       "Content-Disposition: form-data; name=\"password\"\r\n\r\n" +
                       Password + "\r\n" +
                       "--" + Boundary + "\r\n" +
                       "Content-Disposition: form-data; name=\"avatar\"; filename=\"password.txt\"; " +
                       "filename*=UTF-8''password%E2%82%AC.txt\r\n" +
                       "Content-Type: text/plain\r\n\r\n" +
                       "file-bytes\r\n" +
                       "--" + Boundary + "\r\n" +
                       "Content-Disposition: form-data; name=\"token\"; filename=\"t.bin\"\r\n" +
                       "Content-Type: application/octet-stream\r\n\r\n" +
                       Password + "-file\r\n" +
                       "--" + Boundary + "--\r\n" +
                       "epilogue " + "\r\n";

            var redacted = Redact(body, ContentType);

            Assert.AreEqual(
                body.Replace(Password + "-file", Placeholder).Replace(Password, Placeholder),
                redacted,
                "a file part is kept unless its name is sensitive; filename never names the field");
        }

        [TestCase("Content-Disposition: form-data; name=password", TestName = "Multipart_UnquotedName_IsRedacted")]
        [TestCase("Content-Disposition: form-data; name=\"Pass-Word\"", TestName = "Multipart_NameMatchesFormatInsensitively")]
        [TestCase("Content-Disposition: form-data; name=\"pass%77ord\"", TestName = "Multipart_PercentEncodedName_IsRedacted")]
        [TestCase("Content-Disposition: form-data; name*=UTF-8''pass%77ord", TestName = "Multipart_Rfc2231NameStar_IsRedacted")]
        [TestCase("content-disposition: FORM-DATA;\r\n\tname=\"password\"", TestName = "Multipart_FoldedDispositionHeader_IsRedacted")]
        [TestCase("Content-Disposition: form-data; name=\"password\"; filename=\"pw.txt\"", TestName = "Multipart_SensitiveFilePart_IsRedacted")]
        public void SensitivePartName_Variants_AreRedacted(string dispositionHeader)
        {
            var body = "--" + Boundary + "\r\n" + dispositionHeader + "\r\n\r\n" + Password + "\r\n" +
                       "--" + Boundary + "--";

            Assert.AreEqual(body.Replace(Password, Placeholder), Redact(body, ContentType));
        }

        [Test]
        public void BareLfLineBreaks_AndQuotedBoundaryWithSpace_AreParsed()
        {
            const string boundary = "simple boundary";
            var body = "--" + boundary + "\n" +
                       "Content-Disposition: form-data; name=\"user\"\n\n" +
                       "alice\n" +
                       "--" + boundary + "  \n" +
                       "Content-Disposition: form-data; name=\"client_secret\"\n\n" +
                       Password + "\n" +
                       "--" + boundary + "--\n";

            Assert.AreEqual(
                body.Replace(Password, Placeholder),
                Redact(body, "multipart/form-data; charset=utf-8; boundary=\"" + boundary + "\""));
        }

        [Test]
        public void NoSensitivePart_BodyIsKeptAsIs()
        {
            var body = "--" + Boundary + "\r\n" +
                       "Content-Disposition: form-data; name=\"note\"; filename=\"password\"\r\n\r\n" +
                       "hello\r\n" +
                       "--" + Boundary + "--\r\n";

            Assert.IsFalse(TryRedact(body, ContentType, isTruncated: false, out _));
        }

        [TestCase("missing-close", TestName = "Multipart_MissingCloseDelimiter_IsPlaceholder")]
        [TestCase("missing-boundary", TestName = "Multipart_MissingBoundaryParameter_IsPlaceholder")]
        [TestCase("long-boundary", TestName = "Multipart_BoundaryOver70Chars_IsPlaceholder")]
        [TestCase("no-disposition", TestName = "Multipart_PartWithoutDisposition_IsPlaceholder")]
        [TestCase("no-name", TestName = "Multipart_PartWithoutName_IsPlaceholder")]
        [TestCase("huge-headers", TestName = "Multipart_PartHeadersOverLimit_IsPlaceholder")]
        [TestCase("invalid-utf8", TestName = "Multipart_InvalidUtf8Header_IsPlaceholder")]
        [TestCase("no-delimiter", TestName = "Multipart_NoDelimiter_IsPlaceholder")]
        [TestCase("encoded", TestName = "Multipart_WithContentCoding_IsPlaceholder")]
        [TestCase("truncated", TestName = "Multipart_TruncatedCapture_IsPlaceholder")]
        public void MalformedOrTruncatedMultipart_IsKeptOnlyAsPlaceholder(string variant)
        {
            var contentType = ContentType;
            var contentEncoding = (string)null;
            var truncated = false;
            var passwordPart = "--" + Boundary + "\r\n" +
                               "Content-Disposition: form-data; name=\"password\"\r\n\r\n" +
                               Password + "\r\n";
            var body = passwordPart + "--" + Boundary + "--\r\n";
            switch (variant)
            {
                case "missing-close":
                    body = passwordPart;
                    break;
                case "missing-boundary":
                    contentType = "multipart/form-data";
                    break;
                case "long-boundary":
                    var longBoundary = new string('b', MultipartFormRedaction.MaxBoundaryLength + 1);
                    contentType = "multipart/form-data; boundary=" + longBoundary;
                    body = body.Replace(Boundary, longBoundary);
                    break;
                case "no-disposition":
                    body = "--" + Boundary + "\r\nContent-Type: text/plain\r\n\r\n" + Password + "\r\n--" + Boundary + "--";
                    break;
                case "no-name":
                    body = body.Replace("name=\"password\"", "filename=\"password\"");
                    break;
                case "huge-headers":
                    body = body.Replace(
                        "\r\n\r\n",
                        "\r\nX-Pad: " + new string('a', MultipartFormRedaction.MaxPartHeaderBytes) + "\r\n\r\n");
                    break;
                case "invalid-utf8":
                    body = body.Replace("name=\"password\"", "name=\"password\"; x=\"￿\"");
                    break;
                case "no-delimiter":
                    body = "password=" + Password;
                    break;
                case "encoded":
                    contentEncoding = "gzip";
                    break;
                case "truncated":
                    truncated = true;
                    break;
            }

            var bytes = Encoding.UTF8.GetBytes(body);
            if (variant == "invalid-utf8")
            {
                // Replace the U+FFFF encoding (EF BF BF) by a lone continuation byte: invalid UTF-8.
                var index = IndexOf(bytes, new byte[] { 0xEF, 0xBF, 0xBF });
                bytes[index] = 0x80;
                bytes[index + 1] = (byte)'a';
                bytes[index + 2] = (byte)'a';
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Content-Type", contentType }
            };
            if (contentEncoding != null)
                headers["Content-Encoding"] = contentEncoding;

            Assert.IsTrue(MonitorBodyRedaction.TryRedact(bytes, headers, truncated, int.MaxValue, out var redacted));
            Assert.AreEqual(Placeholder, Encoding.UTF8.GetString(redacted));
        }

        [Test]
        public void PartCount_IsBounded()
        {
            var atLimit = BuildParts(MultipartFormRedaction.MaxParts);
            Assert.IsFalse(TryRedact(atLimit, ContentType, isTruncated: false, out _), "MaxParts parts are parsed");

            var overLimit = BuildParts(MultipartFormRedaction.MaxParts + 1);
            Assert.IsTrue(TryRedact(overLimit, ContentType, isTruncated: false, out var redacted));
            Assert.AreEqual(Placeholder, redacted);
        }

        [Test]
        public void HeaderBlockOfManyFoldLines_NearTheBound_IsParsedAndRedacted()
        {
            // obs-fold continuation lines are unfolded in one builder per field (review of #1368): a part
            // header block close to MaxPartHeaderBytes made of short fold lines still parses, the folded
            // Content-Disposition is read, and the password part is redacted.
            var headers = new StringBuilder();
            headers.Append("Content-Disposition: form-data;\r\n name=\"password\"\r\n");
            headers.Append("X-Fold: start\r\n");
            var foldLines = (MultipartFormRedaction.MaxPartHeaderBytes - 256) / 4;
            for (int i = 0; i < foldLines; i++)
                headers.Append(" a\r\n");
            Assert.Less(headers.Length + 2, MultipartFormRedaction.MaxPartHeaderBytes, "stays within the bound");

            var body = "--" + Boundary + "\r\n" +
                       headers + "\r\n" +
                       Password + "\r\n" +
                       "--" + Boundary + "\r\n" +
                       "Content-Disposition: form-data; name=\"username\"\r\n\r\n" +
                       "alice\r\n" +
                       "--" + Boundary + "--\r\n";

            var redacted = Redact(body, ContentType);

            Assert.That(redacted, Does.Not.Contain(Password));
            Assert.AreEqual(body.Replace(Password, Placeholder), redacted);
        }

        [Test]
        public void MultipartMixed_IsNotParsed()
        {
            var body = "--" + Boundary + "\r\nContent-Type: text/plain\r\n\r\nhello\r\n--" + Boundary + "--";
            Assert.IsFalse(TryRedact(body, "multipart/mixed; boundary=" + Boundary, isTruncated: false, out _));
        }

        private static string BuildParts(int count)
        {
            var builder = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                builder.Append("--").Append(Boundary).Append("\r\n")
                    .Append("Content-Disposition: form-data; name=\"f").Append(i).Append("\"\r\n\r\nv\r\n");
            }

            return builder.Append("--").Append(Boundary).Append("--").ToString();
        }

        private static string Redact(string body, string contentType)
        {
            Assert.IsTrue(TryRedact(body, contentType, isTruncated: false, out var redacted), "the body changed");
            return redacted;
        }

        private static bool TryRedact(string body, string contentType, bool isTruncated, out string redacted)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Content-Type", contentType }
            };
            var changed = MonitorBodyRedaction.TryRedact(
                Encoding.UTF8.GetBytes(body),
                headers,
                isTruncated,
                int.MaxValue,
                out var bytes);
            redacted = changed ? Encoding.UTF8.GetString(bytes) : null;
            return changed;
        }

        private static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                var match = true;
                for (int j = 0; j < needle.Length && match; j++)
                    match = haystack[i + j] == needle[j];
                if (match)
                    return i;
            }

            return -1;
        }

        private static HttpMonitorEvent Capture(string body, string contentType)
        {
            var requestHeaders = new HttpHeaders();
            requestHeaders.Set("Content-Type", contentType);
            var transport = new MockTransport();
            transport.EnqueueResponse(HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>());
            var request = new UHttpRequest(
                HttpMethod.POST,
                new Uri("https://auth.example.test/login"),
                requestHeaders,
                Encoding.UTF8.GetBytes(body));

            using (MonitorInterceptor.AttachViewer())
            {
                AssertAsync.Run(async () =>
                {
                    var pipeline = new TestInterceptorPipeline(
                        new IHttpInterceptor[] { new MonitorInterceptor() },
                        transport);
                    await pipeline.ExecuteAsync(request, new RequestContext(request));
                });
            }

            var snapshot = new List<HttpMonitorEvent>();
            MonitorInterceptor.GetHistorySnapshot(snapshot);
            Assert.AreEqual(1, snapshot.Count);
            return snapshot[0];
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
