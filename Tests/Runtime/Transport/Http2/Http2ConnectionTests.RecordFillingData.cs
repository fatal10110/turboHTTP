using System;
using System.Collections.Generic;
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
    /// #1704: the DATA payload that fills whole TLS records changes neither the send windows (RFC 9113 Section
    /// 6.9.1) nor where END_STREAM goes. The TLS records themselves: Http2UploadTlsRecordsTests.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private const int DefaultWindowBytes = 65535;

        [TestCase(false)]
        [TestCase(true)]
        public void RecordFillingData_UsesTheWholeSendWindowAndNoMore(bool streamed)
        {
            AssertAsync.Run(async () =>
            {
                const int bodyBytes = 100000;
                const int afterTheWindow = bodyBytes - DefaultWindowBytes;
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var task = SendUploadAsync(conn, bodyBytes, streamed, cts.Token);
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                var inTheWindow = await ReadDataSizesAsync(serverCodec, DefaultWindowBytes, cts.Token);
                CollectionAssert.AreEqual(new[] { 16375, 16375, 16375, 16375, 35 }, inTheWindow.Sizes);
                Assert.IsFalse(inTheWindow.EndStream);

                // The sender may go on only when both windows are open, so it sees them raised at once.
                await serverCodec.WriteFrameAsync(BuildWindowUpdateFrame(headers.StreamId, afterTheWindow), cts.Token);
                await serverCodec.WriteFrameAsync(BuildWindowUpdateFrame(0, afterTheWindow), cts.Token);
                var rest = await ReadDataSizesAsync(serverCodec, afterTheWindow, cts.Token);
                Assert.IsTrue(rest.EndStream);

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await task).StatusCode);
            });
        }

        // The end of a body that fits MAX_FRAME_SIZE stays one frame, even where it needs two TLS records.
        [TestCase(16375, new[] { 16375 })]
        [TestCase(16384, new[] { 16384 })]
        [TestCase(16385, new[] { 16375, 10 })]
        [TestCase(16375 + 16384, new[] { 16375, 16384 })]
        public void RecordFillingData_LastFrameTakesWhatFitsMaxFrameSize(int bodyBytes, int[] expected)
        {
            AssertAsync.Run(async () =>
            {
                foreach (bool streamed in new[] { false, true })
                {
                    using var cts = new CancellationTokenSource(10000);
                    var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                    var serverCodec = new Http2FrameCodec(serverStream);
                    var task = SendUploadAsync(conn, bodyBytes, streamed, cts.Token);
                    var headers = await ReadFrameMatchingAsync(
                        serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                    var data = await ReadDataSizesAsync(serverCodec, bodyBytes, cts.Token);
                    CollectionAssert.AreEqual(expected, data.Sizes, $"streamed: {streamed}");
                    Assert.IsTrue(data.EndStream);

                    await serverCodec.WriteFrameAsync(
                        BuildResponseHeadersFrame(headers.StreamId, 200, endStream: true), cts.Token);
                    Assert.AreEqual(HttpStatusCode.OK, (await task).StatusCode);
                }
            });
        }

        [TestCase(1, 1)]
        [TestCase(16374, 16374)]
        [TestCase(16375, 16375)]
        [TestCase(16384, 16375)]
        [TestCase(32758, 16375)]
        [TestCase(32759, 32759)]
        [TestCase((1 << 24) - 1, 1024 * 16384 - 9)]
        public void RecordFillingData_PayloadSize(int maxPayloadBytes, int expected)
        {
            Assert.AreEqual(expected, Http2FrameCodec.GetRecordFillingPayloadSize(maxPayloadBytes));
        }

        private static async Task<UHttpResponse> SendUploadAsync(
            Http2Connection conn, int bodyBytes, bool streamed, CancellationToken ct)
        {
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"));
            request = streamed
                ? request.WithStreamBody(new MemoryStream(new byte[bodyBytes]), bodyBytes)
                : request.WithBody(new byte[bodyBytes]);
            return await conn.SendRequestAsync(request, new RequestContext(request), ct);
        }

        /// <summary>Reads DATA frames until they carried exactly <paramref name="total"/> bytes.</summary>
        private static async Task<(List<int> Sizes, bool EndStream)> ReadDataSizesAsync(
            Http2FrameCodec serverCodec, int total, CancellationToken ct)
        {
            var sizes = new List<int>();
            bool endStream = false;
            while (total > 0)
            {
                var frame = await serverCodec.ReadFrameAsync(16384, ct);
                Assert.AreEqual(Http2FrameType.Data, frame.Type);
                Assert.IsFalse(endStream, "no DATA after END_STREAM");
                sizes.Add(frame.Length);
                total -= frame.Length;
                endStream = frame.HasFlag(Http2FrameFlags.EndStream);
            }

            Assert.AreEqual(0, total, "DATA beyond the expected bytes");
            return (sizes, endStream);
        }
    }
}
