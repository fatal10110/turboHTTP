using System;
using System.Diagnostics;
using System.IO;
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
    /// Stream terminal-state races: the attempt's first outcome is claimed once (#728), an off-loop reset
    /// is tracked before the stream leaves the active map (#1308), and a stall abort faults the body with
    /// a UHttpException (#691). Every interleaving is forced by call order or a test seam, never by timing.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        // --- #728: the first outcome is claimed atomically ---

        [Test]
        public void StreamOutcome_CancelBeforeResponseStart_ResponseStartLosesAndQueuesNothing()
        {
            AssertAsync.Run(async () =>
            {
                var (stream, handler, connection) = CreateOutcomeStream();
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                // The read loop leased the stream and is about to start the response when the request
                // token fires: Cancel runs first and owns the outcome.
                stream.Cancel(cts.Token);
                bool started = stream.TryStartResponse(200, new HttpHeaders(), 5, endStream: false);

                Assert.IsFalse(started, "a response start after the cancellation must lose");
                Assert.IsNull(stream.ResponseBodySource, "the losing body source is not published");
                Assert.IsFalse(stream.ResponseStarted);
                Assert.AreEqual(1, ReadLifetimeRefCount(stream), "the losing start takes no lifetime reference");
                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () => await stream.CompletionTask);
                Assert.AreEqual(0, handler.StartCount, "the handler never gets OnResponseStart");
                Assert.AreEqual(0, handler.ErrorCount, "the dispatch reports the cancellation, not the stream");
                connection.Dispose();
                await Task.CompletedTask;
            });
        }

        [Test]
        public void StreamOutcome_FailBeforeResponseStart_HandlerGetsOnlyOnResponseError()
        {
            AssertAsync.Run(async () =>
            {
                var (stream, handler, connection) = CreateOutcomeStream();

                stream.Fail(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "stream failed")));
                bool started = stream.TryStartResponse(200, new HttpHeaders(), 5, endStream: false);

                Assert.IsFalse(started, "a response start after the failure must lose");
                Assert.IsNull(stream.ResponseBodySource);

                // The completion is signalled after the queued OnResponseError returned.
                await stream.CompletionTask;
                Assert.AreEqual(1, handler.ErrorCount);
                Assert.AreEqual(0, handler.StartCount, "the handler never gets both outcomes");
                connection.Dispose();
            });
        }

        [Test]
        public void StreamOutcome_RetryableFailBeforeResponseStart_NoResponseStartBeforeReplay()
        {
            AssertAsync.Run(async () =>
            {
                var (stream, handler, connection) = CreateOutcomeStream();

                stream.Fail(new Http2RetryableRequestException(
                    new UHttpError(UHttpErrorType.NetworkError, "refused"), requestNotProcessed: true));
                bool started = stream.TryStartResponse(200, new HttpHeaders(), 5, endStream: false);

                Assert.IsFalse(started, "the replayed attempt must not have delivered OnResponseStart");
                AssertAsync.ThrowsAsync<Http2RetryableRequestException>(async () => await stream.CompletionTask);
                Assert.AreEqual(0, handler.StartCount);
                Assert.AreEqual(0, handler.ErrorCount, "the replay path reports the outcome itself");
                connection.Dispose();
                await Task.CompletedTask;
            });
        }

        [Test]
        public void StreamOutcome_FailAfterRetryableFail_KeepsTheFailureReplayable()
        {
            AssertAsync.Run(async () =>
            {
                var (stream, handler, connection) = CreateOutcomeStream();

                stream.Fail(new Http2RetryableRequestException(
                    new UHttpError(UHttpErrorType.NetworkError, "refused"), requestNotProcessed: true));
                stream.Fail(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "second failure")));

                Assert.IsTrue(stream.TryClaimUnreportedFailure(), "the dispatch still owns the report or the replay");
                AssertAsync.ThrowsAsync<Http2RetryableRequestException>(async () => await stream.CompletionTask);
                Assert.AreEqual(0, handler.ErrorCount);
                connection.Dispose();
                await Task.CompletedTask;
            });
        }

        [Test]
        public void StreamOutcome_RetryableFailAfterFail_HandlerGetsTheFirstFailure()
        {
            AssertAsync.Run(async () =>
            {
                var (stream, handler, connection) = CreateOutcomeStream();

                stream.Fail(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "stream failed")));
                stream.Fail(new Http2RetryableRequestException(
                    new UHttpError(UHttpErrorType.NetworkError, "connection lost"), requestNotProcessed: false));

                Assert.IsFalse(stream.TryClaimUnreportedFailure(), "the first failure is reported by the stream");
                await stream.CompletionTask;
                Assert.AreEqual(1, handler.ErrorCount);
                connection.Dispose();
            });
        }

        [Test]
        public void StreamOutcome_FailAfterResponseStart_FaultsTheBodyAndSkipsOnResponseError()
        {
            AssertAsync.Run(async () =>
            {
                var (stream, handler, connection) = CreateOutcomeStream();

                Assert.IsTrue(stream.TryStartResponse(200, new HttpHeaders(), 5, endStream: false));
                var body = stream.ResponseBodySource;
                Assert.IsNotNull(body);

                stream.Fail(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "after start")));

                await stream.CompletionTask; // OnResponseStartAsync returned
                var error = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await body.ReadAsync(new byte[8], CancellationToken.None));
                Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type);
                Assert.AreEqual(1, handler.StartCount);
                Assert.AreEqual(0, handler.ErrorCount, "a failure that lost the claim faults the body only");
                await body.DisposeAsync();
                connection.Dispose();
            });
        }

        /// <summary>#1696: the dispatch's claim and the response start exclude each other.</summary>
        [TestCase(true)]
        [TestCase(false)]
        public void StreamOutcome_DispatchClaimAndResponseStart_OnlyTheFirstWins(bool claimFirst)
        {
            AssertAsync.Run(async () =>
            {
                var (stream, handler, connection) = CreateOutcomeStream();

                bool claimed = claimFirst && stream.TryClaimUnreportedFailure();
                bool started = stream.TryStartResponse(200, new HttpHeaders(), 5, endStream: false);
                if (!claimFirst)
                    claimed = stream.TryClaimUnreportedFailure();

                Assert.AreEqual(claimFirst, claimed, "the dispatch reports only when no response started");
                Assert.AreEqual(!claimFirst, started, "no response starts once the dispatch reports");
                if (started)
                {
                    await stream.CompletionTask;
                    await stream.ResponseBodySource.DisposeAsync();
                }

                Assert.AreEqual(started ? 1 : 0, handler.StartCount);
                Assert.AreEqual(0, handler.ErrorCount);
                connection.Dispose();
            });
        }

        // --- #1308: an off-loop reset is tracked before the stream leaves the active map ---

        [Test]
        public void StreamOutcome_RequestCancellation_RacingData_DrawsNoStreamClosedReset()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                using var requestCts = new CancellationTokenSource();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/cancel-race"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), requestCts.Token).AsTask();
                int streamId = (await serverCodec.ReadFrameAsync(16384, cts.Token)).StreamId;

                await AssertNoStreamClosedResetWhileResetPathHeldAsync(
                    conn, serverCodec, streamId,
                    () =>
                    {
                        requestCts.Cancel();
                        return Task.CompletedTask;
                    },
                    cts.Token);

                try
                {
                    await responseTask;
                    Assert.Fail("the cancelled request must not complete");
                }
                catch (OperationCanceledException)
                {
                }

                conn.Dispose();
            });
        }

        [Test]
        public void StreamOutcome_BodySourceAbort_RacingData_DrawsNoStreamClosedReset()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/abort-race"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int streamId = (await serverCodec.ReadFrameAsync(16384, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                var response = await responseTask;

                await AssertNoStreamClosedResetWhileResetPathHeldAsync(
                    conn, serverCodec, streamId, async () => await response.DisposeAsync(), cts.Token);

                conn.Dispose();
            });
        }

        /// <summary>
        /// Runs <paramref name="reset"/> on a pool thread and holds it right after it removed the stream
        /// from the active map. Meanwhile the peer sends DATA for the stream and a PING: the ACK proves the
        /// read loop handled the DATA. Then the reset path is released and must send the only RST_STREAM,
        /// with CANCEL.
        /// </summary>
        private static async Task AssertNoStreamClosedResetWhileResetPathHeldAsync(
            Http2Connection conn,
            Http2FrameCodec serverCodec,
            int streamId,
            Func<Task> reset,
            CancellationToken ct)
        {
            var removed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim(false);
            int armed = 1;
            conn.TestHookAfterActiveStreamRemoved = id =>
            {
                if (id != streamId || Interlocked.Exchange(ref armed, 0) == 0)
                    return;

                removed.TrySetResult(true);
                release.Wait(TimeSpan.FromSeconds(10)); // bounded so a broken test cannot hang the pool thread
            };

            try
            {
                var resetTask = Task.Run(reset);
                await removed.Task;

                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "racing", endStream: false), ct);
                var ping = new byte[] { 7, 3, 0, 8, 1, 3, 0, 8 };
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = (byte[])ping.Clone(),
                    Length = 8
                }, ct);

                while (true)
                {
                    var frame = await serverCodec.ReadFrameAsync(16384, ct);
                    if (frame.Type == Http2FrameType.RstStream && frame.StreamId == streamId)
                        Assert.Fail("DATA racing the off-loop reset drew RST_STREAM " + ReadErrorCode(frame));

                    if (frame.Type == Http2FrameType.Ping && frame.HasFlag(Http2FrameFlags.Ack) && frame.Payload[0] == 7)
                        break;
                }

                release.Set();
                await resetTask;

                var rst = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.RstStream && f.StreamId == streamId, ct);
                Assert.AreEqual((uint)Http2ErrorCode.Cancel, ReadErrorCode(rst), "only RST_STREAM(CANCEL) is sent");
            }
            finally
            {
                release.Set();
                conn.TestHookAfterActiveStreamRemoved = null;
            }
        }

        // --- #691: a stall abort faults the body with UHttpException ---

        [Test]
        public void StreamOutcome_StallAbort_ReaderGetsTimeoutUntilItsOwnDispose()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                // Default 60 s stall timeout: the maintenance loop never scans this stream as stalled; the
                // test runs the scan itself with a clock reading past the timeout.
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/stall-fault"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int streamId = (await serverCodec.ReadFrameAsync(16384, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                var response = await responseTask;

                try
                {
                    await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "stall", endStream: false), cts.Token);
                    await PoolLeakPingBarrierAsync(serverCodec, cts.Token); // the chunk is buffered, unread

                    // The transport body source itself, below the response stream's own disposed check.
                    var bodySource = response.BodySourceForTesting;
                    Assert.IsInstanceOf<Http2ResponseBodySource>(bodySource);

                    long stallMs = conn.StallTimeoutMilliseconds;
                    conn.ScanForStalledStreams(Stopwatch.GetTimestamp() + Stopwatch.Frequency * (stallMs / 1000 + 60));

                    var rst = await ReadFrameMatchingAsync(
                        serverCodec, f => f.Type == Http2FrameType.RstStream && f.StreamId == streamId, cts.Token);
                    Assert.AreEqual((uint)Http2ErrorCode.Cancel, ReadErrorCode(rst));

                    var buffer = new byte[16];
                    for (int i = 0; i < 2; i++)
                    {
                        var error = AssertAsync.ThrowsAsync<UHttpException>(
                            async () => await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token));
                        Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                        StringAssert.Contains("stalled", error.Message);
                        StringAssert.Contains((stallMs / 1000).ToString() + "s", error.Message);

                        var sourceError = AssertAsync.ThrowsAsync<UHttpException>(
                            async () => await bodySource.ReadAsync(buffer.AsMemory(), cts.Token));
                        Assert.AreEqual(UHttpErrorType.Timeout, sourceError.HttpError.Type,
                            "the aborted source keeps reporting the stall fault until the caller disposes it");
                    }

                    // A body that ended in a transport fault has nothing to drain: no throw, no wait.
                    await bodySource.DrainAsync(cts.Token);

                    // The caller's own Dispose: only now does the source report ObjectDisposedException.
                    await bodySource.DisposeAsync();
                    AssertAsync.ThrowsAsync<ObjectDisposedException>(
                        async () => await bodySource.ReadAsync(buffer.AsMemory(), cts.Token));

                    await response.DisposeAsync();
                    AssertAsync.ThrowsAsync<ObjectDisposedException>(
                        async () => await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token));
                }
                finally
                {
                    // A failed assertion still disposes the response (testing.md) and the connection.
                    await response.DisposeAsync();
                    conn.Dispose();
                }
            });
        }

        // --- helpers ---

        private static (Http2Stream stream, OutcomeCountingHandler handler, Http2Connection connection) CreateOutcomeStream()
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://outcome.local/h2"));
            var connection = new Http2Connection(Stream.Null, new Http2Options(), new StreamingOptions());
            var handler = new OutcomeCountingHandler();
            var stream = new Http2Stream();
            stream.Initialize(1, request, handler, new RequestContext(request), 65535, 65535, connection);
            return (stream, handler, connection);
        }

        private static int ReadLifetimeRefCount(Http2Stream stream)
        {
            var field = typeof(Http2Stream).GetField(
                "_lifetimeRefCount",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            return (int)field.GetValue(stream);
        }

        private sealed class OutcomeCountingHandler : IHttpHandler
        {
            private int _startCount;
            private int _errorCount;

            public int StartCount => Volatile.Read(ref _startCount);
            public int ErrorCount => Volatile.Read(ref _errorCount);

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Interlocked.Increment(ref _startCount);
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Interlocked.Increment(ref _errorCount);
            }
        }
    }
}
