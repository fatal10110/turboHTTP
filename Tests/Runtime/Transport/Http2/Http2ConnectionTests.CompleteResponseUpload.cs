using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #710: an upload blocked on flow control after the response is complete (the peer's END_STREAM, no
    /// RST_STREAM) abandons the rest of the body with RST_STREAM(NO_ERROR) and the dispatch completes
    /// without an error (RFC 9113 Section 8.1), instead of waiting for a WINDOW_UPDATE that never comes until
    /// the request deadline reports Timeout.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void CompleteResponse_UploadBlockedOnWindow_EndsWithRstNoError_AndDispatchSucceeds()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // Every stream window starts at 0: the uploader blocks before its first DATA frame.
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, 0), cts.Token);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/too-large"))
                    .WithBody(new byte[4096]);
                var handler = new BodyKeepingHandler();
                var dispatch = conn.DispatchAsync(request, handler, new RequestContext(request), cts.Token);

                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                // A complete early response and nothing else: no RST_STREAM, no WINDOW_UPDATE.
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 413, endStream: true), cts.Token);

                var end = await ReadFrameMatchingAsync(
                    serverCodec,
                    f => f.StreamId == headers.StreamId &&
                         (f.Type == Http2FrameType.Data || f.Type == Http2FrameType.RstStream),
                    cts.Token);
                Assert.AreEqual(Http2FrameType.RstStream, end.Type, "no DATA without window");
                Assert.AreEqual((byte)Http2ErrorCode.NoError, end.Payload[3]);

                await WithWatchdog(dispatch, cts.Token);
                Assert.AreEqual(413, handler.StatusCode);
                Assert.IsNull(handler.Error);
                await AssertNoFrameWithinAsync(serverCodec, TimeSpan.FromMilliseconds(100));
                Assert.AreEqual(0, GetActiveStreams(conn).Count, "the stream closed in both directions");
                Assert.IsTrue(conn.IsAlive);

                // The handler owns the body it kept; disposing it only now (the stream already closed) returns the
                // stream's last lifetime reference (#894).
                await handler.DisposeBodyAsync();
                conn.Dispose();
            });
        }

        [Test]
        public void CompleteResponse_EndStreamOnDataWhileUploadBlocked_WakesUploaderAndEndsWithRstNoError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, 0), cts.Token);

                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/early-stream"))
                    .WithBody(new byte[4096]);
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token)
                    .AsTask();

                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                // The response starts (its handler returns, which wakes the uploader once, and the uploader
                // waits again: the response is not complete yet). Only the END_STREAM on DATA completes it,
                // and that alone must wake the blocked uploader.
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 200), cts.Token);
                await using var response = await WithWatchdogResult(responseTask, cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "done", endStream: true), cts.Token);

                var end = await ReadFrameMatchingAsync(
                    serverCodec,
                    f => f.StreamId == headers.StreamId &&
                         (f.Type == Http2FrameType.Data || f.Type == Http2FrameType.RstStream),
                    cts.Token);
                Assert.AreEqual(Http2FrameType.RstStream, end.Type, "no DATA without window");
                Assert.AreEqual((byte)Http2ErrorCode.NoError, end.Payload[3]);

                Assert.AreEqual("done", await ReadAllTextAsync(response, cts.Token), "the response is kept");
                await AssertNoFrameWithinAsync(serverCodec, TimeSpan.FromMilliseconds(100));
                Assert.AreEqual(0, GetActiveStreams(conn).Count, "the stream closed in both directions");
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        /// <summary>
        /// Records the status and the error and leaves the response body alone (no abort) until the test disposes
        /// it with <see cref="DisposeBodyAsync"/>.
        /// </summary>
        private sealed class BodyKeepingHandler : IHttpHandler
        {
            private IResponseBodySource _body;

            public int StatusCode { get; private set; }
            public UHttpException Error { get; private set; }

            public ValueTask DisposeBodyAsync()
            {
                var body = Interlocked.Exchange(ref _body, null);
                return body != null ? body.DisposeAsync() : default;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                StatusCode = statusCode;
                _body = body;
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }
    }
}
