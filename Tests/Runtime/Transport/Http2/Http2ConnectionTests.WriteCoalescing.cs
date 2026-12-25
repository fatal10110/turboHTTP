using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #720: stream writes per frame. The codec writes straight to the TLS stream, which emits at least one
    /// record per write (at most 2^14 plaintext bytes each, RFC 8446 Section 5.1), so a frame split over two
    /// writes costs two records and two sends.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private const int TlsRecordPlaintextBytes = 16384;
        // The largest control frame the client writes: a PING or GOAWAY with its 8-byte payload.
        private const int LargestControlFrameBytes = FrameHeaderBytes + 8;

        [TestCase((int)Http2FrameType.Data, 0)]
        [TestCase((int)Http2FrameType.WindowUpdate, 4)]
        [TestCase((int)Http2FrameType.Ping, 8)]
        [TestCase((int)Http2FrameType.Settings, 36)]
        [TestCase((int)Http2FrameType.Headers, 300)]
        [TestCase((int)Http2FrameType.Data, 777)]
        [TestCase((int)Http2FrameType.Data, 16375)]
        [TestCase((int)Http2FrameType.Data, 16384)]
        public void FrameCodec_FrameUpToDefaultMaxSize_IsOneStreamWrite(int frameType, int payloadLength)
        {
            var type = (Http2FrameType)frameType;
            var (writeSizes, wire, payload) = WriteFrameRecordingSizes(type, payloadLength);

            CollectionAssert.AreEqual(new[] { FrameHeaderBytes + payloadLength }, writeSizes);
            AssertFrameBytes(wire, type, payload);
        }

        [TestCase(16385)]
        [TestCase(40000)]
        [TestCase(65535)]
        [TestCase(65536)]
        public void FrameCodec_LargeFrame_FillsTlsRecordsAndSendsHeaderWithFirstSlice(int payloadLength)
        {
            var (writeSizes, wire, payload) = WriteFrameRecordingSizes(Http2FrameType.Data, payloadLength);

            int frameBytes = FrameHeaderBytes + payloadLength;
            int fewestRecords = (frameBytes + TlsRecordPlaintextBytes - 1) / TlsRecordPlaintextBytes;
            Assert.AreEqual(fewestRecords, writeSizes.Count, "one write per full TLS record");
            Assert.IsTrue(writeSizes.All(size => size <= TlsRecordPlaintextBytes));
            Assert.AreEqual(TlsRecordPlaintextBytes, writeSizes[0], "the header goes with the first payload slice");
            AssertFrameBytes(wire, Http2FrameType.Data, payload);
        }

        [Test]
        public void FrameCodec_WriteFails_ReturnsTheFrameBufferOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var gate = new GatedWriteStream(new MemoryStream());
                var codec = new Http2FrameCodec(gate);
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;

                using var writeCts = new CancellationTokenSource();
                var held = gate.BlockWrite(_ => true);
                var write = codec.WriteFrameAsync(
                    Http2FrameType.Data, Http2FrameFlags.None, 1, new byte[777], writeCts.Token);
                await WithWatchdog(held, cts.Token);
                Assert.AreEqual(activeBefore + 1, ByteArrayPool.GetDiagnostics().ActiveCount,
                    "the frame is written from one pooled buffer, owned until the write ends");
                writeCts.Cancel();
                await AssertCancelledAsync(write, cts.Token);

                Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount);
            });
        }

        [Test]
        public void SmallPost_IsTwoStreamWrites()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var writeSizes = RecordWriteSizes(gate);

                var task = PostAsync(conn, "/small", new byte[777], cts.Token);
                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);
                var data = await serverCodec.ReadFrameAsync(16384, cts.Token);
                AssertFrame(headers, Http2FrameType.Headers, headers.StreamId);
                AssertFrame(data, Http2FrameType.Data, headers.StreamId);
                Assert.IsTrue(data.HasFlag(Http2FrameFlags.EndStream));

                await RespondOkAsync(serverCodec, headers.StreamId, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(task, cts.Token)).StatusCode);
                CollectionAssert.AreEqual(
                    new[] { FrameHeaderBytes + headers.Length, FrameHeaderBytes + 777 }, writeSizes);

                conn.Dispose();
            });
        }

        /// <summary>
        /// A PING ACK is queued and another request waits for the write lock while HEADERS is written: both
        /// follow the first DATA frame, because HEADERS and that frame share one lock hold.
        /// </summary>
        [Test]
        public void HeadersAndFirstDataFrame_ShareOneLockHold_NoFrameBetweenThem()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var headersHeld = gate.BlockWrite(count => count > LargestControlFrameBytes, holdUntilReleased: true);
                var upload = PostAsync(conn, "/upload", new byte[777], cts.Token);
                await WithWatchdog(headersHeld, cts.Token);

                // The client has read the server's SETTINGS and SETTINGS ACK (two empty frames).
                var pingProcessed = gate.WaitForReadStartedAfter(2 * FrameHeaderBytes + LargestControlFrameBytes);
                await serverCodec.WriteFrameAsync(BuildControlQueuePing(new byte[8]), cts.Token);
                await WithWatchdog(pingProcessed, cts.Token);
                var other = SendGetAsync(conn, "/other", cts.Token);
                Assert.IsFalse(other.IsCompleted, "the other request waits for the write lock");
                gate.Release();

                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);
                AssertFrame(headers, Http2FrameType.Headers, headers.StreamId);
                AssertFrame(await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.Data, headers.StreamId);
                AssertFrame(await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.Ping, 0);
                AssertFrame(
                    await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.Headers, headers.StreamId + 2);

                await RespondOkAsync(serverCodec, headers.StreamId, cts.Token);
                await RespondOkAsync(serverCodec, headers.StreamId + 2, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(upload, cts.Token)).StatusCode);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(other, cts.Token)).StatusCode);

                conn.Dispose();
            });
        }

        /// <summary>
        /// The peer raises MAX_FRAME_SIZE while HEADERS is written: the DATA frame of that lock hold precedes
        /// the SETTINGS ACK, so it still uses the old value (RFC 9113 Section 6.5.3, #704).
        /// </summary>
        [Test]
        public void FirstDataFrameInHeadersHold_DoesNotUseRaisedSettingBeforeItsAck()
        {
            AssertAsync.Run(async () =>
            {
                const int raisedFrameSize = 32768;
                const int bodyLength = 20000;
                // The old value, 16384, less the frame header: the frame fills one TLS record (#1704).
                const int firstLength = 16384 - FrameHeaderBytes;
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var headersHeld = gate.BlockWrite(count => count > LargestControlFrameBytes, holdUntilReleased: true);
                var upload = PostAsync(conn, "/upload", new byte[bodyLength], cts.Token);
                await WithWatchdog(headersHeld, cts.Token);

                var settings = BuildSettingsPayload(Http2SettingId.MaxFrameSize, raisedFrameSize);
                var processed = gate.WaitForReadStartedAfter(3 * FrameHeaderBytes + settings.Length);
                await serverCodec.WriteFrameAsync(BuildSettingsFrame(settings), cts.Token);
                await WithWatchdog(processed, cts.Token);
                gate.Release();

                var headers = await serverCodec.ReadFrameAsync(raisedFrameSize, cts.Token);
                AssertFrame(headers, Http2FrameType.Headers, headers.StreamId);
                var first = await serverCodec.ReadFrameAsync(raisedFrameSize, cts.Token);
                AssertFrame(first, Http2FrameType.Data, headers.StreamId);
                Assert.AreEqual(firstLength, first.Length);
                var ack = await serverCodec.ReadFrameAsync(raisedFrameSize, cts.Token);
                AssertFrame(ack, Http2FrameType.Settings, 0);
                Assert.IsTrue(ack.HasFlag(Http2FrameFlags.Ack));
                var last = await serverCodec.ReadFrameAsync(raisedFrameSize, cts.Token);
                AssertFrame(last, Http2FrameType.Data, headers.StreamId);
                Assert.AreEqual(bodyLength - firstLength, last.Length);
                Assert.IsTrue(last.HasFlag(Http2FrameFlags.EndStream));

                await RespondOkAsync(serverCodec, headers.StreamId, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(upload, cts.Token)).StatusCode);

                conn.Dispose();
            });
        }

        /// <summary>
        /// The request is cancelled while HEADERS is written: the stream is reset after HEADERS, no DATA is
        /// sent, and the write lock the request kept for its first DATA frame is released.
        /// </summary>
        [Test]
        public void RequestCancelledDuringHeadersWrite_SendsNoData_ReleasesTheLock()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var requestCts = new CancellationTokenSource();
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                int initialWindow = ReadConnectionSendWindow(conn);

                var headersHeld = gate.BlockWrite(count => count > LargestControlFrameBytes);
                var upload = PostAsync(conn, "/upload", new byte[777], requestCts.Token);
                await WithWatchdog(headersHeld, cts.Token);
                requestCts.Cancel();
                gate.Release();

                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);
                AssertFrame(headers, Http2FrameType.Headers, headers.StreamId);
                AssertFrame(
                    await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.RstStream, headers.StreamId);
                await AssertCancelledAsync(upload, cts.Token);
                Assert.AreEqual(initialWindow, ReadConnectionSendWindow(conn));

                var next = SendGetAsync(conn, "/next", cts.Token);
                AssertFrame(
                    await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.Headers, headers.StreamId + 2);
                await RespondOkAsync(serverCodec, headers.StreamId + 2, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(next, cts.Token)).StatusCode);

                conn.Dispose();
            });
        }

        /// <summary>
        /// The first DATA write of the HEADERS hold is stuck (a peer that stops reading): a cancellation still
        /// reaches the stream at once, and its RST_STREAM follows the finished frame.
        /// </summary>
        [Test]
        public void RequestCancelledDuringFirstDataWrite_StreamCancelledBeforeTheWriteEnds()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var requestCts = new CancellationTokenSource();
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var dataHeld = gate.BlockWrite(count => count == FrameHeaderBytes + 777, holdUntilReleased: true);
                var upload = PostAsync(conn, "/upload", new byte[777], requestCts.Token);
                await WithWatchdog(dataHeld, cts.Token);
                Assert.AreEqual(1, GetActiveStreams(conn).Count);

                requestCts.Cancel(); // runs the cancellation callback
                Assert.AreEqual(0, GetActiveStreams(conn).Count, "the stream was not cancelled while its write is held");
                gate.Release();

                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);
                AssertFrame(headers, Http2FrameType.Headers, headers.StreamId);
                AssertFrame(await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.Data, headers.StreamId);
                AssertFrame(
                    await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.RstStream, headers.StreamId);
                await AssertCancelledAsync(upload, cts.Token);

                conn.Dispose();
            });
        }

        /// <summary>
        /// No send window at HEADERS: the request must not wait for a WINDOW_UPDATE inside the lock hold it
        /// started with HEADERS (RFC 9113 Section 6.9.1), or no other request could send.
        /// </summary>
        [Test]
        public void NoSendWindowAtHeaders_ReleasesTheLockBeforeWaiting()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, 0), cts.Token);

                var upload = PostAsync(conn, "/upload", new byte[777], cts.Token);
                var headers = await serverCodec.ReadFrameAsync(16384, cts.Token);
                AssertFrame(headers, Http2FrameType.Headers, headers.StreamId);

                var other = SendGetAsync(conn, "/other", cts.Token);
                AssertFrame(
                    await serverCodec.ReadFrameAsync(16384, cts.Token), Http2FrameType.Headers, headers.StreamId + 2);
                await RespondOkAsync(serverCodec, headers.StreamId + 2, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(other, cts.Token)).StatusCode);

                await serverCodec.WriteFrameAsync(BuildWindowUpdateFrame(headers.StreamId, 777), cts.Token);
                var data = await serverCodec.ReadFrameAsync(16384, cts.Token);
                AssertFrame(data, Http2FrameType.Data, headers.StreamId);
                Assert.AreEqual(777, data.Length);
                await RespondOkAsync(serverCodec, headers.StreamId, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(upload, cts.Token)).StatusCode);

                conn.Dispose();
            });
        }

        private static Task<UHttpResponse> PostAsync(
            Http2Connection conn, string path, byte[] body, CancellationToken ct)
        {
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com" + path)).WithBody(body);
            return conn.SendRequestAsync(request, new RequestContext(request), ct).AsTask();
        }

        /// <summary>Records the size of every stream write from now on, in write order.</summary>
        private static List<int> RecordWriteSizes(GatedWriteStream gate)
        {
            var sizes = new List<int>();
            _ = gate.BlockWrite(count =>
            {
                sizes.Add(count);
                return false;
            });
            return sizes;
        }

        private static (List<int> WriteSizes, byte[] Wire, byte[] Payload) WriteFrameRecordingSizes(
            Http2FrameType type, int payloadLength)
        {
            var inner = new MemoryStream();
            var gate = new GatedWriteStream(inner);
            var sizes = RecordWriteSizes(gate);
            var payload = new byte[payloadLength];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i * 31 + i / 256);

            AssertAsync.Run(() => new Http2FrameCodec(gate).WriteFrameAsync(
                type, Http2FrameFlags.EndStream, 0x01020304, payload, CancellationToken.None));
            return (sizes, inner.ToArray(), payload);
        }

        private static void AssertFrameBytes(byte[] wire, Http2FrameType type, byte[] payload)
        {
            var header = new byte[]
            {
                (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length,
                (byte)type, (byte)Http2FrameFlags.EndStream, 1, 2, 3, 4
            };
            CollectionAssert.AreEqual(header, wire.Take(FrameHeaderBytes).ToArray());
            CollectionAssert.AreEqual(payload, wire.Skip(FrameHeaderBytes).ToArray());
        }

        private static void AssertFrame(Http2Frame frame, Http2FrameType type, int streamId)
        {
            Assert.AreEqual(type, frame.Type);
            Assert.AreEqual(streamId, frame.StreamId);
        }
    }
}
