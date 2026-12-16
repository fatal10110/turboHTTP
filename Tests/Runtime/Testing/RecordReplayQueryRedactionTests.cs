using System;
using System.Collections.Generic;
using System.IO;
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
    /// #1081: query parameter names match the redaction list format-insensitively (access-token, clientSecret),
    /// the pre-signed URL credentials are in the defaults, and the relaxed-match log line carries the
    /// redacted URL, never the raw one.
    /// </summary>
    [TestFixture]
    public class RecordReplayQueryRedactionTests
    {
        private const string AccessSecret = "ACCESS-SECRET-a81";
        private const string ClientSecret = "CLIENT-SECRET-b92";
        private const string AmzSignature = "AMZSIG-SECRET-c03";
        private const string AmzCredential = "AMZCRED-SECRET-d14";
        private const string AmzToken = "AMZTOKEN-SECRET-e25";
        private const string GoogSignature = "GOOGSIG-SECRET-f36";
        private const string GoogCredential = "GOOGCRED-SECRET-047";

        private static readonly string[] Secrets =
        {
            AccessSecret, ClientSecret, AmzSignature, AmzCredential, AmzToken, GoogSignature, GoogCredential
        };

        private static readonly string Url =
            "https://api.example.test/items?access-token=" + AccessSecret +
            "&clientSecret=" + ClientSecret +
            "&X-Amz-Signature=" + AmzSignature +
            "&X-Amz-Credential=" + AmzCredential +
            "&X-Amz-Security-Token=" + AmzToken +
            "&X-Goog-Signature=" + GoogSignature +
            "&X-Goog-Credential=" + GoogCredential +
            "&page=2";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-query-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [TestCase("accessToken")]
        [TestCase("access-token")]
        [TestCase("ACCESS.TOKEN")]
        [TestCase("clientSecret")]
        [TestCase("x-amz-signature")]
        [TestCase("X-Amz-Credential")]
        [TestCase("X-Amz-Security-Token")]
        [TestCase("X-Goog-Signature")]
        [TestCase("X-Goog-Credential")]
        public void DefaultPolicy_MatchesQueryNamesFormatInsensitively(string name)
        {
            Assert.IsTrue(RecordReplayRedactionPolicy.CreateDefault().ShouldRedactQueryParameter(name));
        }

        [Test]
        public void QueryNameMatching_KeepsUnrelatedNames_AndNormalizesCustomLists()
        {
            var defaults = RecordReplayRedactionPolicy.CreateDefault();
            Assert.IsFalse(defaults.ShouldRedactQueryParameter("page"));
            Assert.IsFalse(defaults.ShouldRedactQueryParameter("tokens"));
            Assert.IsFalse(defaults.ShouldRedactQueryParameter(" "));

            var custom = new RecordReplayRedactionPolicy(queryParameterNames: new[] { "session_id" });
            Assert.IsTrue(custom.ShouldRedactQueryParameter("sessionId"));
            Assert.IsFalse(custom.ShouldRedactQueryParameter("access_token"));
        }

        [Test]
        public void RecordAndRelaxedReplay_StoredUrlRequestKeyAndLogs_HoldNoSecret()
        {
            var logs = new List<string>();
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, new HttpHeaders(), Encoding.UTF8.GetBytes("ok"));
            using (var recorder = new RecordReplayTransport(
                       inner,
                       new RecordReplayTransportOptions
                       {
                           Mode = RecordReplayMode.Record,
                           RecordingPath = _path,
                           Logger = logs.Add
                       }))
            {
                Assert.AreEqual(HttpStatusCode.OK, Send(recorder, "application/json").StatusCode);
                recorder.SaveRecordings();
            }

            var text = File.ReadAllText(_path);
            var storedUrl = ReadField(text, "Url");
            var requestKey = ReadField(text, "RequestKey");
            foreach (var secret in Secrets)
            {
                Assert.That(text, Does.Not.Contain(secret), "recording contains " + secret);
                Assert.That(storedUrl, Does.Not.Contain(secret));
                Assert.That(requestKey, Does.Not.Contain(secret));
            }

            StringAssert.Contains("access-token=[REDACTED]", storedUrl);
            StringAssert.Contains("clientSecret=[REDACTED]", storedUrl);
            StringAssert.Contains("X-Amz-Signature=[REDACTED]", storedUrl);
            StringAssert.Contains("page=2", storedUrl);
            StringAssert.Contains("access-token=[REDACTED]", requestKey);

            // A different Accept header misses the strict key; the relaxed key (method and URL) matches and logs.
            using (var replay = new RecordReplayTransport(
                       innerTransport: null,
                       new RecordReplayTransportOptions
                       {
                           Mode = RecordReplayMode.Replay,
                           RecordingPath = _path,
                           MismatchPolicy = RecordReplayMismatchPolicy.Relaxed,
                           Logger = logs.Add
                       }))
            {
                Assert.AreEqual(HttpStatusCode.OK, Send(replay, "text/plain").StatusCode);
            }

            var relaxedLog = logs.Find(line => line.Contains("relaxed key match"));
            Assert.IsNotNull(relaxedLog, "the relaxed match is logged");
            StringAssert.Contains("access-token=[REDACTED]", relaxedLog);
            foreach (var line in logs)
            {
                foreach (var secret in Secrets)
                    Assert.That(line, Does.Not.Contain(secret), "log line contains " + secret);
            }
        }

        private static string ReadField(string json, string name)
        {
            var match = Regex.Match(json, "\"" + name + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            Assert.IsTrue(match.Success, name + " is stored");
            return Regex.Unescape(match.Groups[1].Value);
        }

        private static UHttpResponse Send(RecordReplayTransport transport, string accept)
        {
            UHttpResponse response = null;
            AssertAsync.Run(async () =>
            {
                var pipeline = new TestInterceptorPipeline(Array.Empty<IHttpInterceptor>(), transport);
                var headers = new HttpHeaders();
                headers.Set("Accept", accept);
                var request = new UHttpRequest(HttpMethod.GET, new Uri(Url), headers);
                response = await pipeline.ExecuteAsync(request, new RequestContext(request));
            });

            return response;
        }
    }
}
