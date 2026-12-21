using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    // #1646: an early final response with a body to an Expect: 100-continue upload. Gates fix the order in which
    // the response body, the collector and the dispatch meet, so no test here depends on scheduling.
    public partial class Http2ConnectionTests
    {
        /// <summary>
        /// The whole body is received before the collector sees the response: it detaches the source's DATA chunk.
        /// </summary>
        [Test]
        public void EarlyFinalOwnership_BodyBeforeCollector_ResponseIsTheOnlyOwnerAndReturnsItOnce()
        {
            AssertAsync.Run(() => EarlyFinalBodyHasOneOwnerAsync(bodyBeforeCollector: true));
        }

        /// <summary>
        /// The collector already waits in ReadAsync when the body arrives: it copies the DATA chunk into a segment.
        /// </summary>
        [Test]
        public void EarlyFinalOwnership_CollectorWaitsForBody_ResponseIsTheOnlyOwnerAndReturnsItOnce()
        {
            AssertAsync.Run(() => EarlyFinalBodyHasOneOwnerAsync(bodyBeforeCollector: false));
        }

        private async Task EarlyFinalBodyHasOneOwnerAsync(bool bodyBeforeCollector)
        {
            using var cts = new CancellationTokenSource(10000);
            var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                cts.Token,
                streamingOptions: new StreamingOptions { ExpectContinueTimeoutMs = 5000 });
            var serverCodec = new Http2FrameCodec(serverStream);

            var request = CreateExpectContinueUpload();
            GatedCollectorHandler gate = null;
            var responseTask = TransportDispatchHelper.CollectResponseAsync(
                (req, handler, context, ct) => conn.DispatchAsync(
                    req, gate = new GatedCollectorHandler(handler), context, ct),
                request,
                new RequestContext(request),
                cts.Token);

            var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
            await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 417), cts.Token);
            await WithWatchdog(gate.ResponseStarted, cts.Token);

            if (!bodyBeforeCollector)
            {
                gate.Release();
                await WithWatchdog(gate.ReadPending, cts.Token);
            }

            // The dispatch must have abandoned the upload first: otherwise it may send the reset itself, before the
            // read loop completed the body.
            var stream = GetActiveStreams(conn)[headers.StreamId];
            await WaitForConditionAsync(() => stream.IsLocalClosed, cts.Token);
            await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "nope", endStream: true), cts.Token);

            // The read loop queues this reset after it completed the body, so the body is whole from here on.
            var reset = await ReadDataOrResetAsync(serverCodec, cts.Token);
            Assert.AreEqual(Http2FrameType.RstStream, reset.Type, "the abandoned request body must not be sent");
            Assert.AreEqual((byte)Http2ErrorCode.NoError, reset.Payload[3]);
            gate.Release();

            using var response = await WithWatchdogResult(responseTask, cts.Token);
            Assert.AreEqual((HttpStatusCode)417, response.StatusCode);
            Assert.AreEqual("nope", response.GetBodyAsString());
            Assert.AreEqual(bodyBeforeCollector, gate.BodyDetached, "the gate must select the collector path");
            conn.Dispose();

            // With the response still referenced, at most its one array is left once the connection unwound.
            // An upper bound: a response an earlier test dropped may be finalized meanwhile and lower the count.
            long outstanding = await WaitForOutstandingArraysAsync(1);
            Assert.LessOrEqual(outstanding, 1, "arrays outstanding besides the response body");

            // Finalizers only abandon arrays, so ReturnCount moves by this Dispose alone.
            long returned = ByteArrayPool.GetDiagnostics().ReturnCount;
            response.Dispose();
            Assert.AreEqual(returned + 1, ByteArrayPool.GetDiagnostics().ReturnCount, "Dispose returns the body array");
            response.Dispose();
            Assert.AreEqual(returned + 1, ByteArrayPool.GetDiagnostics().ReturnCount, "a second Dispose returns nothing");
        }

        /// <summary>
        /// The final response is processed while the HEADERS write is still in flight, before the dispatch
        /// starts its 100-continue wait: the wait must still see it, so the body is not sent (RFC 9110
        /// Section 10.1.1).
        /// </summary>
        [Test]
        public void EarlyFinalOwnership_FinalResponseBeforeExpectWaitStarts_SendsNoBody()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                GatedWriteStream clientStream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    streamingOptions: new StreamingOptions { ExpectContinueTimeoutMs = 5000 },
                    wrapClientStream: inner => clientStream = new GatedWriteStream(inner));
                var serverCodec = new Http2FrameCodec(serverStream);

                var headersWriteHeld = clientStream.BlockWrite(_ => true);
                var request = CreateExpectContinueUpload();
                GatedCollectorHandler gate = null;
                var responseTask = TransportDispatchHelper.CollectResponseAsync(
                    (req, handler, context, ct) => conn.DispatchAsync(
                        req, gate = new GatedCollectorHandler(handler), context, ct),
                    request,
                    new RequestContext(request),
                    cts.Token);
                await WithWatchdog(headersWriteHeld, cts.Token);
                int streamId = GetActiveStreams(conn).Keys.Single();

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 417), cts.Token);
                // The read loop signals the 100-continue wait before it starts the response.
                await WithWatchdog(gate.ResponseStarted, cts.Token);
                gate.Release();
                clientStream.Release();

                await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "nope", endStream: true), cts.Token);

                var next = await ReadDataOrResetAsync(serverCodec, cts.Token);
                Assert.AreEqual(Http2FrameType.RstStream, next.Type, "the request body must not be sent");
                Assert.AreEqual((byte)Http2ErrorCode.NoError, next.Payload[3]);

                using var response = await WithWatchdogResult(responseTask, cts.Token);
                Assert.AreEqual((HttpStatusCode)417, response.StatusCode);
                Assert.AreEqual("nope", response.GetBodyAsString());
                conn.Dispose();
            });
        }

        private static UHttpRequest CreateExpectContinueUpload() =>
            new UHttpRequest(
                    HttpMethod.POST,
                    new Uri("https://test.example.com/expect"),
                    body: Encoding.UTF8.GetBytes("request body"))
                .WithExpectContinue();

        // WINDOW_UPDATE for the response DATA may come before the reset.
        private static Task<Http2Frame> ReadDataOrResetAsync(Http2FrameCodec serverCodec, CancellationToken ct) =>
            ReadFrameMatchingAsync(
                serverCodec, f => f.Type == Http2FrameType.Data || f.Type == Http2FrameType.RstStream, ct);

        /// <summary>
        /// Arrays rented since SetUp and still out, once that is at most <paramref name="expected"/> or the
        /// leak check's settle bound passed (a disposed connection's read loop unwinds in the background).
        /// </summary>
        private async Task<long> WaitForOutstandingArraysAsync(long expected)
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                long outstanding = PoolCounters.Capture().ByteArrays - _poolCountersAtSetUp.ByteArrays;
                if (outstanding <= expected || elapsed.ElapsedMilliseconds >= PoolLeakCheck.DefaultSettleTimeoutMs)
                    return outstanding;
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        /// <summary>Holds the response start until released, and reports how the collector takes the body.</summary>
        private sealed class GatedCollectorHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly TaskCompletionSource<bool> _responseStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _readPending =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private volatile bool _bodyDetached;

            public GatedCollectorHandler(IHttpHandler inner)
            {
                _inner = inner;
            }

            public Task ResponseStarted => _responseStarted.Task;

            /// <summary>Completes once a body read of the collector found no data and waits.</summary>
            public Task ReadPending => _readPending.Task;

            public bool BodyDetached => _bodyDetached;

            public void Release() => _release.TrySetResult(true);

            public void OnRequestStart(UHttpRequest request, RequestContext context) =>
                _inner.OnRequestStart(request, context);

            public async ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                _responseStarted.TrySetResult(true);
                await _release.Task.ConfigureAwait(false);
                await _inner.OnResponseStartAsync(statusCode, headers, new ObservedBody(this, body), context)
                    .ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context) =>
                _inner.OnResponseError(error, context);

            private sealed class ObservedBody : IResponseBodySource
            {
                private readonly GatedCollectorHandler _owner;
                private readonly IResponseBodySource _body;

                public ObservedBody(GatedCollectorHandler owner, IResponseBodySource body)
                {
                    _owner = owner;
                    _body = body;
                }

                public long? Length => _body.Length;

                public bool TryGetBufferedData(out ReadOnlyMemory<byte> data) => _body.TryGetBufferedData(out data);

                public bool TryDetachBufferedBody(out DetachedBufferedBody body)
                {
                    bool detached = _body.TryDetachBufferedBody(out body);
                    _owner._bodyDetached = detached;
                    return detached;
                }

                public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
                {
                    var read = _body.ReadAsync(destination, ct);
                    if (!read.IsCompleted)
                        _owner._readPending.TrySetResult(true);
                    return read;
                }

                public ValueTask DrainAsync(CancellationToken ct) => _body.DrainAsync(ct);

                public void Abort() => _body.Abort();

                public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _body.GetTrailersAsync(ct);

                public ValueTask DisposeAsync() => _body.DisposeAsync();
            }
        }
    }
}
