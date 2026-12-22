using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1688: a stream failure while the dispatch is not yet waiting for the response (the 100-continue wait, a
    /// blocked DATA write) reaches the handler exactly once, whatever ends the dispatch afterwards. Failures
    /// that may be replayed (REFUSED_STREAM, a lost connection) still are.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        [Test]
        public void ExpectWait_StreamFailure_IsReportedOnce(
            [Values("reset", "malformed")] string failure,
            [Values] bool errorCallbackThrows)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                var log = new ExpectLog();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    log,
                    (request, expects) => !expects
                        ? null
                        : codec.WriteFrameAsync(
                            failure == "reset"
                                ? RstStream(request.StreamId, Http2ErrorCode.InternalError)
                                : HeadersWithoutStatus(request.StreamId),
                            ct),
                    request => RespondAsync(codec, request, ct),
                    ct), cts.Token);
                var spareUsed = AddSpareConnection(harness, cts.Token);

                var upload = ExpectUpload();
                var context = new RequestContext(upload);
                var handler = new CountingErrorHandler(failResponseStart: false, rethrowError: errorCallbackThrows);
                var thrown = await DispatchCapturingAsync(harness, upload, handler, context, cts.Token);
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);

                Assert.AreEqual(1, handler.ErrorCallbacks, "OnResponseError runs exactly once");
                Assert.AreEqual(0, handler.ResponseStarts, "the response never started");
                if (errorCallbackThrows)
                    Assert.AreSame(handler.FirstError, thrown, "the handler's own exception surfaces unchanged");
                else
                    Assert.IsNull(thrown, thrown?.ToString());
                await AssertConnectionStaysAsync(harness, spareUsed, cts.Token);
                Assert.IsFalse(
                    log.Snapshot().Any(e => e.StartsWith("DATA", StringComparison.Ordinal)),
                    "the body of a failed request is not sent");
            });
        }

        [Test]
        public void ExpectWait_RefusedStream_IsStillReplayed()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                int refused = 0;
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    new ExpectLog(),
                    (request, expects) =>
                    {
                        if (!expects)
                            return null;
                        return Interlocked.Increment(ref refused) == 1
                            ? codec.WriteFrameAsync(RstStream(request.StreamId, Http2ErrorCode.RefusedStream), ct)
                            : RespondAsync(codec, request, ct);
                    },
                    request => RespondAsync(codec, request, ct),
                    ct), cts.Token);

                var upload = ExpectUpload();
                var context = new RequestContext(upload);
                var handler = new CountingErrorHandler(failResponseStart: false, rethrowError: false);
                var thrown = await DispatchCapturingAsync(harness, upload, handler, context, cts.Token);
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);

                Assert.IsNull(thrown, thrown?.ToString());
                Assert.AreEqual(0, handler.ErrorCallbacks, "a replayed failure is not reported");
                Assert.AreEqual(1, handler.ResponseStarts);
                Assert.AreEqual(1, context.Timeline.Count(e => e.Name == "TransportH2RetryUnprocessed"));
            });
        }

        /// <summary>An idempotent request is replayed on another connection; a POST is reported once.</summary>
        [TestCase(HttpMethod.PUT, true)]
        [TestCase(HttpMethod.POST, false)]
        public void ExpectWait_ConnectionLost_IsReplayedOrReportedOnce(HttpMethod method, bool replayed)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness(new Http2Options(), LongExpectWait());
                harness.AddIdleConnection((codec, server, ct) => ServeExpectAsync(
                    codec,
                    new ExpectLog(),
                    (request, expects) =>
                    {
                        if (expects)
                            server.Dispose();
                        return null;
                    },
                    request => RespondAsync(codec, request, ct),
                    ct), null, cts.Token);
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    new ExpectLog(),
                    (request, expects) => RespondAsync(codec, request, ct),
                    request => null,
                    ct), cts.Token);

                var upload = NewBlockedUpload(method).WithExpectContinue();
                var context = new RequestContext(upload);
                var handler = new CountingErrorHandler(failResponseStart: false, rethrowError: false);
                var thrown = await DispatchCapturingAsync(harness, upload, handler, context, cts.Token);
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);

                Assert.IsNull(thrown, thrown?.ToString());
                Assert.AreEqual(replayed ? 0 : 1, handler.ErrorCallbacks);
                Assert.AreEqual(replayed ? 1 : 0, handler.ResponseStarts);
                Assert.AreEqual(replayed ? 1 : 0, context.Timeline.Count(e => e.Name == "TransportH2StaleRetry"));
            });
        }

        [TestCase(HttpMethod.PUT)]
        [TestCase(HttpMethod.POST)]
        public void BlockedDataWrite_StreamReset_ThenConnectionCloses_IsReportedOnce(HttpMethod method)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness();
                Stream server = null;
                AddResettingConnection(harness, stream => server = stream, cts.Token);
                var spareUsed = AddSpareConnection(harness, cts.Token);

                var upload = NewBlockedUpload(method);
                var handler = new CountingErrorHandler(failResponseStart: false, rethrowError: false);
                var dispatch = DispatchCapturingAsync(harness, upload, handler, new RequestContext(upload), cts.Token);
                await WaitForConditionAsync(() => handler.ErrorCallbacks > 0, cts.Token);
                Assert.IsFalse(dispatch.IsCompleted, "the DATA write is still blocked");

                server.Dispose();
                var thrown = await dispatch;
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);

                Assert.IsNull(thrown, thrown?.ToString());
                Assert.AreEqual(1, handler.ErrorCallbacks, "OnResponseError runs exactly once");
                StringAssert.Contains("RST_STREAM", handler.FirstError.HttpError.Message);
                Assert.AreEqual(0, handler.ResponseStarts);
                Assert.IsFalse(Volatile.Read(ref spareUsed.Value), "a reported failure is not replayed");
            });
        }

        /// <summary>
        /// The request deadline ends the upload, which waits for its body source, after the reset was reported.
        /// </summary>
        [Test]
        public void BlockedBodyRead_StreamReset_ThenDeadline_IsReportedOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness();
                var body = new BlockedReadStream();
                harness.AddIdleConnection((codec, ct) => ServeExpectAsync(
                    codec,
                    new ExpectLog(),
                    (request, _) => request.Path == "/upload"
                        ? ResetWhenBlockedAsync(codec, request.StreamId, body.ReadStarted, ct)
                        : null,
                    request => RespondAsync(codec, request, ct),
                    ct), cts.Token);
                var spareUsed = AddSpareConnection(harness, cts.Token);

                var upload = NewUpload().WithStreamBody(body, 4096).WithTimeout(TimeSpan.FromSeconds(1));
                var handler = new CountingErrorHandler(failResponseStart: false, rethrowError: false);
                var thrown = await DispatchCapturingAsync(
                    harness, upload, handler, new RequestContext(upload), cts.Token);
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);

                Assert.IsNull(thrown, thrown?.ToString());
                Assert.AreEqual(1, handler.ErrorCallbacks, "the timeout is not a second failure of the request");
                Assert.AreEqual(0, handler.ResponseStarts);
                Assert.IsFalse(Volatile.Read(ref spareUsed.Value), "a reported failure is not replayed");
            });
        }

        // --- Helpers ---

        private static long ActiveStreamCount() => Http2StreamPool.GetDiagnostics().ActiveCount;

        /// <summary>
        /// A stream goes back to the pool only after its queued OnResponseError ran, so a second callback that
        /// was still queued when the dispatch ended is counted too.
        /// </summary>
        private static Task WaitForQueuedCallbacksAsync(long streamsBefore, CancellationToken ct) =>
            WaitForConditionAsync(() => ActiveStreamCount() <= streamsBefore, ct);

        private static UHttpRequest NewBlockedUpload(HttpMethod method) =>
            new UHttpRequest(method, new Uri($"https://{Host}:{Port}/upload"))
                .WithBody(new byte[4096]);

        /// <summary>
        /// A connection whose first DATA write above 1024 bytes blocks; the server then resets that stream with
        /// INTERNAL_ERROR.
        /// </summary>
        private static void AddResettingConnection(Harness harness, Action<Stream> onServer, CancellationToken ct)
        {
            Task dataBlocked = null;
            harness.AddIdleConnection(
                (codec, server, token) =>
                {
                    onServer(server);
                    return ServeExpectAsync(
                        codec,
                        new ExpectLog(),
                        (request, _) => request.Path == "/upload"
                            ? ResetWhenBlockedAsync(codec, request.StreamId, dataBlocked, token)
                            : null,
                        request => RespondAsync(codec, request, token),
                        token);
                },
                null,
                ct,
                wrapClientStream: inner =>
                {
                    var gated = new GatedWriteStream(inner);
                    dataBlocked = gated.BlockWrite(count => count > 1024);
                    return gated;
                });
        }

        private static async Task ResetWhenBlockedAsync(
            Http2FrameCodec codec, int streamId, Task dataBlocked, CancellationToken ct)
        {
            await dataBlocked;
            await codec.WriteFrameAsync(RstStream(streamId, Http2ErrorCode.InternalError), ct);
        }

        /// <summary>A body source whose read ends only with the token it was called with.</summary>
        private sealed class BlockedReadStream : MemoryStream
        {
            private readonly TaskCompletionSource<bool> _readStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task ReadStarted => _readStarted.Task;

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                _readStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _readStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }

        /// <summary>A second connection that only a wrong replay would use.</summary>
        private static StrongBox<bool> AddSpareConnection(Harness harness, CancellationToken ct)
        {
            var used = new StrongBox<bool>();
            harness.AddIdleConnection((codec, token) =>
            {
                Volatile.Write(ref used.Value, true);
                return ServeAsync(codec, (c, request) => RespondAsync(c, request, token), token);
            }, ct);
            return used;
        }

        /// <summary>A response without :status, malformed (RFC 9113 Section 8.3.2).</summary>
        private static Http2Frame HeadersWithoutStatus(int streamId)
        {
            var block = new HpackEncoder().Encode(new List<(string, string)> { ("x-test", "1") }).ToArray();
            return new Http2Frame
            {
                Type = Http2FrameType.Headers,
                Flags = Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream,
                StreamId = streamId,
                Payload = block,
                Length = block.Length
            };
        }
    }
}
