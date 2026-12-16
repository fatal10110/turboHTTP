using System;
using System.IO;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1066: recordings redact credential headers matched by the default name pattern (shared with the
    /// Observability redaction policy), not only the exact default list.
    /// </summary>
    [TestFixture]
    public class RecordReplayHeaderPatternTests
    {
        private const string Secret = "PATTERN-SECRET-4c1";

        private static readonly string[] PatternHeaders =
        {
            "X-Authorization",
            "Ocp-Apim-Subscription-Key",
            "X-Access-Token",
            "X-Session-Token",
            "PRIVATE-TOKEN"
        };

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(
                TestTempPath.Root,
                "turbohttp-rr-headerpattern-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [Test]
        public void DefaultPolicy_RedactsPatternMatchedHeaders()
        {
            var text = Record(RecordReplayRedactionPolicy.CreateDefault());

            Assert.That(text, Does.Not.Contain(Secret));
            StringAssert.Contains("X-Plain-Value", text);
            StringAssert.Contains("visible-value", text, "ordinary headers are recorded");
        }

        [TestCase("private-token")]
        [TestCase("X-AUTHORIZATION")]
        [TestCase("x-entitytoken")]
        public void DefaultPolicy_MatchesCaseInsensitively(string headerName)
        {
            Assert.IsTrue(RecordReplayRedactionPolicy.CreateDefault().ShouldRedactHeader(headerName));
        }

        [Test]
        public void PatternOptOut_RecordsPatternMatchedHeaders()
        {
            var policy = RecordReplayRedactionPolicy.CreateDefault();
            policy.MatchSensitiveHeaderPatterns = false;
            Assert.IsTrue(policy.ShouldRedactHeader("Authorization"), "the exact list still applies");
            Assert.IsFalse(policy.ShouldRedactHeader("X-Access-Token"));

            var text = Record(policy);

            StringAssert.Contains(Secret, text, "with patterns off the headers are recorded raw");
        }

        [Test]
        public void ExplicitHeaderList_DoesNotMatchPatterns()
        {
            var policy = new RecordReplayRedactionPolicy(headerNames: new[] { "X-Custom" });
            Assert.IsFalse(policy.MatchSensitiveHeaderPatterns);
            Assert.IsTrue(policy.ShouldRedactHeader("x-custom"));
            Assert.IsFalse(policy.ShouldRedactHeader("X-Session-Token"));
        }

        private string Record(RecordReplayRedactionPolicy policy)
        {
            var responseHeaders = new HttpHeaders();
            responseHeaders.Set("X-Session-Token", Secret);
            responseHeaders.Set("X-Plain-Value", "visible-value");
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, responseHeaders, null);

            var requestHeaders = new HttpHeaders();
            foreach (var name in PatternHeaders)
                requestHeaders.Set(name, Secret);

            using (var recorder = new RecordReplayTransport(
                       inner,
                       new RecordReplayTransportOptions
                       {
                           Mode = RecordReplayMode.Record,
                           RecordingPath = _path,
                           RedactionPolicy = policy
                       }))
            {
                AssertAsync.Run(async () =>
                {
                    var pipeline = new TestInterceptorPipeline(Array.Empty<IHttpInterceptor>(), recorder);
                    var request = new UHttpRequest(
                        HttpMethod.GET,
                        new Uri("https://api.example.test/profile"),
                        requestHeaders);
                    var response = await pipeline.ExecuteAsync(request, new RequestContext(request));
                    Assert.AreEqual(Secret, response.Headers.Get("X-Session-Token"), "the caller gets the real value");
                });
                recorder.SaveRecordings();
            }

            return File.ReadAllText(_path);
        }
    }
}
