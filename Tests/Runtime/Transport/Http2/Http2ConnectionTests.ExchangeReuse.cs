using System;
using System.Buffers;
using System.Diagnostics;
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
    /// #732: a request that reuses the pooled exchange of an earlier one is not reached by anything that still
    /// belongs to the earlier one: its late frames, its token, a stall scan, its body handle.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void ReusedExchange_LateFramesTokenScanAndOldBody_DoNotReachTheNextRequest()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                using var oldCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var (oldBody, oldStreamId, stream) = await ExchangeReuseStartAsync(
                    conn, serverCodec, "/old", oldCts.Token, cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(oldStreamId, "old, never read", endStream: false), cts.Token);
                await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token);
                await oldBody.DisposeAsync();
                await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.RstStream && f.StreamId == oldStreamId, cts.Token);
                await PoolLeakAssertReleasedAsync(conn, new[] { stream }, "after the old body was disposed");

                var (body, streamId, nextStream) = await ExchangeReuseStartAsync(
                    conn, serverCodec, "/next", cts.Token, cts.Token);
                Assert.AreSame(stream, nextStream, "the pooled exchange was reused");

                // The peer had these on the wire when the reset reached it (RFC 9113 Section 5.1).
                await serverCodec.WriteFrameAsync(BuildDataFrame(oldStreamId, "late", endStream: false), cts.Token);
                await serverCodec.WriteFrameAsync(BuildWindowUpdateFrame(oldStreamId, 1000), cts.Token);
                await serverCodec.WriteFrameAsync(BuildRstStreamFrame(oldStreamId, Http2ErrorCode.InternalError), cts.Token);
                await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token);

                oldCts.Cancel();
                oldBody.Abort();
                await oldBody.DisposeAsync();
                AssertAsync.ThrowsAsync<ObjectDisposedException>(
                    async () => await oldBody.ReadAsync(new byte[8], cts.Token));
                // The old body had unread data and an old tick; the open one has no data that could be stalled.
                conn.ScanForStalledStreams(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3600);

                await AssertNoResetBeforePingAckAsync(serverCodec, streamId, cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "next", endStream: true), cts.Token);
                var buffer = new byte[32];
                int total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer.AsMemory(total), cts.Token)) > 0)
                    total += read;
                Assert.AreEqual("next", Encoding.ASCII.GetString(buffer, 0, total));
                await body.DisposeAsync();

                conn.Dispose();
            });
        }

        [Test]
        public void ReusedExchange_StallScan_FaultsOnlyTheOpenBody()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var (oldBody, oldStreamId, stream) = await ExchangeReuseStartAsync(
                    conn, serverCodec, "/old", cts.Token, cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(oldStreamId, "old", endStream: true), cts.Token);
                await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token);
                Assert.IsTrue(oldBody.TryDetachBufferedBody(out var detached));
                await PoolLeakAssertReleasedAsync(conn, new[] { stream }, "after the old body was detached");

                var (body, streamId, nextStream) = await ExchangeReuseStartAsync(
                    conn, serverCodec, "/next", cts.Token, cts.Token);
                Assert.AreSame(stream, nextStream, "the pooled exchange was reused");
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "stalled", endStream: false), cts.Token);
                await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token);
                conn.ScanForStalledStreams(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3600);

                var stalled = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await body.ReadAsync(new byte[8], cts.Token));
                Assert.AreEqual(UHttpErrorType.Timeout, stalled.HttpError.Type);
                AssertAsync.ThrowsAsync<ObjectDisposedException>(
                    async () => await oldBody.ReadAsync(new byte[8], cts.Token));
                Assert.AreEqual("old", Encoding.ASCII.GetString(detached.Sequence.ToArray()), "the detached data is the caller's");
                detached.Dispose();
                await PoolLeakAssertReleasedAsync(conn, new[] { stream }, "after the stall");

                conn.Dispose();
            });
        }

        /// <summary>A request whose dispatch is over and whose response body is open.</summary>
        private async Task<(IResponseBodySource Body, int StreamId, Http2Stream Stream)> ExchangeReuseStartAsync(
            Http2Connection conn, Http2FrameCodec serverCodec, string path, CancellationToken token, CancellationToken watchdog)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com" + path));
            var handler = new PendingResponseStartHandler();
            var dispatch = conn.DispatchAsync(request, handler, new RequestContext(request), token);
            var headers = await PoolLeakReadHeadersAsync(serverCodec, watchdog);
            var stream = PoolLeakCaptureStreams(conn, 1)[0];
            await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 200, endStream: false), watchdog);
            var body = await WithWatchdogResult(handler.BodyTask, watchdog, "OnResponseStartAsync");
            handler.Complete();
            await WithWatchdog(dispatch, watchdog, "the dispatch");
            return (body, headers.StreamId, stream);
        }
    }
}
