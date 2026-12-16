using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// HTTP/2 trailer filtering (#699), stream errors after the response started (#1216) and the
    /// PROTOCOL_ERROR cause of malformed-response failures (#1247).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private static readonly string[] s_prohibitedTrailerNames =
        {
            "cache-control", "content-encoding", "location", "www-authenticate"
        };

        // RFC 9110 Section 6.5.1: trailer fields that control framing, routing, authentication, caching or
        // content handling are not merged into the header section and are discarded here, as on HTTP/1.1.
        [TestCase(false, TestName = "Trailers_ProhibitedFields_AreDropped_Buffered")]
        [TestCase(true, TestName = "Trailers_ProhibitedFields_AreDropped_Streaming")]
        public void Trailers_ProhibitedFields_AreDropped(bool streaming)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/trailers"));
                var context = new RequestContext(request);
                var bufferedTask = streaming ? null : conn.SendRequestAsync(request, context, cts.Token).AsTask();
                var streamingTask = streaming
                    ? conn.SendStreamingRequestAsync(request, context, cts.Token).AsTask()
                    : null;

                var requestHeaders = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                int streamId = requestHeaders.StreamId;

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "ab", endStream: false), cts.Token);
                await serverCodec.WriteFrameAsync(BuildTrailingHeadersFrame(streamId, new Dictionary<string, string>
                {
                    { "cache-control", "no-store" },
                    { "content-encoding", "gzip" },
                    { "location", "https://evil.example/" },
                    { "www-authenticate", "Basic realm=\"x\"" },
                    { "x-trailer", "ok" }
                }), cts.Token);

                if (streaming)
                {
                    await using var response = await WithWatchdogResult(streamingTask, cts.Token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual("ab", await ReadAllTextAsync(response, cts.Token));
                    AssertOnlyPermittedTrailer(response.Headers, await response.GetTrailersAsync(cts.Token));
                }
                else
                {
                    using var response = await WithWatchdogResult(bufferedTask, cts.Token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                    Assert.AreEqual("ab", response.GetBodyAsString());
                    AssertOnlyPermittedTrailer(response.Headers, response.Trailers);
                }

                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        private static void AssertOnlyPermittedTrailer(HttpHeaders headers, HttpHeaders trailers)
        {
            Assert.AreEqual("ok", trailers.Get("x-trailer"));
            Assert.AreEqual(1, trailers.Count, "only the permitted trailer is kept");
            foreach (var name in s_prohibitedTrailerNames)
            {
                Assert.IsFalse(trailers.Contains(name), name + " must be dropped from the trailers");
                Assert.IsFalse(headers.Contains(name), name + " must not be merged into the headers");
            }
        }

        // RFC 9113 Section 8.7: REFUSED_STREAM promises nothing was processed only before the response; once
        // the response started, the body fault must not carry the replay marker (#1216).
        [Test]
        public void RefusedStreamAfterResponseHeaders_BodyFaultIsNotMarkedUnprocessed()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/refused"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token)
                    .AsTask();
                var requestHeaders = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                int streamId = requestHeaders.StreamId;

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                await using var response = await WithWatchdogResult(responseTask, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                var refused = new byte[] { 0, 0, 0, (byte)Http2ErrorCode.RefusedStream };
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.RstStream,
                    Flags = Http2FrameFlags.None,
                    StreamId = streamId,
                    Payload = refused,
                    Length = refused.Length
                }, cts.Token);

                var bodyError = await TestHelpers.AssertThrowsAsync<UHttpException>(
                    async () => await ReadAllTextAsync(response, cts.Token));
                Assert.AreEqual(UHttpErrorType.NetworkError, bodyError.HttpError.Type, bodyError.ToString());
                StringAssert.Contains("RST_STREAM: RefusedStream", bodyError.HttpError.Message);
                Assert.IsNotInstanceOf<Http2RetryableRequestException>(bodyError, "no replay marker on the body");
                Http2FailureAssert.IsNotMarkedUnprocessed(bodyError);

                var trailersError = await TestHelpers.AssertThrowsAsync<UHttpException>(
                    async () => await response.GetTrailersAsync(cts.Token));
                Assert.IsNotInstanceOf<Http2RetryableRequestException>(trailersError, "no replay marker on the trailers");

                Assert.IsTrue(conn.IsAlive, "a stream error never ends the connection (RFC 9113 Section 5.4.2)");
                conn.Dispose();
            });
        }

        // RFC 9113 Section 8.1.1: a malformed trailer section after the response started faults the body
        // with the PROTOCOL_ERROR stream error as its cause (#1247, header path, streaming read).
        [Test]
        public void MalformedTrailers_StreamingBody_FaultCarriesProtocolErrorCause()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/bad-trailers"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token)
                    .AsTask();
                var requestHeaders = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                int streamId = requestHeaders.StreamId;

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                await using var response = await WithWatchdogResult(responseTask, cts.Token);

                // A connection-specific field is malformed in any field section (RFC 9113 Section 8.2.2).
                await serverCodec.WriteFrameAsync(BuildTrailingHeadersFrame(streamId,
                    new Dictionary<string, string> { { "transfer-encoding", "chunked" } }), cts.Token);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(
                    async () => await ReadAllTextAsync(response, cts.Token));
                StringAssert.Contains("Malformed HTTP/2 response", ex.HttpError.Message);
                Http2FailureAssert.IsProtocolError(ex, Http2ErrorCode.ProtocolError);

                await AssertResetAsync(serverCodec, streamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }
    }
}
