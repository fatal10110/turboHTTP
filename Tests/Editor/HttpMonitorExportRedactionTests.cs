using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Editor;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// #1009: the HTTP Monitor export (and the window's header masking) use the active capture policy plus
    /// the default sensitive headers, redact URLs in the URL, headers, error text and timeline, and omit
    /// bodies unless the user opts in. #478 / #1059: the export redacts timeline values again. #1058: included
    /// bodies have sensitive JSON and form fields redacted whatever the capture policy was.
    /// </summary>
    [TestFixture]
    public class HttpMonitorExportRedactionTests
    {
        private const string QuerySecret = "QUERY-SECRET-71a";
        private const string CustomSecret = "CUSTOM-SECRET-2b8";
        private const string BearerSecret = "BEARER-SECRET-c09";
        private const string ApiKeySecret = "APIKEY-SECRET-d4e";
        private const string BodySecret = "BODY-SECRET-f35";
        private const string CodeSecret = "CODE-SECRET-605";

        [Test]
        public void Export_RedactsWithActivePolicyPlusDefaults_AndOmitsBodies()
        {
            // Capture-time redaction off (raw values captured) but a custom sensitive header configured.
            var active = RedactionPolicy.None.WithSensitiveHeaders("X-Custom-Secret");
            var json = HttpMonitorWindow.BuildExportJson(CreateRawEvent(), active, includeBodies: false);

            foreach (var secret in new[] { QuerySecret, CustomSecret, BearerSecret, ApiKeySecret, BodySecret, CodeSecret })
                Assert.That(json, Does.Not.Contain(secret), "export contains " + secret);
            StringAssert.Contains("access_token=[REDACTED]", json);
            StringAssert.IsMatch("\"omitted\"\\s*:\\s*true", json);
            StringAssert.IsMatch("\"value\"\\s*:\\s*\"application/json\"", json);
        }

        [Test]
        public void Export_IncludesBodiesOnlyWhenOptedIn_WithSensitiveFieldsRedacted()
        {
            // #1058: the event was captured raw (policy None); the export still redacts body fields.
            var json = HttpMonitorWindow.BuildExportJson(CreateRawEvent(), RedactionPolicy.None, includeBodies: true);

            Assert.That(json, Does.Not.Contain(BodySecret));
            StringAssert.Contains("access_token", json);
            StringAssert.Contains(RedactionPolicy.RedactedValue, json);
            StringAssert.IsMatch("\"omitted\"\\s*:\\s*false", json);
            Assert.That(json, Does.Not.Contain(BearerSecret));
            Assert.That(json, Does.Not.Contain(QuerySecret));
        }

        [Test]
        public void Export_RedactsLoginFormBodyAndTokenResponse()
        {
            var form = Encoding.UTF8.GetBytes("username=alice&password=" + BodySecret);
            var token = Encoding.UTF8.GetBytes("{\"token_type\":\"bearer\",\"refresh_token\":\"" + BodySecret + "\"}");
            var evt = new HttpMonitorEvent(
                id: "login",
                timestamp: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                method: "POST",
                url: "https://auth.example.test/token",
                requestHeaders: new Dictionary<string, string> { { "Content-Type", "application/x-www-form-urlencoded" } },
                requestBody: form,
                requestBodyCaptureNote: string.Empty,
                originalRequestBodySize: form.Length,
                isRequestBodyTruncated: false,
                isRequestBodyBinary: false,
                statusCode: 200,
                statusText: "OK",
                responseHeaders: new Dictionary<string, string> { { "Content-Type", "application/json" } },
                responseBody: token,
                originalResponseBodySize: token.Length,
                isResponseBodyTruncated: false,
                isResponseBodyBinary: false,
                elapsedTime: TimeSpan.FromMilliseconds(5),
                timeline: new List<HttpMonitorTimelineEvent>(),
                error: string.Empty,
                errorType: null,
                failureKind: HttpMonitorFailureKind.None);

            var json = HttpMonitorWindow.BuildExportJson(evt, RedactionPolicy.None, includeBodies: true);

            Assert.That(json, Does.Not.Contain(BodySecret));
            Assert.That(json, Does.Not.Contain(Convert.ToBase64String(form)));
            StringAssert.Contains("username=alice", json);
            StringAssert.Contains("password=%5BREDACTED%5D", json);
            StringAssert.Contains("token_type", json);
        }

        [TestCase("username=alice&password=%5BREDACTED%5D", "application/x-www-form-urlencoded", true)]
        [TestCase("{\"user\":\"alice\",\"password\":\"[REDACTED]\"}", "application/json", true)]
        [TestCase("[REDACTED]", "application/json", true)]
        [TestCase("username=alice&password=hunter2", "application/x-www-form-urlencoded", false)]
        public void Replay_BodyRedactedCapture_WarnsCapturedWithRedaction(
            string capturedBody,
            string contentType,
            bool expectWarning)
        {
            // #1058: a login POST with no credential header or URL secret; only the body carries the
            // placeholder, so the replay warning must come from the body.
            var body = Encoding.UTF8.GetBytes(capturedBody);
            var evt = new HttpMonitorEvent(
                id: "login-replay",
                timestamp: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                method: "POST",
                url: "https://auth.example.test/login",
                requestHeaders: new Dictionary<string, string> { { "Content-Type", contentType } },
                requestBody: body,
                requestBodyCaptureNote: string.Empty,
                originalRequestBodySize: body.Length,
                isRequestBodyTruncated: false,
                isRequestBodyBinary: false,
                statusCode: 200,
                statusText: "OK",
                responseHeaders: new Dictionary<string, string>(),
                responseBody: ReadOnlyMemory<byte>.Empty,
                originalResponseBodySize: 0,
                isResponseBodyTruncated: false,
                isResponseBodyBinary: false,
                elapsedTime: TimeSpan.FromMilliseconds(5),
                timeline: new List<HttpMonitorTimelineEvent>(),
                error: string.Empty,
                errorType: null,
                failureKind: HttpMonitorFailureKind.None);

            var success = HttpMonitorWindow.TryBuildReplayRequest(evt, out var request, out var warning, out var error);

            Assert.IsTrue(success, error);
            Assert.IsNotNull(request);
            if (expectWarning)
            {
                StringAssert.Contains("captured with redaction", warning);
                StringAssert.Contains("request body", warning);
            }
            else
            {
                Assert.That(warning, Does.Not.Contain("captured with redaction"));
            }
        }

        [Test]
        public void ExportPolicy_KeepsCustomHeadersAndAlwaysAddsDefaults()
        {
            var active = RedactionPolicy.Default
                .WithoutSensitiveHeaders("Authorization")
                .WithSensitiveHeaders("X-Custom-Secret")
                .WithQueryValueRedaction(false);

            var export = HttpMonitorWindow.ResolveExportPolicy(active);

            Assert.IsTrue(export.IsSensitiveHeader("X-Custom-Secret"));
            Assert.IsTrue(export.IsSensitiveHeader("Authorization"));
            Assert.IsTrue(export.RedactQueryValues);
            Assert.AreSame(export, HttpMonitorWindow.ResolveExportPolicy(active), "cached per active policy");
            Assert.IsTrue(HttpMonitorWindow.ResolveExportPolicy(null).RedactQueryValues);
            Assert.IsTrue(HttpMonitorWindow.ResolveExportPolicy(null).IsSensitiveHeader("Cookie"));
        }

        [Test]
        public void ExportPolicy_AlwaysAddsDefaultHeaderNamePattern()
        {
            // #1066: an opt-out or an explicit-list capture policy cannot drop the pattern defaults from an export.
            var optedOut = RedactionPolicy.Default.WithoutSensitiveHeaders("X-Access-Token");
            var explicitList = new RedactionPolicy(new[] { "X-Custom-Secret" });
            Assert.IsFalse(optedOut.IsSensitiveHeader("X-Access-Token"));
            Assert.IsFalse(explicitList.IsSensitiveHeader("PRIVATE-TOKEN"));

            Assert.IsTrue(HttpMonitorWindow.ResolveExportPolicy(optedOut).IsSensitiveHeader("X-Access-Token"));
            var export = HttpMonitorWindow.ResolveExportPolicy(explicitList);
            Assert.IsTrue(export.IsSensitiveHeader("PRIVATE-TOKEN"));
            Assert.IsTrue(export.IsSensitiveHeader("X-Custom-Secret"));
            Assert.IsTrue(export.IsSensitiveHeader("Authorization"));
            Assert.IsFalse(export.IsSensitiveHeader("Content-Type"));
        }

        private static HttpMonitorEvent CreateRawEvent()
        {
            var requestHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Authorization", "Bearer " + BearerSecret },
                { "X-Custom-Secret", CustomSecret },
                { "X-Api-Key", ApiKeySecret },
                { "Accept", "application/json" }
            };
            var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Location", "https://cdn.example.test/o?code=" + CodeSecret },
                { "Content-Type", "application/json" }
            };
            var timeline = new List<HttpMonitorTimelineEvent>
            {
                new HttpMonitorTimelineEvent(
                    "CacheMiss",
                    TimeSpan.FromMilliseconds(1),
                    new Dictionary<string, string>
                    {
                        { "key", "GET https://api.example.test/items?access_token=" + QuerySecret }
                    }),
                new HttpMonitorTimelineEvent(
                    "Custom",
                    TimeSpan.FromMilliseconds(2),
                    new Dictionary<string, string> { { "X-Api-Key", ApiKeySecret } })
            };
            var body = Encoding.UTF8.GetBytes("{\"access_token\":\"" + BodySecret + "\"}");

            return new HttpMonitorEvent(
                id: "evt1",
                timestamp: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                method: "GET",
                url: "https://api.example.test/items?access_token=" + QuerySecret,
                requestHeaders: requestHeaders,
                requestBody: body,
                requestBodyCaptureNote: string.Empty,
                originalRequestBodySize: body.Length,
                isRequestBodyTruncated: false,
                isRequestBodyBinary: false,
                statusCode: 302,
                statusText: "Found",
                responseHeaders: responseHeaders,
                responseBody: body,
                originalResponseBodySize: body.Length,
                isResponseBodyTruncated: false,
                isResponseBodyBinary: false,
                elapsedTime: TimeSpan.FromMilliseconds(5),
                timeline: timeline,
                error: "Redirect to https://cdn.example.test/o?code=" + CodeSecret + " failed",
                errorType: UHttpErrorType.NetworkError,
                failureKind: HttpMonitorFailureKind.TransportError);
        }
    }
}
