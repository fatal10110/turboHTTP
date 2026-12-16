using System;
using System.Collections.Generic;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1066: the default policy also redacts credential headers by name pattern, shared with recordings, with
    /// WithoutSensitiveHeaders as the opt-out. #1068: RedactUrl drops the fragment and redacts key-less query
    /// components.
    /// </summary>
    public class RedactionPolicyDefaultsTests
    {
        private const string Secret = "s3cr3t-value-123";

        private static readonly string[] PatternHeaders =
        {
            "X-Authorization",
            "Ocp-Apim-Subscription-Key",
            "X-Access-Token",
            "X-Session-Token",
            "PRIVATE-TOKEN"
        };

        [SetUp]
        public void SetUp()
        {
            ResetMonitor();
        }

        [TearDown]
        public void TearDown()
        {
            ResetMonitor();
            ObservabilityModuleRegistration.EnsureRegistered();
        }

        [TestCase("X-Authorization")]
        [TestCase("Ocp-Apim-Subscription-Key")]
        [TestCase("X-Access-Token")]
        [TestCase("X-Session-Token")]
        [TestCase("PRIVATE-TOKEN")]
        [TestCase("private-token")]
        [TestCase("x-AUTHORIZATION")]
        [TestCase("X-EntityToken")]
        [TestCase("X-SecretKey")]
        [TestCase("X-Request-Signature")]
        [TestCase("X-User-Password")]
        [TestCase("X-Session-Id")]
        [TestCase("Authentication-Info")]
        [TestCase(" X-Access-Token ")]
        public void Default_RedactsCredentialHeadersByPattern(string headerName)
        {
            Assert.IsTrue(RedactionPolicy.Default.IsSensitiveHeader(headerName));
            Assert.AreEqual(RedactionPolicy.RedactedValue, RedactionPolicy.Default.RedactHeaderValue(headerName, Secret));
        }

        [TestCase("Content-Type")]
        [TestCase("Accept")]
        [TestCase("User-Agent")]
        [TestCase("Host")]
        [TestCase("Cache-Control")]
        [TestCase("ETag")]
        [TestCase("X-Request-Id")]
        public void Default_KeepsOrdinaryHeaders(string headerName)
        {
            Assert.IsFalse(RedactionPolicy.Default.IsSensitiveHeader(headerName));
            Assert.AreEqual("value", RedactionPolicy.Default.RedactHeaderValue(headerName, "value"));
        }

        [Test]
        public void DefaultExactList_IsUnchangedAndStillRedacted()
        {
            Assert.AreEqual(13, RedactionPolicy.DefaultSensitiveHeaderNames.Count);
            CollectionAssert.Contains(RedactionPolicy.DefaultSensitiveHeaderNames, "Authorization");
            CollectionAssert.Contains(RedactionPolicy.DefaultSensitiveHeaderNames, "Set-Cookie");
            foreach (var name in RedactionPolicy.DefaultSensitiveHeaderNames)
                Assert.IsTrue(RedactionPolicy.Default.IsSensitiveHeader(name), name);
        }

        [Test]
        public void WithoutSensitiveHeaders_OptsOutPatternMatchedNames()
        {
            var policy = RedactionPolicy.Default.WithoutSensitiveHeaders("x-access-token", "Authorization");

            Assert.IsFalse(policy.IsSensitiveHeader("X-Access-Token"), "case-insensitive opt-out of a pattern match");
            Assert.IsFalse(policy.IsSensitiveHeader("Authorization"));
            Assert.IsTrue(policy.IsSensitiveHeader("X-Session-Token"), "other pattern matches stay redacted");
            Assert.IsTrue(policy.IsSensitiveHeader("Cookie"));
            Assert.IsTrue(RedactionPolicy.Default.IsSensitiveHeader("X-Access-Token"), "the shared default is unchanged");

            var toggled = policy.WithQueryValueRedaction(false);
            Assert.IsFalse(toggled.IsSensitiveHeader("X-Access-Token"), "deriving keeps the opt-out");
            Assert.IsTrue(toggled.IsSensitiveHeader("PRIVATE-TOKEN"), "deriving keeps the pattern");

            var readded = policy.WithSensitiveHeaders("X-Access-Token");
            Assert.IsTrue(readded.IsSensitiveHeader("x-access-token"));
            Assert.IsTrue(readded.IsEnabled);
        }

        [Test]
        public void ExplicitListAndNone_DoNotMatchPatterns()
        {
            var custom = new RedactionPolicy(new[] { "X-Custom" });
            Assert.IsTrue(custom.IsSensitiveHeader("x-custom"));
            Assert.IsFalse(custom.IsSensitiveHeader("X-Access-Token"));
            Assert.IsFalse(custom.IsSensitiveHeader("Authorization"));

            Assert.IsFalse(RedactionPolicy.None.IsEnabled);
            Assert.IsFalse(RedactionPolicy.None.IsSensitiveHeader("X-Access-Token"));
            Assert.AreEqual(Secret, RedactionPolicy.None.RedactHeaderValue("PRIVATE-TOKEN", Secret));
        }

        [Test]
        public void ObservabilityAndRecordings_ShareTheDefaults()
        {
            var recording = RecordReplayRedactionPolicy.CreateDefault();
            CollectionAssert.AreEquivalent(RedactionPolicy.DefaultSensitiveHeaderNames, recording.HeaderNames);
            CollectionAssert.AreEquivalent(SensitiveHeaders.DefaultNames, RedactionPolicy.DefaultSensitiveHeaderNames);

            var names = new List<string>(PatternHeaders) { "Cookie", "Content-Type", "Accept", "X-Request-Id" };
            foreach (var name in names)
            {
                Assert.AreEqual(
                    RedactionPolicy.Default.IsSensitiveHeader(name),
                    recording.ShouldRedactHeader(name),
                    name);
            }
        }

        [Test]
        public void DetailedLog_RedactsPatternMatchedHeaders()
        {
            var headers = new HttpHeaders();
            foreach (var name in PatternHeaders)
                headers.Set(name, Secret + "-" + name);
            headers.Set("Accept", "application/json");

            var captured = new List<string>();
            var interceptor = new LoggingInterceptor(captured.Add, LoggingInterceptor.LogLevel.Detailed, logHeaders: true);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.com/items"), headers);
            AssertAsync.Run(async () =>
            {
                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { interceptor }, new MockTransport());
                await pipeline.ExecuteAsync(request, new RequestContext(request));
            });

            var all = string.Join("\n", captured);
            Assert.That(all, Does.Not.Contain(Secret));
            foreach (var name in PatternHeaders)
                Assert.That(all, Does.Contain(name + ": [REDACTED]"));
            Assert.That(all, Does.Contain("application/json"));
        }

        [Test]
        public void MonitorCapture_RedactsPatternMatchedHeadersAndUrlSecrets()
        {
            using (MonitorInterceptor.AttachViewer())
            {
                var requestHeaders = new HttpHeaders();
                foreach (var name in PatternHeaders)
                    requestHeaders.Set(name, Secret);
                requestHeaders.Set("Accept", "application/json");
                var responseHeaders = new HttpHeaders();
                responseHeaders.Set("X-Session-Token", Secret);
                responseHeaders.Set("Location", "https://app.example.com/cb#access_token=" + Secret);

                var transport = new MockTransport();
                transport.EnqueueResponse(HttpStatusCode.OK, responseHeaders);
                var request = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("https://cdn.example.com/file?" + Secret + "#access_token=" + Secret),
                    requestHeaders);
                AssertAsync.Run(async () =>
                {
                    var pipeline = new TestInterceptorPipeline(
                        new IHttpInterceptor[] { new MonitorInterceptor() },
                        transport);
                    await pipeline.ExecuteAsync(request, new RequestContext(request));
                });

                var snapshot = new List<HttpMonitorEvent>();
                MonitorInterceptor.GetHistorySnapshot(snapshot);
                Assert.AreEqual(1, snapshot.Count);
                var evt = snapshot[0];

                foreach (var name in PatternHeaders)
                    Assert.AreEqual(RedactionPolicy.RedactedValue, evt.RequestHeaders[name], name);
                Assert.AreEqual("application/json", evt.RequestHeaders["Accept"]);
                Assert.AreEqual(RedactionPolicy.RedactedValue, evt.ResponseHeaders["X-Session-Token"]);
                Assert.AreEqual("https://app.example.com/cb", evt.ResponseHeaders["Location"]);
                Assert.AreEqual("https://cdn.example.com/file?[REDACTED]", evt.Url);
            }
        }

        [Test]
        public void RedactUrl_DropsFragment()
        {
            var policy = RedactionPolicy.Default;
            Assert.AreEqual(
                "https://app.example.com/cb",
                policy.RedactUrl("https://app.example.com/cb#access_token=" + Secret + "&token_type=bearer"));
            Assert.AreEqual(
                "https://app.example.com/cb",
                policy.RedactUrl(new Uri("https://app.example.com/cb#access_token=" + Secret)));
            Assert.AreEqual(
                "https://app.example.com/cb?state=[REDACTED]",
                policy.RedactUrl("https://app.example.com/cb?state=s1#id_token=" + Secret));
            Assert.AreEqual("/relative", policy.RedactUrl("/relative#" + Secret));
            Assert.AreEqual("https://h/p", policy.RedactUrl("https://h/p#"));
            Assert.AreEqual("https://h/p#frag", RedactionPolicy.None.RedactUrl("https://h/p#frag"));
        }

        [Test]
        public void RedactUrl_RedactsKeylessQueryComponents()
        {
            var policy = RedactionPolicy.Default;
            Assert.AreEqual("https://cdn.example.com/file?[REDACTED]", policy.RedactUrl("https://cdn.example.com/file?" + Secret));
            Assert.AreEqual(
                "https://cdn.example.com/file?[REDACTED]",
                policy.RedactUrl(new Uri("https://cdn.example.com/file?" + Secret)));
            Assert.AreEqual(
                "https://h/p?a=[REDACTED]&[REDACTED]&b=",
                policy.RedactUrl("https://h/p?a=1&" + Secret + "&b="));
            Assert.AreEqual("https://h/p?", policy.RedactUrl("https://h/p?"));
            Assert.AreEqual("https://h/p?&a=[REDACTED]", policy.RedactUrl("https://h/p?&a=1"));
        }

        [Test]
        public void RedactText_DropsFragmentsAndKeylessComponentsOfEmbeddedUrls()
        {
            var text = "failed: https://app.example.com/cb#access_token=" + Secret +
                       " then https://cdn.example.com/file?" + Secret;
            var redacted = RedactionPolicy.Default.RedactText(text);
            Assert.That(redacted, Does.Not.Contain(Secret));
            Assert.AreEqual(
                "failed: https://app.example.com/cb then https://cdn.example.com/file?[REDACTED]",
                redacted);
        }

        [Test]
        public void SelectiveRedaction_KeepsFragmentAndKeylessComponents()
        {
            // The per-name predicate path (recordings) selects parameters by name: a key-less component has
            // no name and the fragment is not a query, so both are kept there (decision recorded on #1068).
            Assert.AreEqual(
                "https://h/p?token=[REDACTED]&flag#f",
                UrlRedaction.RedactUrl("https://h/p?token=1&flag#f", name => name == "token"));
        }

        private static void ResetMonitor()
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
