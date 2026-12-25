using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// RST_STREAM(HTTP_1_1_REQUIRED) frees a stream slot and stops the connection in one step (#1887): no
    /// waiting request opens a stream after it (RFC 9113 Sections 7 and 8.7).
    /// <see cref="Http2Connection.Http11RequiredCallback"/> runs on the read loop while it marks the
    /// connection, so what it sees there is the order, without timing.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void Http11RequiredReset_MarksConnectionBeforeItsSlotAdmitsAWaiter()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                int queuedWhenMarked = -1;
                conn.Http11RequiredCallback = () => queuedWhenMarked = conn.QueuedAdmissionCount;

                var open = SendForOrderTestAsync(conn, HttpMethod.GET, "/open", cts.Token);
                int streamId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                var queued = SendForOrderTestAsync(conn, HttpMethod.POST, "/queued", cts.Token);
                await WaitForConditionAsync(() => conn.QueuedAdmissionCount == 1, cts.Token);

                await serverCodec.WriteFrameAsync(
                    BuildRstStreamFrame(streamId, Http2ErrorCode.Http11Required), cts.Token);

                var reset = await TestHelpers.AssertThrowsAsync<Http2RetryableRequestException>(() => open);
                Assert.IsTrue(reset.Http11Required);
                Assert.IsFalse(reset.RequestNotProcessed, "the peer had the request (Section 8.7)");
                await AssertRefusedUnsentForHttp11Async(queued);
                Assert.AreEqual(1, queuedWhenMarked, "the freed slot admitted the waiter before the mark");
                await AssertClosesWithoutHeadersAsync(serverCodec, cts.Token);
            });
        }

        /// <summary>
        /// A request that has its slot but no stream yet waits for the write lock, which the held HEADERS of
        /// another request keep. It is refused unsent, and the connection closes only after the last stream.
        /// </summary>
        [Test]
        public void Http11RequiredReset_RefusesAdmittedRequestWithoutStream_OtherStreamFinishes()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                GatedWriteStream clientStream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, wrapClientStream: inner => clientStream = new GatedWriteStream(inner));
                var serverCodec = new Http2FrameCodec(serverStream);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 3, cts.Token);

                var refused = SendForOrderTestAsync(conn, HttpMethod.GET, "/refused", cts.Token);
                int refusedId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                var headersHeld = clientStream.BlockWrite(_ => true);
                var other = SendForOrderTestAsync(conn, HttpMethod.GET, "/other", cts.Token);
                await WithWatchdog(headersHeld, cts.Token);
                var admitted = SendForOrderTestAsync(conn, HttpMethod.POST, "/admitted", cts.Token);
                await WaitForConditionAsync(() => !conn.HasFreeStreamSlot, cts.Token);
                Assert.AreEqual(0, conn.QueuedAdmissionCount, "the request has its slot");

                await serverCodec.WriteFrameAsync(
                    BuildRstStreamFrame(refusedId, Http2ErrorCode.Http11Required), cts.Token);
                await TestHelpers.AssertThrowsAsync<Http2RetryableRequestException>(() => refused);
                Assert.IsFalse(admitted.IsCompleted, "the HEADERS of the other request are still held");
                clientStream.Release();

                await AssertRefusedUnsentForHttp11Async(admitted);
                int otherId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                Assert.AreEqual(refusedId + 2, otherId);
                Assert.IsTrue(conn.IsAlive, "a stream is still open");
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(otherId, 200, endStream: true), cts.Token);
                using (var response = await other)
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                await AssertClosesWithoutHeadersAsync(serverCodec, cts.Token);
            });
        }

        /// <summary>The reset of a stream that a cancellation already ended is ignored, as any late RST_STREAM.</summary>
        [Test]
        public void Http11RequiredReset_StreamAlreadyRemoved_ConnectionKeepsAcceptingStreams()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                int marks = 0;
                conn.Http11RequiredCallback = () => marks++;

                using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var request = SendForOrderTestAsync(conn, HttpMethod.GET, "/cancelled", cancelled.Token);
                int streamId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                cancelled.Cancel();
                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(() => request);
                await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.RstStream, cts.Token);

                // The read loop drops the frame at its lookup, and at the removal when it lost the race there.
                await serverCodec.WriteFrameAsync(
                    BuildRstStreamFrame(streamId, Http2ErrorCode.Http11Required), cts.Token);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                Assert.IsFalse(conn.TryRemoveHttp11RequiredStream(streamId, out _));

                Assert.AreEqual(0, marks);
                var next = SendForOrderTestAsync(conn, HttpMethod.GET, "/next", cts.Token);
                int nextId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(nextId, 200, endStream: true), cts.Token);
                using (var response = await next)
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                conn.Dispose();
            });
        }

        private static Task<UHttpResponse> SendForOrderTestAsync(
            Http2Connection conn, HttpMethod method, string path, CancellationToken ct)
        {
            var request = new UHttpRequest(method, new Uri("https://test.example.com" + path));
            return conn.SendRequestAsync(request, new RequestContext(request), ct).AsTask();
        }

        private static async Task AssertRefusedUnsentForHttp11Async(Task request)
        {
            var refusal = await TestHelpers.AssertThrowsAsync<Http2RetryableRequestException>(() => request);
            Assert.IsTrue(refusal.RequestNotProcessed);
            Assert.IsTrue(refusal.Http11Required);
        }

        // Reads to the end of the stream: the connection closed itself and opened no stream before that.
        private static Task AssertClosesWithoutHeadersAsync(Http2FrameCodec serverCodec, CancellationToken ct) =>
            TestHelpers.AssertThrowsInstanceOfAsync<IOException>(() => ReadHeadersFrameAsync(serverCodec, ct));
    }
}
