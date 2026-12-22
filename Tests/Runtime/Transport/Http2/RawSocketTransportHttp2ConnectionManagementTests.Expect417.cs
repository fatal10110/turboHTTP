using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// RFC 9110 Section 10.1.1 (#391), parity with <c>RawSocketTransportExpect417RetryTests</c>: a 417 to an
    /// Expect: 100-continue request that arrives before any DATA was sent is repeated once without Expect,
    /// on the same HTTP/2 connection. A non-replayable body, another expectation, a body already sent or a
    /// second 417 return the 417.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        private const string ExpectBody = "replayable";
        private const string ExpectRetryEvent = "TransportExpectationFailedRetry";

        [TestCase(true)]
        [TestCase(false)]
        public void Expect417_ReplayableBody_RepeatedOnceWithoutExpect(bool rejectionHasBody)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                var log = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    log,
                    (request, expects) => expects ? RejectAsync(codec, request.StreamId, rejectionHasBody ? "nope" : null, ct) : null,
                    request => RespondAsync(codec, request, ct),
                    ct), cts.Token);

                var request = ExpectUpload();
                var context = new RequestContext(request);
                using (var response = await SendAsync(harness, request, context, cts.Token))
                {
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual("POST /upload " + ExpectBody, response.GetBodyAsString());
                }

                Assert.AreEqual(1, context.Timeline.Count(e => e.Name == ExpectRetryEvent));
                Assert.AreSame(request, context.Request, "the repeat is dispatch input only (#667)");

                // The origin is unreachable, so this answer can only come from the same connection.
                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/after", null, cts.Token));

                // The first stream ends before the repeat opens, without a DATA frame: NO_ERROR once the 417
                // is complete, CANCEL when its body is still to come (RFC 9113 Section 8.1).
                CollectionAssert.AreEqual(
                    new[]
                    {
                        "HEADERS 1 expect=100-continue",
                        rejectionHasBody ? "RST 1 Cancel" : "RST 1 NoError",
                        "HEADERS 3 expect=",
                        "DATA 3 " + ExpectBody,
                        "HEADERS 5 expect="
                    },
                    log.Snapshot());
            });
        }

        [Test]
        public void Expect417_AutoInjectedExpect_RepeatedWithoutExpect()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                var options = LongExpectWait();
                options.AutoExpectContinueThresholdBytes = 4;
                using var harness = new Harness(new Http2Options(), options);
                var log = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    log,
                    (request, expects) => expects ? RejectAsync(codec, request.StreamId, null, ct) : null,
                    request => RespondAsync(codec, request, ct),
                    ct), cts.Token);

                await AssertOkAsync(harness.SendAsync(HttpMethod.POST, "/upload", ExpectBody, cts.Token));

                CollectionAssert.AreEqual(
                    new[] { "HEADERS 1 expect=100-continue", "HEADERS 3 expect=" },
                    log.Snapshot().Where(e => e.StartsWith("HEADERS", StringComparison.Ordinal)).ToArray());
            });
        }

        [Test]
        public void Expect417_NonReplayableBody_ReturnsExpectationFailed()
        {
            using var body = new NonSeekableBody(Encoding.ASCII.GetBytes(ExpectBody));
            AssertEarly417IsReturned(
                NewUpload().WithStreamBody(body, ExpectBody.Length, leaveOpen: true).WithExpectContinue());
            Assert.AreEqual(0, body.Position, "the body must not be read");
        }

        [Test]
        public void Expect417_OtherExpectationPresent_ReturnsExpectationFailed()
        {
            AssertEarly417IsReturned(
                NewUpload().WithBody(ExpectBody).WithHeader("Expect", "100-continue, x-custom"));
        }

        /// <summary>
        /// The body goes out after a 100 or after the wait timed out: the 417 then answers the whole request.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void Expect417_AfterBodySent_ReturnsExpectationFailed(bool serverSends100)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(
                    new Http2Options(),
                    serverSends100 ? LongExpectWait() : new StreamingOptions { ExpectContinueTimeoutMs = 50 });
                var log = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    log,
                    (request, expects) => serverSends100
                        ? WriteStatusAsync(codec, request.StreamId, 100, endStream: false, ct)
                        : null,
                    request => RejectAsync(codec, request.StreamId, "nope", ct),
                    ct), cts.Token);

                var upload = ExpectUpload();
                var context = new RequestContext(upload);
                using var response = await SendAsync(harness, upload, context, cts.Token);

                Assert.AreEqual(HttpStatusCode.ExpectationFailed, response.StatusCode);
                Assert.AreEqual("nope", response.GetBodyAsString());
                Assert.AreEqual(0, context.Timeline.Count(e => e.Name == ExpectRetryEvent));
                CollectionAssert.AreEqual(
                    new[] { "HEADERS 1 expect=100-continue", "DATA 1 " + ExpectBody },
                    log.Snapshot());
            });
        }

        [Test]
        public void Expect417_SecondExpectationFailed_ReturnedWithoutThirdAttempt()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                var log = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    log,
                    (request, expects) => expects ? RejectAsync(codec, request.StreamId, "nope-1", ct) : null,
                    request => RejectAsync(codec, request.StreamId, "nope-2", ct),
                    ct), cts.Token);

                var upload = ExpectUpload();
                var context = new RequestContext(upload);
                using var response = await SendAsync(harness, upload, context, cts.Token);

                Assert.AreEqual(HttpStatusCode.ExpectationFailed, response.StatusCode);
                Assert.AreEqual("nope-2", response.GetBodyAsString());
                Assert.AreEqual(1, context.Timeline.Count(e => e.Name == ExpectRetryEvent));
                Assert.AreEqual(2, log.Snapshot().Count(e => e.StartsWith("HEADERS", StringComparison.Ordinal)));
            });
        }

        /// <summary>
        /// The peer drains the connection (GOAWAY covering the first stream) before it rejects the
        /// expectation: the repeat is a new stream, so it goes to another connection.
        /// </summary>
        [Test]
        public void Expect417_OnDrainingConnection_RepeatedOnAnotherConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                var first = new ExpectLog();
                var second = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    first,
                    async (request, expects) =>
                    {
                        await codec.WriteFrameAsync(GoAway(request.StreamId, Http2ErrorCode.NoError), ct);
                        await RejectAsync(codec, request.StreamId, null, ct);
                    },
                    request => RespondAsync(codec, request, ct),
                    ct), cts.Token);
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec, second, (request, expects) => null, request => RespondAsync(codec, request, ct), ct), cts.Token);

                var upload = ExpectUpload();
                using var response = await SendAsync(harness, upload, new RequestContext(upload), cts.Token);

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(1, first.Snapshot().Count(e => e.StartsWith("HEADERS", StringComparison.Ordinal)));
                CollectionAssert.AreEqual(
                    new[] { "HEADERS 1 expect=", "DATA 1 " + ExpectBody },
                    second.Snapshot());
            });
        }

        [Test]
        public void Expect417_RepeatIsNeverAnswered_IsTheRequestTimeout()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                var log = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    log,
                    (request, expects) => expects ? RejectAsync(codec, request.StreamId, null, ct) : null,
                    request => null,
                    ct), cts.Token);

                using var client = NewClient(harness);
                var upload = client.Post($"https://{Host}:{Port}/upload")
                    .WithBody(ExpectBody)
                    .WithExpectContinue()
                    .WithTimeout(TimeSpan.FromSeconds(2));

                var failure = await CaptureAsync(() => client.SendBufferedAsync(upload, cts.Token));

                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                Assert.AreEqual(UHttpErrorType.Timeout, ((UHttpException)failure).HttpError.Type, failure.ToString());
                Assert.AreEqual(2, log.Snapshot().Count(e => e.StartsWith("HEADERS", StringComparison.Ordinal)));
            });
        }

        // --- Helpers ---

        private static StreamingOptions LongExpectWait() => new StreamingOptions { ExpectContinueTimeoutMs = 30000 };

        private static UHttpRequest NewUpload() =>
            new UHttpRequest(HttpMethod.POST, new Uri($"https://{Host}:{Port}/upload"));

        private static UHttpRequest ExpectUpload() => NewUpload().WithBody(ExpectBody).WithExpectContinue();

        private static Task<UHttpResponse> SendAsync(
            Harness harness,
            UHttpRequest request,
            RequestContext context,
            CancellationToken ct) =>
            TransportDispatchHelper.CollectResponseAsync(harness.Transport.DispatchAsync, request, context, ct);

        private static void AssertEarly417IsReturned(UHttpRequest upload)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                var log = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    log,
                    (request, expects) => expects ? RejectAsync(codec, request.StreamId, "nope", ct) : null,
                    request => RespondAsync(codec, request, ct),
                    ct), cts.Token);

                var context = new RequestContext(upload);
                using var response = await SendAsync(harness, upload, context, cts.Token);

                Assert.AreEqual(HttpStatusCode.ExpectationFailed, response.StatusCode);
                Assert.AreEqual("nope", response.GetBodyAsString());
                Assert.AreEqual(0, context.Timeline.Count(e => e.Name == ExpectRetryEvent));
                Assert.AreEqual(1, log.Snapshot().Count(e => e.StartsWith("HEADERS", StringComparison.Ordinal)));
                Assert.AreEqual(0, log.Snapshot().Count(e => e.StartsWith("DATA", StringComparison.Ordinal)));
            });
        }

        /// <summary>
        /// Logs every HEADERS, DATA and RST_STREAM frame of the client in wire order.
        /// <paramref name="onHeaders"/> runs once a request's HEADERS arrived (with whether they carry
        /// Expect), <paramref name="onComplete"/> at its END_STREAM; either may return null.
        /// </summary>
        private static async Task ServeExpectAsync(
            Http2FrameCodec codec,
            ExpectLog log,
            Func<ObservedRequest, bool, Task> onHeaders,
            Func<ObservedRequest, Task> onComplete,
            CancellationToken ct)
        {
            var decoder = new HpackDecoder();
            var open = new Dictionary<int, ObservedRequest>();
            while (true)
            {
                var frame = await codec.ReadFrameAsync(16384, ct);
                ObservedRequest request;
                if (frame.Type == Http2FrameType.Headers)
                {
                    request = new ObservedRequest { StreamId = frame.StreamId };
                    var expect = string.Empty;
                    foreach (var (name, value) in decoder.Decode(frame.Payload, 0, frame.Length))
                    {
                        if (name == ":method")
                            request.Method = value;
                        else if (name == ":path")
                            request.Path = value;
                        else if (name == "expect")
                            expect = value;
                    }

                    open[frame.StreamId] = request;
                    log.Add($"HEADERS {frame.StreamId} expect={expect}");
                    await (onHeaders(request, expect.Length > 0) ?? Task.CompletedTask);
                }
                else if (frame.Type == Http2FrameType.Data && open.TryGetValue(frame.StreamId, out request))
                {
                    // An empty DATA frame that only carries END_STREAM is not logged.
                    if (frame.Length > 0)
                        log.Add($"DATA {frame.StreamId} {Encoding.ASCII.GetString(frame.Payload, 0, frame.Length)}");
                    request.Body.Write(frame.Payload, 0, frame.Length);
                }
                else
                {
                    if (frame.Type == Http2FrameType.RstStream)
                        log.Add($"RST {frame.StreamId} {(Http2ErrorCode)frame.Payload[3]}");
                    continue;
                }

                if (frame.HasFlag(Http2FrameFlags.EndStream))
                    await (onComplete(request) ?? Task.CompletedTask);
            }
        }

        /// <summary>A 417, complete in its HEADERS when <paramref name="body"/> is null.</summary>
        private static async Task RejectAsync(Http2FrameCodec codec, int streamId, string body, CancellationToken ct)
        {
            await WriteStatusAsync(codec, streamId, 417, endStream: body == null, ct);
            if (body == null)
                return;

            var payload = Encoding.ASCII.GetBytes(body);
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Data,
                Flags = Http2FrameFlags.EndStream,
                StreamId = streamId,
                Payload = payload,
                Length = payload.Length
            }, ct);
        }

        private static async Task WriteStatusAsync(
            Http2FrameCodec codec, int streamId, int status, bool endStream, CancellationToken ct)
        {
            var headerBlock = new HpackEncoder().Encode(new List<(string, string)> { (":status", status.ToString()) }).ToArray();
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Headers,
                Flags = Http2FrameFlags.EndHeaders | (endStream ? Http2FrameFlags.EndStream : Http2FrameFlags.None),
                StreamId = streamId,
                Payload = headerBlock,
                Length = headerBlock.Length
            }, ct);
        }

        private sealed class ExpectLog
        {
            private readonly List<string> _entries = new List<string>();

            public void Add(string entry)
            {
                lock (_entries)
                    _entries.Add(entry);
            }

            public string[] Snapshot()
            {
                lock (_entries)
                    return _entries.ToArray();
            }
        }

        /// <summary>Cannot seek, so its request body is non-replayable.</summary>
        private sealed class NonSeekableBody : MemoryStream
        {
            public NonSeekableBody(byte[] data)
                : base(data)
            {
            }

            public override bool CanSeek => false;
        }
    }
}
