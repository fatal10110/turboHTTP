using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// Stream state and response framing: frames after the peer's END_STREAM (RFC 9113 Section 5.1,
    /// #696), DATA on responses without content (RFC 9110 Section 6.4.1, #729), and content-length
    /// validation (RFC 9110 Section 8.6, RFC 9113 Section 8.1.1, #703).
    /// </summary>
    public partial class Http2ConnectionTests
    {
        public enum RemoteCloseKind
        {
            HeadersEndStream,
            DataEndStream,
            TrailersEndStream
        }

        // --- #696: frames on a stream the peer closed with END_STREAM ---

        [TestCase(RemoteCloseKind.HeadersEndStream, IdleFrameKind.Data)]
        [TestCase(RemoteCloseKind.HeadersEndStream, IdleFrameKind.Headers)]
        [TestCase(RemoteCloseKind.DataEndStream, IdleFrameKind.Data)]
        [TestCase(RemoteCloseKind.DataEndStream, IdleFrameKind.Headers)]
        [TestCase(RemoteCloseKind.TrailersEndStream, IdleFrameKind.Data)]
        [TestCase(RemoteCloseKind.TrailersEndStream, IdleFrameKind.Headers)]
        public void StreamState_FrameAfterReceivedEndStream_IsConnectionStreamClosed(
            RemoteCloseKind closeKind, IdleFrameKind lateFrame)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/done"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                int streamId = headers.StreamId;

                switch (closeKind)
                {
                    case RemoteCloseKind.HeadersEndStream:
                        await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200, endStream: true), cts.Token);
                        break;
                    case RemoteCloseKind.DataEndStream:
                        await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                        await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "ok", endStream: true), cts.Token);
                        break;
                    default:
                        await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                        await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "ok", endStream: false), cts.Token);
                        await serverCodec.WriteFrameAsync(
                            BuildFieldsFrame(streamId, true, ("x-trailer", "1")), cts.Token);
                        break;
                }

                using (var response = await WithWatchdogResult(responseTask, cts.Token))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                // The peer already ended this stream: it cannot have DATA or HEADERS in flight on it.
                await serverCodec.WriteFrameAsync(BuildFrameOnStream(lateFrame, streamId), cts.Token);

                var goaway = await ReadMatchingFrameAsync(serverCodec, f => f.Type == Http2FrameType.GoAway, 5000);
                Assert.AreEqual((uint)Http2ErrorCode.StreamClosed, ReadGoAwayErrorCode(goaway));

                conn.Dispose();
            });
        }

        [TestCase(IdleFrameKind.Data)]
        [TestCase(IdleFrameKind.Headers)]
        public void StreamState_FrameAfterOwnReset_IsTolerated(IdleFrameKind lateFrame)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var first = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/reset"));
                var firstTask = conn.SendRequestAsync(first, new RequestContext(first), cts.Token).AsTask();
                var firstHeaders = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                // A malformed response makes the client reset the open stream; frames the peer sent
                // before it saw the RST_STREAM must be discarded (RFC 9113 Section 5.1).
                await serverCodec.WriteFrameAsync(
                    BuildFieldsFrame(firstHeaders.StreamId, false, (":status", "200"), ("content-length", "abc")),
                    cts.Token);
                await AssertResetAsync(serverCodec, firstHeaders.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(async () => await WithWatchdogResult(firstTask, cts.Token));

                await serverCodec.WriteFrameAsync(BuildFrameOnStream(lateFrame, firstHeaders.StreamId), cts.Token);

                var second = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/next"));
                var secondTask = conn.SendRequestAsync(second, new RequestContext(second), cts.Token).AsTask();
                var secondHeaders = await ReadMatchingFrameAsync(serverCodec, f => f.Type == Http2FrameType.Headers, 5000);
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(secondHeaders.StreamId, 200, endStream: true), cts.Token);

                using (var response = await WithWatchdogResult(secondTask, cts.Token))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        [Test]
        public void StreamState_RemoteEndedWindow_IsBoundedAndForgetsOldIds()
        {
            var window = new Http2Connection.RemoteEndedStreamWindow();
            int capacity = Http2Connection.RemoteEndedStreamWindow.Capacity;

            window.Record(5);
            window.Record(1);
            Assert.IsTrue(window.Contains(1));
            Assert.IsTrue(window.Contains(5));
            Assert.IsFalse(window.Contains(3), "an id never recorded");
            Assert.IsFalse(window.Contains(7), "an id above the highest recorded one");

            // Even (server) and non-positive ids are never recorded.
            window.Record(2);
            window.Record(0);
            window.Record(-1);
            Assert.IsFalse(window.Contains(2));
            Assert.IsFalse(window.Contains(0));
            Assert.IsFalse(window.Contains(-1));

            // Moving the window up by exactly its capacity drops id 1 (slot reused), keeps id 5.
            int top = 1 + 2 * capacity;
            window.Record(top);
            Assert.IsTrue(window.Contains(top));
            Assert.IsFalse(window.Contains(1), "id 1 fell out of the window");
            Assert.IsTrue(window.Contains(5));
            Assert.IsFalse(window.Contains(top - 2), "a reused slot must not report the evicted id");

            // An id older than the window is not recorded.
            window.Record(1);
            Assert.IsFalse(window.Contains(1));

            // A jump past the whole window forgets everything below it.
            window.Record(top + 4 * capacity);
            Assert.IsFalse(window.Contains(5));
            Assert.IsFalse(window.Contains(top));
            Assert.IsTrue(window.Contains(top + 4 * capacity));

            // The highest client id stays in range.
            window.Record(int.MaxValue);
            Assert.IsTrue(window.Contains(int.MaxValue));
            Assert.IsFalse(window.Contains(int.MaxValue - 2));
        }

        // --- #729: DATA on a response that has no content ---

        [TestCase("HEAD", 200, "5")]
        [TestCase("HEAD", 200, null)]
        [TestCase("GET", 204, null)]
        [TestCase("GET", 304, "5")]
        public void StreamState_DataOnNoContentResponse_IsMalformed(string method, int status, string contentLength)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(method == "HEAD" ? HttpMethod.HEAD : HttpMethod.GET,
                    new Uri("https://test.example.com/no-content"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                var fields = new Dictionary<string, string>();
                if (contentLength != null)
                    fields["content-length"] = contentLength;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, status, fields), cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "abc", endStream: true), cts.Token);

                // RFC 9110 Section 6.4.1: no byte of it reaches the caller; the stream is reset as malformed.
                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(responseTask, cts.Token));
                StringAssert.Contains("exceeds content-length 0", ex.HttpError.Message);
                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        [TestCase("HEAD", 200, true)]
        [TestCase("HEAD", 200, false)]
        [TestCase("GET", 304, true)]
        [TestCase("GET", 204, false)]
        public void StreamState_NoContentResponseWithContentLength_IsAcceptedWithoutData(
            string method, int status, bool endStreamOnHeaders)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(method == "HEAD" ? HttpMethod.HEAD : HttpMethod.GET,
                    new Uri("https://test.example.com/no-content"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                // RFC 9113 Section 8.1.1: a non-zero content-length is allowed when there is no content.
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, status,
                    new Dictionary<string, string> { { "content-length", "100" } }, endStreamOnHeaders), cts.Token);
                if (!endStreamOnHeaders)
                    await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "", endStream: true), cts.Token);

                using (var response = await WithWatchdogResult(responseTask, cts.Token))
                {
                    Assert.AreEqual(status, (int)response.StatusCode);
                    Assert.AreEqual(0L, response.Body.Length);
                    Assert.AreEqual("100", response.Headers.Get("content-length"));
                }

                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        // --- #703: content-length validation ---

        [TestCase("abc")]
        [TestCase("5, 7")]
        [TestCase("5", "7")]
        [TestCase("99999999999999999999")]
        [TestCase("-5")]
        [TestCase("5,")]
        public void StreamState_InvalidOrConflictingContentLength_IsMalformed(params string[] values)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/length"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                var fields = new List<(string, string)> { (":status", "200") };
                fields.AddRange(values.Select(v => ("content-length", v)));
                await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId, false, fields.ToArray()), cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "hello", endStream: true), cts.Token);

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(responseTask, cts.Token));
                StringAssert.Contains("invalid or conflicting content-length", ex.HttpError.Message);
                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);
                Assert.IsTrue(conn.IsAlive);

                conn.Dispose();
            });
        }

        [TestCase("5")]
        [TestCase("5", "5")]
        [TestCase("5, 5")]
        [TestCase("5 ,\t5", "5")]
        public void StreamState_EqualContentLengthValues_AreAcceptedAsOne(params string[] values)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/length"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                var fields = new List<(string, string)> { (":status", "200") };
                fields.AddRange(values.Select(v => ("content-length", v)));
                await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId, false, fields.ToArray()), cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "hello", endStream: true), cts.Token);

                using (var response = await WithWatchdogResult(responseTask, cts.Token))
                {
                    Assert.AreEqual("hello", response.GetBodyAsString());
                    CollectionAssert.AreEqual(new[] { "5" }, response.Headers.GetValues("content-length"));
                }

                conn.Dispose();
            });
        }

        [Test]
        public void StreamState_ValidContentLength_KeepsDataTotalCheck()
        {
            // A valid single value still bounds the DATA total (RFC 9113 Section 8.1.1).
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/length"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                await serverCodec.WriteFrameAsync(BuildFieldsFrame(headers.StreamId, false,
                    (":status", "200"), ("content-length", "5"), ("content-length", "5")), cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "hel", endStream: true), cts.Token);

                var ex = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(responseTask, cts.Token));
                StringAssert.Contains("does not match content-length 5", ex.HttpError.Message);
                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.ProtocolError, cts.Token);

                conn.Dispose();
            });
        }

        [TestCase(null, true, null)]
        [TestCase(new[] { "0" }, true, 0L)]
        [TestCase(new[] { "42" }, true, 42L)]
        [TestCase(new[] { "042" }, true, 42L)]
        [TestCase(new[] { "42, 42,42" }, true, 42L)]
        [TestCase(new[] { "42", "42" }, true, 42L)]
        [TestCase(new[] { "9223372036854775807" }, true, long.MaxValue)]
        [TestCase(new[] { "9223372036854775808" }, false, null)]
        [TestCase(new[] { "" }, false, null)]
        [TestCase(new[] { "4 2" }, false, null)]
        [TestCase(new[] { "+42" }, false, null)]
        [TestCase(new[] { "0x2A" }, false, null)]
        [TestCase(new[] { "42,,42" }, false, null)]
        [TestCase(new[] { ",42" }, false, null)]
        [TestCase(new[] { "42", "43" }, false, null)]
        [TestCase(new[] { "42", "042, 41" }, false, null)]
        [TestCase(new[] { "٤٢" }, false, null)]
        public void StreamState_TryGetContentLength_ValidatesEveryValue(string[] values, bool valid, long? expected)
        {
            var headers = new HttpHeaders();
            if (values != null)
            {
                foreach (var value in values)
                    headers.Add("content-length", value);
            }

            Assert.AreEqual(valid, ResponseHeadValidator.TryGetContentLength(
                headers, ResponseFieldProtocol.Http2, out long? length, out _));
            Assert.AreEqual(expected, length);
        }

        private static Http2Frame BuildFieldsFrame(int streamId, bool endStream, params (string, string)[] fields)
        {
            byte[] block = Http2CodecTestConveniences.EncodeHeaderBlock(fields.ToList());
            var flags = Http2FrameFlags.EndHeaders;
            if (endStream)
                flags |= Http2FrameFlags.EndStream;

            return new Http2Frame
            {
                Type = Http2FrameType.Headers,
                Flags = flags,
                StreamId = streamId,
                Payload = block,
                Length = block.Length
            };
        }
    }
}
