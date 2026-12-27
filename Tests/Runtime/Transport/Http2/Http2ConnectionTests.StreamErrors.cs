using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// Stream-scoped outcomes: a malformed PRIORITY frame is a stream error (RFC 9113 Section 6.3, #706),
    /// an empty known-length streamed body with trailers still ends the stream (Section 8.1, #709), the
    /// request token firing after the response started does not fail the dispatch (#711), and a body
    /// source never credits a stream that was re-rented after it was aborted (#688).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        // --- #706: PRIORITY ---

        [Test]
        public void Priority_InvalidLength_ResetsOnlyThatStreamWithFrameSizeError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var requestA = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/a"));
                var taskA = conn.SendRequestAsync(requestA, new RequestContext(requestA), cts.Token).AsTask();
                var headersA = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                var requestB = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/b"));
                var taskB = conn.SendRequestAsync(requestB, new RequestContext(requestB), cts.Token).AsTask();
                var headersB = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                // RFC 9113 Section 6.3: a PRIORITY frame of a length other than 5 is a stream error of
                // type FRAME_SIZE_ERROR, not a connection error (the helper fails on GOAWAY).
                await serverCodec.WriteFrameAsync(BuildPriorityFrameWithPayload(headersA.StreamId, new byte[4]), cts.Token);

                var rst = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.RstStream, cts.Token);
                Assert.AreEqual(headersA.StreamId, rst.StreamId);
                Assert.AreEqual((uint)Http2ErrorCode.FrameSizeError, ReadErrorCode(rst));

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await taskA);
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type);
                Assert.IsInstanceOf<Http2ProtocolException>(ex.HttpError.InnerException);

                // The other stream and the connection continue.
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headersB.StreamId, 200, endStream: true), cts.Token);
                using (var responseB = await WithWatchdogResult(taskB, cts.Token))
                    Assert.AreEqual(HttpStatusCode.OK, responseB.StatusCode);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        [Test]
        public void Priority_SelfDependency_IsIgnored()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/self"));
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                int streamId = headers.StreamId;

                // The priority scheme is deprecated (RFC 9113 Section 5.3.2): the dependency is ignored.
                var selfDependency = new byte[]
                {
                    (byte)((streamId >> 24) & 0x7F), (byte)(streamId >> 16), (byte)(streamId >> 8), (byte)streamId, 15
                };
                await serverCodec.WriteFrameAsync(BuildPriorityFrameWithPayload(streamId, selfDependency), cts.Token);
                await serverCodec.WriteFrameAsync(BuildPingFrame(), cts.Token);

                // Frames are handled in order: the PING ACK proves the PRIORITY frame was processed, and
                // nothing (no RST_STREAM, no GOAWAY) was sent for it.
                var next = await ReadFrameMatchingAsync(serverCodec, _ => true, cts.Token);
                Assert.AreEqual(Http2FrameType.Ping, next.Type);
                Assert.IsTrue(next.HasFlag(Http2FrameFlags.Ack));

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200, endStream: true), cts.Token);
                using (var response = await WithWatchdogResult(task, cts.Token))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        [Test]
        public void Priority_InvalidLength_OnStreamThatIsNotActive_IsDroppedWithoutReset()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // RST_STREAM is never sent on an idle stream (RFC 9113 Section 6.4): the frame is dropped.
                await serverCodec.WriteFrameAsync(BuildPriorityFrameWithPayload(101, new byte[4]), cts.Token);
                await serverCodec.WriteFrameAsync(BuildPingFrame(), cts.Token);

                var next = await ReadFrameMatchingAsync(serverCodec, _ => true, cts.Token);
                Assert.AreEqual(Http2FrameType.Ping, next.Type);
                Assert.IsTrue(next.HasFlag(Http2FrameFlags.Ack));
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        // --- #709: empty known-length streamed body with trailers ---

        [Test]
        public void StreamedBody_KnownLengthZero_WithTrailers_EndsStreamWithTrailers()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var decoder = new HpackDecoder();

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/empty"))
                    .WithStreamBody(new MemoryStream(Array.Empty<byte>()), contentLength: 0)
                    .WithRequestTrailers(
                        new[] { "X-Checksum" },
                        () =>
                        {
                            var trailers = new HttpHeaders();
                            trailers.Set("X-Checksum", "empty");
                            return trailers;
                        });
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                Assert.IsFalse(headers.EndStream, "trailers follow, so HEADERS do not end the stream");
                decoder.Decode(headers.Block, 0, headers.Block.Length);

                // The next frame is the trailer block with END_STREAM, never RST_STREAM(CANCEL).
                var trailerBlock = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                Assert.AreEqual(headers.StreamId, trailerBlock.StreamId);
                Assert.IsTrue(trailerBlock.EndStream);
                var decodedTrailers = decoder.Decode(trailerBlock.Block, 0, trailerBlock.Block.Length);
                CollectionAssert.AreEqual(
                    new[] { ("x-checksum", "empty") },
                    decodedTrailers);

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                using (var response = await WithWatchdogResult(task, cts.Token))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                await AssertNoResetBeforePingAckAsync(serverCodec, headers.StreamId, cts.Token);
                conn.Dispose();
            });
        }

        [Test]
        public void StreamedBody_KnownLengthZero_TrailerProviderReturnsNone_EndsStreamWithEmptyData()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/empty"))
                    .WithStreamBody(new MemoryStream(Array.Empty<byte>()), contentLength: 0)
                    .WithRequestTrailers(new[] { "X-Checksum" }, () => new HttpHeaders());
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();

                var headers = await ReadHeaderBlockAsync(serverCodec, cts.Token);
                Assert.IsFalse(headers.EndStream);

                var end = await ReadFrameMatchingAsync(serverCodec, f => f.StreamId == headers.StreamId, cts.Token);
                Assert.AreEqual(Http2FrameType.Data, end.Type, "expected an empty END_STREAM DATA frame");
                Assert.AreEqual(0, end.Length);
                Assert.IsTrue(end.HasFlag(Http2FrameFlags.EndStream));

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                using (var response = await WithWatchdogResult(task, cts.Token))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                await AssertNoResetBeforePingAckAsync(serverCodec, headers.StreamId, cts.Token);
                conn.Dispose();
            });
        }

        // --- #711: request token after the response started ---

        [Test]
        public void RequestTokenCancelled_DuringUploadAfterResponseStart_DispatchCompletesAndBodyGetsTimeout()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsyncWithInitialWindow(0, cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"))
                    .WithBody(new byte[4096]);
                var handler = new ResponseStartRecordingHandler();
                using var requestCts = new CancellationTokenSource();

                // The request token stands for the deadline: the caller's own token never fires.
                var dispatch = conn.DispatchAsync(
                    request, handler, new RequestContext(request), requestCts.Token, CancellationToken.None);

                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                // The response starts while the upload is blocked on the zero stream window.
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 200), cts.Token);
                await WithWatchdog(handler.ResponseStarted.Task, cts.Token);

                requestCts.Cancel();

                // The dispatch ends without an error: a failure here becomes OnResponseError after
                // OnResponseStart in RawSocketTransport (IHttpHandler contract).
                await WithWatchdog(dispatch, cts.Token);
                Assert.AreEqual(1, handler.ResponseStartCount);
                Assert.AreEqual(0, handler.ErrorCount);

                // The upload is ended with RST_STREAM(CANCEL) and the body reader gets the timeout.
                var rst = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.RstStream && f.StreamId == headers.StreamId, cts.Token);
                Assert.AreEqual((uint)Http2ErrorCode.Cancel, ReadErrorCode(rst));

                var readError = await TestHelpers.AssertThrowsAsync<UHttpException>(
                    async () => await handler.Body.ReadAsync(new byte[16], CancellationToken.None));
                Assert.AreEqual(UHttpErrorType.Timeout, readError.HttpError.Type);

                await handler.Body.DisposeAsync();
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        // --- #688: body source lease ---

        [Test]
        public void BodySource_ChunkConsumedAfterAbort_StreamReRented_NoCreditAndNoWindowUpdate()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // A live request keeps its stream id open on the connection.
                var liveRequest = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/live"));
                var liveTask = conn.SendRequestAsync(liveRequest, new RequestContext(liveRequest), cts.Token).AsTask();
                var liveHeaders = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                int liveStreamId = liveHeaders.StreamId;

                // A body source created for an earlier rental (stream id 99) of a stream object.
                const int staleStreamId = 99;
                var staleRequest = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/stale"));
                var staleContext = new RequestContext(staleRequest);
                var handler = new ResponseStartRecordingHandler();
                var stream = new Http2Stream();
                stream.Initialize(staleStreamId, staleRequest, handler, staleContext, 65535, 65535, conn);
                var source = new Http2ResponseBodySource(conn, stream, null, completed: false);

                // The test's own reference keeps the object out of the shared pool when the source lets go.
                Assert.IsTrue(stream.TryAcquireLease(staleStreamId, conn));
                source.Abort();
                await source.DisposeAsync();

                // The object is re-rented for the live stream id (what the pool does after a release).
                stream.Initialize(liveStreamId, staleRequest, handler, staleContext, 65535, 65535, conn);
                int windowBefore = stream.RecvWindowSize;

                // The reader that consumed a chunk before the abort resumes now.
                var completeChunk = typeof(Http2ExchangeBody).GetMethod(
                    "CompleteDetachedChunk", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(completeChunk);
                // Above the WINDOW_UPDATE threshold (half the default 1 MiB window), so it is only held back by the lease.
                completeChunk.Invoke(
                    stream.Body, new object[] { new Http2ResponseBodyChunk { FlowControlledLength = 600000 } });

                Assert.AreEqual(windowBefore, stream.RecvWindowSize, "the re-rented stream was credited");

                // Every frame the consumer could have written precedes the PING ACK.
                await serverCodec.WriteFrameAsync(BuildPingFrame(), cts.Token);
                while (true)
                {
                    var frame = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    if (frame.Type == Http2FrameType.Ping && frame.HasFlag(Http2FrameFlags.Ack))
                        break;

                    Assert.AreNotEqual(Http2FrameType.WindowUpdate, frame.Type,
                        $"unexpected WINDOW_UPDATE on stream {frame.StreamId}");
                    Assert.AreNotEqual(Http2FrameType.GoAway, frame.Type);
                }

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(liveStreamId, 200, endStream: true), cts.Token);
                using (var response = await WithWatchdogResult(liveTask, cts.Token))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                conn.Dispose();
            });
        }

        private static Http2Frame BuildPriorityFrameWithPayload(int streamId, byte[] payload) => new Http2Frame
        {
            Type = Http2FrameType.Priority,
            Flags = Http2FrameFlags.None,
            StreamId = streamId,
            Payload = payload,
            Length = payload.Length
        };

        /// <summary>Reads up to the ACK of a PING sent now and fails on a RST_STREAM for the stream.</summary>
        private static async Task AssertNoResetBeforePingAckAsync(
            Http2FrameCodec serverCodec, int streamId, CancellationToken ct)
        {
            await serverCodec.WriteFrameAsync(BuildPingFrame(), ct);
            while (true)
            {
                var frame = await ReadFrameMatchingAsync(serverCodec, _ => true, ct);
                if (frame.Type == Http2FrameType.Ping && frame.HasFlag(Http2FrameFlags.Ack))
                    return;

                Assert.IsFalse(
                    frame.Type == Http2FrameType.RstStream && frame.StreamId == streamId,
                    "unexpected RST_STREAM error " + (frame.Length >= 4 ? ReadErrorCode(frame) : 0));
            }
        }

        private sealed class ResponseStartRecordingHandler : IHttpHandler
        {
            public readonly TaskCompletionSource<bool> ResponseStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            private int _responseStartCount;
            private int _errorCount;

            public int ResponseStartCount => Volatile.Read(ref _responseStartCount);
            public int ErrorCount => Volatile.Read(ref _errorCount);
            public IResponseBodySource Body { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                Body = body;
                Interlocked.Increment(ref _responseStartCount);
                ResponseStarted.TrySetResult(true);
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Interlocked.Increment(ref _errorCount);
            }
        }
    }
}
