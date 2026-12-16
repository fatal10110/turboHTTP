using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Editor;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #1368: an exported <c>multipart/form-data</c> body has its sensitive parts redacted whatever the capture
    /// policy was, and a truncated multipart capture is exported only as the placeholder.
    /// </summary>
    [TestFixture]
    public class HttpMonitorExportMultipartTests
    {
        private const string Password = "MULTIPART-SECRET-9d3";
        private const string Boundary = "export-boundary";

        private static readonly string Body =
            "--" + Boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"username\"\r\n\r\n" +
            "alice\r\n" +
            "--" + Boundary + "\r\n" +
            "Content-Disposition: form-data; name=\"password\"\r\n\r\n" +
            Password + "\r\n" +
            "--" + Boundary + "--\r\n";

        [TestCase(false, TestName = "Export_MultipartPasswordPart_IsRedacted")]
        [TestCase(true, TestName = "Export_TruncatedMultipart_IsPlaceholderOnly")]
        public void Export_MultipartBody_HoldsNoRawPassword(bool truncated)
        {
            var body = Encoding.UTF8.GetBytes(Body);
            var json = HttpMonitorWindow.BuildExportJson(CreateEvent(body, truncated), RedactionPolicy.None, includeBodies: true);

            Assert.That(json, Does.Not.Contain(Password));
            Assert.That(json, Does.Not.Contain(Convert.ToBase64String(body)));
            if (truncated)
            {
                Assert.That(json, Does.Not.Contain("alice"), "a truncated multipart body is kept only as the placeholder");
            }
            else
            {
                StringAssert.Contains("alice", json);
                StringAssert.Contains("[REDACTED]", json);
            }
        }

        private static HttpMonitorEvent CreateEvent(byte[] body, bool truncated)
        {
            return new HttpMonitorEvent(
                id: "multipart",
                timestamp: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                method: "POST",
                url: "https://auth.example.test/login",
                requestHeaders: new Dictionary<string, string>
                {
                    { "Content-Type", "multipart/form-data; boundary=" + Boundary }
                },
                requestBody: body,
                requestBodyCaptureNote: string.Empty,
                originalRequestBodySize: truncated ? body.Length * 2 : body.Length,
                isRequestBodyTruncated: truncated,
                isRequestBodyBinary: false,
                statusCode: 200,
                statusText: "OK",
                responseHeaders: new Dictionary<string, string>(),
                responseBody: Array.Empty<byte>(),
                originalResponseBodySize: 0,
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
