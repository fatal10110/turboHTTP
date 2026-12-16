using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1368: recordings redact <c>multipart/form-data</c> parts whose Content-Disposition name is a sensitive
    /// form field (request and response bodies, the request-body digest included), keep other parts as sent,
    /// and store a malformed multipart body only as the placeholder.
    /// </summary>
    [TestFixture]
    public class RecordReplayMultipartRedactionTests
    {
        private const string PasswordSecret = "PASSWORD-SECRET-6b1";
        private const string TokenSecret = "TOKEN-SECRET-7c2";
        private const string Boundary = "rr-boundary-42";
        private const string ContentType = "multipart/form-data; boundary=" + Boundary;

        private static readonly string RequestBody =
            "--" + Boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"username\"\r\n\r\n" +
            "alice\r\n" +
            "--" + Boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"password\"\r\n\r\n" +
            PasswordSecret + "\r\n" +
            "--" + Boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"avatar\"; filename=\"a.png\"\r\n" +
            "Content-Type: image/png\r\n\r\n" +
            "PNG-BYTES\r\n" +
            "--" + Boundary + "--\r\n";

        private static readonly string ResponseBody =
            "--" + Boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"access_token\"\r\n\r\n" +
            TokenSecret + "\r\n" +
            "--" + Boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"token_type\"\r\n\r\n" +
            "Bearer\r\n" +
            "--" + Boundary + "--\r\n";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-multipart-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [Test]
        public void MultipartRequestAndResponse_SensitivePartsAreRedacted_AndReplayMatches()
        {
            var forwarded = Record(RequestBody, Encoding.UTF8.GetBytes(ResponseBody), contentEncoding: null);
            Assert.That(forwarded, Does.Contain(TokenSecret), "the caller still gets the real response");

            var decoded = DecodedRecording();
            Assert.That(decoded, Does.Not.Contain(PasswordSecret));
            Assert.That(decoded, Does.Not.Contain(TokenSecret));
            StringAssert.Contains(RequestBody.Replace(PasswordSecret, "[REDACTED]"), decoded);
            StringAssert.Contains(ResponseBody.Replace(TokenSecret, "[REDACTED]"), decoded);

            // The request digest is taken over the redacted body on both sides, so the same request matches.
            using var replay = new RecordReplayTransport(
                innerTransport: null,
                new RecordReplayTransportOptions
                {
                    Mode = RecordReplayMode.Replay,
                    RecordingPath = _path,
                    MismatchPolicy = RecordReplayMismatchPolicy.Strict
                });
            var replayed = Send(replay, RequestBody);
            Assert.AreEqual(HttpStatusCode.OK, replayed.StatusCode);
            Assert.AreEqual(
                ResponseBody.Replace(TokenSecret, "[REDACTED]"),
                replayed.GetBodyAsString(Encoding.UTF8));
        }

        [Test]
        public void GzipMultipartResponse_IsDecodedAndRedacted()
        {
            byte[] compressed;
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
                {
                    var raw = Encoding.UTF8.GetBytes(ResponseBody);
                    gzip.Write(raw, 0, raw.Length);
                }

                compressed = output.ToArray();
            }

            Record(RequestBody, compressed, contentEncoding: "gzip");

            var decoded = DecodedRecording();
            Assert.That(decoded, Does.Not.Contain(TokenSecret));
            StringAssert.Contains(ResponseBody.Replace(TokenSecret, "[REDACTED]"), decoded);
            Assert.That(File.ReadAllText(_path), Does.Not.Contain("\"Content-Encoding\""), "the stored body is identity");
        }

        [Test]
        public void MalformedMultipartRequest_IsStoredOnlyAsPlaceholder()
        {
            var truncated = RequestBody.Substring(0, RequestBody.IndexOf("--" + Boundary + "--", StringComparison.Ordinal));
            Record(truncated, Encoding.UTF8.GetBytes("ok"), contentEncoding: null);

            var text = File.ReadAllText(_path);
            var requestBody = Regex.Match(text, "\"RequestBodyBase64\"\\s*:\\s*\"([^\"]*)\"");
            Assert.IsTrue(requestBody.Success);
            Assert.AreEqual(
                "[REDACTED]",
                Encoding.UTF8.GetString(Convert.FromBase64String(requestBody.Groups[1].Value)));
            Assert.That(DecodedRecording(), Does.Not.Contain(PasswordSecret));
        }

        private string Record(string requestBody, byte[] responseBody, string contentEncoding)
        {
            var responseHeaders = new HttpHeaders();
            responseHeaders.Set("Content-Type", ContentType);
            if (contentEncoding != null)
                responseHeaders.Set("Content-Encoding", contentEncoding);
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, responseHeaders, responseBody);

            using var recorder = new RecordReplayTransport(
                inner,
                new RecordReplayTransportOptions { Mode = RecordReplayMode.Record, RecordingPath = _path });
            var response = Send(recorder, requestBody);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            recorder.SaveRecordings();
            return contentEncoding == null ? response.GetBodyAsString(Encoding.UTF8) : null;
        }

        private static UHttpResponse Send(RecordReplayTransport transport, string body)
        {
            UHttpResponse response = null;
            AssertAsync.Run(async () =>
            {
                var pipeline = new TestInterceptorPipeline(Array.Empty<IHttpInterceptor>(), transport);
                var headers = new HttpHeaders();
                headers.Set("Content-Type", ContentType);
                var request = new UHttpRequest(
                    HttpMethod.POST,
                    new Uri("https://auth.example.test/login"),
                    headers,
                    Encoding.UTF8.GetBytes(body));
                response = await pipeline.ExecuteAsync(request, new RequestContext(request));
            });

            return response;
        }

        // File text plus every base64 field decoded, so a secret hidden in a body is found too.
        private string DecodedRecording()
        {
            var text = File.ReadAllText(_path);
            var builder = new StringBuilder(text);
            foreach (Match match in Regex.Matches(text, "\"\\w*Base64\"\\s*:\\s*\"([^\"]*)\""))
            {
                builder.Append('\n').Append(Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value)));
            }

            return builder.ToString();
        }
    }
}
