using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1058: the Monitor redacts sensitive JSON and form body fields at capture (the RecordReplay field
    /// list and matching) and keeps a JSON or form body it cannot parse only as the placeholder.
    /// </summary>
    public class MonitorBodyRedactionTests
    {
        private const string Password = "pw-SECRET-8c1";
        private const string AccessToken = "at-SECRET-4f2";
        private const string RefreshToken = "rt-SECRET-93d";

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
        public void LoginPost_PasswordFormAndAccessTokenJson_AreRedactedAtCapture()
        {
            var evt = CaptureLogin(
                "username=alice&password=" + Password + "&grant_type=password",
                "{\"access_token\":\"" + AccessToken + "\",\"token_type\":\"bearer\",\"expires_in\":3600," +
                "\"user\":{\"name\":\"alice\",\"refreshToken\":\"" + RefreshToken + "\"}}");

            var requestText = evt.GetRequestBodyAsString();
            var responseText = evt.GetResponseBodyAsString();
            Assert.That(requestText, Does.Not.Contain(Password));
            Assert.AreEqual("username=alice&password=%5BREDACTED%5D&grant_type=password", requestText);
            Assert.That(responseText, Does.Not.Contain(AccessToken));
            Assert.That(responseText, Does.Not.Contain(RefreshToken));
            Assert.AreEqual(
                "{\"access_token\":\"[REDACTED]\",\"token_type\":\"bearer\",\"expires_in\":3600," +
                "\"user\":{\"name\":\"alice\",\"refreshToken\":\"[REDACTED]\"}}",
                responseText);
            Assert.IsFalse(evt.IsResponseBodyBinary);
        }

        [Test]
        public void JsonMemberNames_MatchFormatInsensitivelyAndThroughEscapes()
        {
            var evt = CaptureLogin(
                "Pass-Word=" + Password,
                "[{\"accessToken\":{\"nested\":\"" + AccessToken + "\"}},{\"refresh\\u005ftoken\":\"" +
                RefreshToken + "\"},{\"code\":12345}]",
                responseContentType: "application/vnd.api+json; charset=utf-8");

            Assert.That(evt.GetRequestBodyAsString(), Does.Not.Contain(Password));
            Assert.AreEqual(
                "[{\"accessToken\":\"[REDACTED]\"},{\"refresh\\u005ftoken\":\"[REDACTED]\"},{\"code\":\"[REDACTED]\"}]",
                evt.GetResponseBodyAsString());
        }

        [Test]
        public void MalformedJson_FailsClosed()
        {
            var evt = CaptureLogin(
                "password=" + Password,
                "{\"access_token\":\"" + AccessToken + "\",}");

            Assert.AreEqual(RedactionPolicy.RedactedValue, evt.GetResponseBodyAsString());
        }

        [Test]
        public void TruncatedJson_FailsClosed()
        {
            MonitorInterceptor.MaxCaptureSizeBytes = 24;
            var evt = CaptureLogin(
                "password=" + Password,
                "{\"token_type\":\"bearer\",\"access_token\":\"" + AccessToken + "\"}");

            Assert.IsTrue(evt.IsResponseBodyTruncated);
            Assert.That(evt.GetResponseBodyAsString(), Does.Not.Contain(AccessToken));
            StringAssert.StartsWith(RedactionPolicy.RedactedValue, evt.GetResponseBodyAsString());
        }

        [Test]
        public void ContentCodedJson_FailsClosed()
        {
            var evt = CaptureLogin(
                "password=" + Password,
                "{\"access_token\":\"" + AccessToken + "\"}",
                responseContentEncoding: "br");

            Assert.AreEqual(RedactionPolicy.RedactedValue, evt.GetResponseBodyAsString());
        }

        [Test]
        public void JsonWithoutContentType_IsSniffedAndRedacted()
        {
            var evt = CaptureLogin(
                "password=" + Password,
                "  {\"access_token\":\"" + AccessToken + "\"}",
                responseContentType: null);

            Assert.AreEqual("  {\"access_token\":\"[REDACTED]\"}", evt.GetResponseBodyAsString());
        }

        [Test]
        public void OtherTextBodies_AreKept()
        {
            var evt = CaptureLogin(
                "password=" + Password,
                "access_token=" + AccessToken,
                responseContentType: "text/plain");

            Assert.AreEqual("access_token=" + AccessToken, evt.GetResponseBodyAsString());
        }

        [Test]
        public void RedactionOptOut_KeepsRawBodies()
        {
            MonitorInterceptor.RedactionPolicy = RedactionPolicy.None;
            var evt = CaptureLogin(
                "password=" + Password,
                "{\"access_token\":\"" + AccessToken + "\"}");

            StringAssert.Contains(Password, evt.GetRequestBodyAsString());
            StringAssert.Contains(AccessToken, evt.GetResponseBodyAsString());
        }

        [Test]
        public void DeeplyNestedJson_FailsClosed()
        {
            var json = new StringBuilder();
            for (int i = 0; i <= MonitorBodyRedaction.MaxJsonDepth; i++)
                json.Append('[');
            json.Append("{\"access_token\":\"" + AccessToken + "\"}");
            for (int i = 0; i <= MonitorBodyRedaction.MaxJsonDepth; i++)
                json.Append(']');

            var evt = CaptureLogin("password=" + Password, json.ToString());

            Assert.AreEqual(RedactionPolicy.RedactedValue, evt.GetResponseBodyAsString());
        }

        [Test]
        public void DefaultFieldNames_MatchRecordReplayDefaults()
        {
            var recordReplay = RecordReplayRedactionPolicy.CreateDefault();

            CollectionAssert.AreEquivalent(recordReplay.JsonBodyFieldNames, MonitorBodyRedaction.DefaultJsonFieldNames);
            CollectionAssert.AreEquivalent(
                recordReplay.QueryParameterNames,
                MonitorBodyRedaction.DefaultQueryParameterNames);
        }

        private static HttpMonitorEvent CaptureLogin(
            string formBody,
            string responseJson,
            string responseContentType = "application/json",
            string responseContentEncoding = null)
        {
            var requestHeaders = new HttpHeaders();
            requestHeaders.Set("Content-Type", "application/x-www-form-urlencoded");
            var responseHeaders = new HttpHeaders();
            if (responseContentType != null)
                responseHeaders.Set("Content-Type", responseContentType);
            if (responseContentEncoding != null)
                responseHeaders.Set("Content-Encoding", responseContentEncoding);

            var transport = new MockTransport();
            transport.EnqueueResponse(HttpStatusCode.OK, responseHeaders, Encoding.UTF8.GetBytes(responseJson));
            var request = new UHttpRequest(
                HttpMethod.POST,
                new Uri("https://auth.example.test/oauth/token"),
                requestHeaders,
                Encoding.UTF8.GetBytes(formBody));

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
