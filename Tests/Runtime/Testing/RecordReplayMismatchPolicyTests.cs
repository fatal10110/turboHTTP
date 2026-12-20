using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1073: a replay-only transport (no inner transport) with the Warn or Relaxed mismatch policy has nothing to
    /// fall back to. An unmatched request still fails as under Strict, but the construction and every mismatch are
    /// logged instead of failing silently; with an inner transport the fallback is unchanged.
    /// </summary>
    [TestFixture]
    public class RecordReplayMismatchPolicyTests
    {
        private const string NoInnerNote = "No inner transport to fall back to";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-mismatch-" + Guid.NewGuid().ToString("N") + ".json");
            Record("https://example.test/match");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [TestCase(RecordReplayMismatchPolicy.Warn)]
        [TestCase(RecordReplayMismatchPolicy.Relaxed)]
        public void ReplayOnly_WarnOrRelaxed_Mismatch_FailsAndIsLogged(RecordReplayMismatchPolicy policy)
        {
            var logs = new List<string>();
            using var replay = Replay(null, policy, logs);
            StringAssert.Contains("has no inner transport", string.Join("\n", logs), "the construction warns");
            logs.Clear();

            var miss = Dispatch(replay, "https://example.test/miss");

            Assert.IsNotNull(miss.Error, "nothing to fall back to: the request fails as under Strict");
            StringAssert.Contains("No replay recording matched", miss.Error.Message);
            StringAssert.Contains(NoInnerNote, miss.Error.Message);
            var line = logs.Find(l => l.Contains("No replay recording matched"));
            Assert.IsNotNull(line, "the mismatch is logged, as the " + policy + " policy promises");
            StringAssert.Contains(NoInnerNote, line);
        }

        [Test]
        public void ReplayOnly_Strict_Mismatch_FailsWithoutLogging()
        {
            var logs = new List<string>();
            using var replay = Replay(null, RecordReplayMismatchPolicy.Strict, logs);

            var miss = Dispatch(replay, "https://example.test/miss");

            Assert.IsNotNull(miss.Error);
            StringAssert.Contains("No replay recording matched", miss.Error.Message);
            StringAssert.DoesNotContain(NoInnerNote, miss.Error.Message);
            CollectionAssert.IsEmpty(logs);
        }

        [Test]
        public void ReplayOnly_Relaxed_StillMatchesByMethodAndUrl()
        {
            var logs = new List<string>();
            using var replay = Replay(null, RecordReplayMismatchPolicy.Relaxed, logs);

            var hit = Dispatch(replay, "https://example.test/match", accept: "text/plain");

            Assert.IsNull(hit.Error);
            Assert.AreEqual("recorded", hit.Body);
            Assert.IsNotNull(logs.Find(l => l.Contains("relaxed key match")));
        }

        [Test]
        public void Warn_WithInnerTransport_FallsBackToInner()
        {
            var logs = new List<string>();
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("fallback"));
            using var replay = Replay(inner, RecordReplayMismatchPolicy.Warn, logs);
            CollectionAssert.IsEmpty(logs, "an inner transport exists: nothing to warn about at construction");

            var miss = Dispatch(replay, "https://example.test/miss");

            Assert.IsNull(miss.Error);
            Assert.AreEqual("fallback", miss.Body);
            var line = logs.Find(l => l.Contains("No replay recording matched"));
            Assert.IsNotNull(line);
            StringAssert.DoesNotContain(NoInnerNote, line);
        }

        private void Record(string url)
        {
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("recorded"));
            using var recorder = new RecordReplayTransport(
                inner,
                new RecordReplayTransportOptions { Mode = RecordReplayMode.Record, RecordingPath = _path });
            var result = Dispatch(recorder, url);
            Assert.IsNull(result.Error);
            recorder.SaveRecordings();
        }

        private RecordReplayTransport Replay(IHttpTransport inner, RecordReplayMismatchPolicy policy, List<string> logs)
        {
            return new RecordReplayTransport(
                inner,
                new RecordReplayTransportOptions
                {
                    Mode = RecordReplayMode.Replay,
                    RecordingPath = _path,
                    MismatchPolicy = policy,
                    Logger = logs.Add
                });
        }

        private static Collector Dispatch(RecordReplayTransport transport, string url, string accept = "application/json")
        {
            var headers = new HttpHeaders();
            headers.Set("Accept", accept);
            var request = new UHttpRequest(HttpMethod.GET, new Uri(url), headers);
            var handler = new Collector();
            AssertAsync.Run(async () =>
            {
                await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);
            });
            return handler;
        }

        private sealed class Collector : IHttpHandler
        {
            public UHttpException Error { get; private set; }
            public string Body { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                using var stream = new MemoryStream();
                if (body != null)
                {
                    var buffer = new byte[4096];
                    int read;
                    while ((read = await body.ReadAsync(buffer, CancellationToken.None)) > 0)
                        stream.Write(buffer, 0, read);
                    await body.DisposeAsync();
                }

                Body = Encoding.UTF8.GetString(stream.ToArray());
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }
    }
}
