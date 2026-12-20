using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// Peer-controlled text (body previews, error messages, response headers) must not forge log
    /// lines or inject terminal escape sequences into the LoggingInterceptor sink (#1051).
    /// </summary>
    public class LoggingEscapeTests
    {
        private const string ForgedLine =
            "ok\r\n[TurboHTTP][ERROR] X GET https://bank.example/ -> ERROR (1ms)\u001b[2J\u001b[31mred\u001b[0m";

        private const string EscapedForgedLine =
            "ok\\r\\n[TurboHTTP][ERROR] X GET https://bank.example/ -> ERROR (1ms)\\x1b[2J\\x1b[31mred\\x1b[0m";

        [Test]
        public void RequestBodyPreview_EscapesControlCharacters()
        {
            var logs = RunDetailed(
                new MockTransport(),
                new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload"))
                    .WithBody(Encoding.UTF8.GetBytes(ForgedLine)));

            var requestLog = logs[0];
            AssertOnlyStructuralLineBreaks(requestLog, expectedLineFeeds: 1);
            Assert.That(requestLog, Does.EndWith("\n  Body: " + EscapedForgedLine));
        }

        [Test]
        public void ResponseBodyPreview_EscapesControlCharacters()
        {
            var logs = RunDetailed(
                new MockTransport(HttpStatusCode.OK, null, Encoding.UTF8.GetBytes(ForgedLine)),
                new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/api")));

            var completion = FindSingle(logs, "<= GET");
            AssertOnlyStructuralLineBreaks(completion, expectedLineFeeds: 1);
            Assert.That(completion, Does.EndWith("\n  Body: " + EscapedForgedLine));
        }

        [Test]
        public void ResponseBodyPreview_TruncatedPreview_StillEscaped()
        {
            var body = new StringBuilder();
            while (body.Length < 600)
                body.Append("line\n");

            var logs = RunDetailed(
                new MockTransport(HttpStatusCode.OK, null, Encoding.UTF8.GetBytes(body.ToString())),
                new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/api")));

            var completion = FindSingle(logs, "<= GET");
            AssertOnlyStructuralLineBreaks(completion, expectedLineFeeds: 1);
            Assert.That(completion, Does.Contain("\n  Body: line\\nline\\n"));
            Assert.That(completion, Does.EndWith("..."));
        }

        [Test]
        public void RequestBody_WithNul_LogsBinaryMarkerWithFullLength()
        {
            var bytes = new byte[600];
            bytes[0] = (byte)'o';
            bytes[1] = (byte)'k';
            bytes[2] = 0;
            bytes[3] = (byte)'\n';

            var logs = RunDetailed(
                new MockTransport(),
                new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload")).WithBody(bytes));

            Assert.That(logs[0], Does.EndWith("\n  Body: <binary 600 bytes>"));
        }

        [Test]
        public void RequestBody_BinaryContentType_LogsBinaryMarker()
        {
            var logs = RunDetailed(
                new MockTransport(),
                new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload"))
                    .WithHeader("Content-Type", "application/octet-stream")
                    .WithBody(Encoding.UTF8.GetBytes(ForgedLine)));

            Assert.That(
                logs[0],
                Does.EndWith("\n  Body: <binary " + Encoding.UTF8.GetByteCount(ForgedLine) + " bytes>"));
        }

        [Test]
        public void ResponseBody_BinaryContentType_LogsBinaryMarker()
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "image/png");
            var bytes = Encoding.UTF8.GetBytes(ForgedLine);

            var logs = RunDetailed(
                new MockTransport(HttpStatusCode.OK, headers, bytes),
                new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/img")));

            var completion = FindSingle(logs, "<= GET");
            Assert.That(completion, Does.EndWith("\n  Body: <binary " + bytes.Length + " bytes>"));
            Assert.That(completion, Does.Not.Contain("bank.example"));
        }

        [Test]
        public void ResponseBody_WithNul_LogsBinaryMarkerWithFullLength()
        {
            var bytes = new byte[1200];
            bytes[0] = 0x89;
            bytes[1] = 0;
            bytes[2] = 0x1b;

            var logs = RunDetailed(
                new MockTransport(HttpStatusCode.OK, null, bytes),
                new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/blob")));

            var completion = FindSingle(logs, "<= GET");
            Assert.That(completion, Does.EndWith("\n  Body: <binary 1200 bytes>"));
        }

        [Test]
        public void ResponseHeaderValues_AreEscaped()
        {
            var headers = new HttpHeaders();
            // Past the #522 call-site check: the logger must escape whatever a collection holds.
            headers.AddUnvalidatedForTesting("X-Evil", "a\r\n[TurboHTTP] forged\u001b[0m");

            var logs = RunDetailed(
                new MockTransport(HttpStatusCode.OK, headers, null),
                new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/api")),
                logHeaders: true);

            var responseLog = FindSingle(logs, "<- GET");
            Assert.That(responseLog, Does.Contain("\n    X-Evil: a\\r\\n[TurboHTTP] forged\\x1b[0m"));
            AssertOnlyStructuralLineBreaks(responseLog, expectedLineFeeds: 2);
        }

        [Test]
        public void ErrorMessage_EscapesControlCharacters()
        {
            var logs = new List<string>();
            var interceptor = new LoggingInterceptor(msg => logs.Add(msg));
            var transport = new MockTransport((req, ctx, ct) =>
            {
                throw new UHttpException(new UHttpError(UHttpErrorType.NetworkError, ForgedLine));
            });
            var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));

            AssertAsync.ThrowsAsync<UHttpException, UHttpResponse>(
                () => pipeline.ExecuteAsync(request, new RequestContext(request)));

            var errorLog = FindSingle(logs, "[TurboHTTP][ERROR] X GET");
            AssertOnlyStructuralLineBreaks(errorLog, expectedLineFeeds: 1);
            Assert.That(errorLog, Does.Contain("ms)\n  "));
            Assert.That(errorLog, Does.Contain(EscapedForgedLine));
        }

        [Test]
        public void EscapeForLog_MapsControlAndLineSeparatorCharacters()
        {
            Assert.AreEqual(
                "\\0\\t\\x01\\x1f\\x7f\\u0085\\u009b\\u2028\\u2029",
                LoggingInterceptor.EscapeForLog("\0\t\u0001\u001f\u007f\u0085\u009b\u2028\u2029"));
            Assert.IsNull(LoggingInterceptor.EscapeForLog(null));

            const string plain = "{\"a\":\"b\\\\c\"} caf\u00e9 \u2713";
            Assert.AreSame(plain, LoggingInterceptor.EscapeForLog(plain));
        }

        private static List<string> RunDetailed(
            MockTransport transport,
            UHttpRequest request,
            bool logHeaders = false)
        {
            var logs = new List<string>();
            var interceptor = new LoggingInterceptor(
                msg => logs.Add(msg),
                LoggingInterceptor.LogLevel.Detailed,
                logHeaders: logHeaders,
                logBody: true);
            var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);

            Task.Run(async () =>
            {
                using (var response = await pipeline.ExecuteAsync(request, new RequestContext(request)))
                {
                }
            }).GetAwaiter().GetResult();

            return logs;
        }

        private static string FindSingle(List<string> logs, string marker)
        {
            var found = logs.FindAll(l => l.Contains(marker));
            Assert.AreEqual(1, found.Count, "Expected one log containing '" + marker + "':\n" + string.Join("\n---\n", logs));
            return found[0];
        }

        private static void AssertOnlyStructuralLineBreaks(string log, int expectedLineFeeds)
        {
            var lineFeeds = 0;
            foreach (var c in log)
            {
                if (c == '\n')
                    lineFeeds++;
                Assert.That(c != '\r' && c != '\u001b' && c != '\0', "Raw control character in log: " + log);
            }

            Assert.AreEqual(expectedLineFeeds, lineFeeds, "Unexpected line breaks in log: " + log);
        }
    }
}
