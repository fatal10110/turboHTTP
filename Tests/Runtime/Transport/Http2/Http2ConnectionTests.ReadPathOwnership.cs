using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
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
    /// #724: the frame's pooled payload buffer goes from the codec's lease to the body source to the reader or
    /// the detached body without a copy, and is returned exactly once whoever ends up owning it.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [TestCase(16384, 0)]
        [TestCase(12000, 200)]
        [TestCase(2000, 0)]
        [TestCase(300, 0)]
        public void ReadPath_DataPayload_IsHandedOverWithoutCopy(int frameLength, int padLength)
        {
            AssertAsync.Run(async () =>
            {
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                var (request, connection, source) = CreateFloodSource(frameLength);
                try
                {
                    var codec = new Http2FrameCodec(
                        new MemoryStream(DataFrameBytes(frameLength, padLength)), Http2FrameCodec.ConnectionReadBufferBytes);
                    int offset = padLength > 0 ? 1 : 0;
                    int dataLength = frameLength - offset - padLength;
                    byte[] payload;
                    using (var lease = await codec.ReadFrameLeaseAsync(16384, CancellationToken.None))
                    {
                        payload = lease.Frame.Payload;
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(payload, offset, dataLength, frameLength, lease));
                    }

                    source.Complete();
                    Assert.IsTrue(source.TryDetachBufferedBody(out var body));
                    Assert.IsTrue(MemoryMarshal.TryGetArray(body.Sequence.First, out var segment));
                    Assert.AreSame(payload, segment.Array, "the body holds the frame's own buffer");
                    Assert.AreEqual(offset, segment.Offset);
                    Assert.AreEqual(dataLength, segment.Count);
                    AssertPattern(body.Sequence.ToArray(), offset);

                    body.Dispose();
                    body.Dispose();
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }

                AssertActiveBuffers(activeBefore);
            });
        }

        [Test]
        public void ReadPath_PaddedFrames_ReaderAndMultiChunkDetachSeeOnlyTheData([Values] bool detach)
        {
            AssertAsync.Run(async () =>
            {
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                var (request, connection, source) = CreateFloodSource(3 * 4096);
                try
                {
                    var expected = new List<byte>();
                    for (int i = 0; i < 3; i++)
                    {
                        var codec = new Http2FrameCodec(new MemoryStream(DataFrameBytes(4096, padLength: 10 * (i + 1))));
                        using var lease = await codec.ReadFrameLeaseAsync(16384, CancellationToken.None);
                        int dataLength = 4096 - 1 - (10 * (i + 1));
                        expected.AddRange(new ArraySegment<byte>(lease.Frame.Payload, 1, dataLength));
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(lease.Frame.Payload, 1, dataLength, 4096, lease));
                    }

                    source.Complete();
                    if (detach)
                    {
                        Assert.IsTrue(source.TryDetachBufferedBody(out var body));
                        CollectionAssert.AreEqual(expected, body.Sequence.ToArray());
                        body.Dispose();
                    }
                    else
                    {
                        // A read size that ends inside every chunk.
                        var received = new List<byte>();
                        var buffer = new byte[1000];
                        int read;
                        while ((read = await source.ReadAsync(buffer, CancellationToken.None)) > 0)
                            received.AddRange(new ArraySegment<byte>(buffer, 0, read));
                        CollectionAssert.AreEqual(expected, received);
                    }
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }

                AssertActiveBuffers(activeBefore);
            });
        }

        // The 257-byte frame's buffer is 512 bytes, the full-size one's 32768 (it has room for the next header).
        [TestCase(257, 255, 16)]
        [TestCase(16384, 200, 16384)]
        public void ReadPath_PayloadMuchSmallerThanItsBuffer_IsCopiedSoPaddingPinsNoMemory(
            int frameLength, int padLength, int largestArray)
        {
            AssertAsync.Run(async () =>
            {
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                int dataLength = frameLength - 1 - padLength;
                var (request, connection, source) = CreateFloodSource(dataLength);
                try
                {
                    var codec = new Http2FrameCodec(
                        new MemoryStream(DataFrameBytes(frameLength, padLength)), Http2FrameCodec.ConnectionReadBufferBytes);
                    using (var lease = await codec.ReadFrameLeaseAsync(16384, CancellationToken.None))
                    {
                        var payload = lease.Frame.Payload;
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(payload, 1, dataLength, frameLength, lease));
                        Assert.AreSame(payload, lease.Frame.Payload, "the lease keeps the large buffer and returns it");
                    }

                    source.Complete();
                    Assert.IsTrue(source.TryDetachBufferedBody(out var body));
                    Assert.IsTrue(MemoryMarshal.TryGetArray(body.Sequence.First, out var segment));
                    Assert.LessOrEqual(segment.Array.Length, largestArray);
                    AssertPattern(body.Sequence.ToArray(), payloadOffset: 1);
                    body.Dispose();
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }

                AssertActiveBuffers(activeBefore);
            });
        }

        public enum PayloadEnd
        {
            Consumed,
            AbortedWhileQueued,
            AbortedBefore,
            CompletedBefore,
            BufferFull
        }

        [Test]
        public void ReadPath_TransferredPayload_IsReturnedExactlyOnce([Values] PayloadEnd end)
        {
            AssertAsync.Run(async () =>
            {
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                var (request, connection, source) = CreateFloodSource(16384);
                try
                {
                    if (end == PayloadEnd.AbortedBefore)
                        source.Abort();
                    else if (end == PayloadEnd.CompletedBefore)
                        source.Complete();
                    int frames = end == PayloadEnd.BufferFull ? source.BufferCapacity / 16384 + 1 : 1;
                    var result = Http2ResponseBodyEnqueueResult.Accepted;
                    for (int i = 0; i < frames; i++)
                    {
                        var codec = new Http2FrameCodec(new MemoryStream(DataFrameBytes(16384, 0)));
                        using var lease = await codec.ReadFrameLeaseAsync(16384, CancellationToken.None);
                        result = source.TryEnqueueData(lease.Frame.Payload, 0, 16384, 16384, lease);
                    }

                    switch (end)
                    {
                        case PayloadEnd.Consumed:
                            Assert.AreEqual(16384, await source.ReadAsync(new byte[16384], CancellationToken.None));
                            break;
                        case PayloadEnd.AbortedWhileQueued:
                            Assert.AreEqual(Http2ResponseBodyEnqueueResult.Accepted, result);
                            source.Abort();
                            break;
                        case PayloadEnd.AbortedBefore:
                            Assert.AreEqual(Http2ResponseBodyEnqueueResult.Aborted, result);
                            break;
                        default:
                            Assert.AreEqual(Http2ResponseBodyEnqueueResult.BufferFull, result);
                            break;
                    }
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }

                AssertActiveBuffers(activeBefore);
            });
        }

        [Test]
        public void ReadPath_StreamEndsInsideAPayload_ReleaseReadBufferReturnsItOnce()
        {
            AssertAsync.Run(async () =>
            {
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                var codec = new Http2FrameCodec(
                    new MemoryStream(DataFrameBytes(16384, 0), 0, 9000), Http2FrameCodec.ConnectionReadBufferBytes);
                Assert.IsFalse(codec.TryReadFrame(16384, out _));
                codec.CompleteRead(await codec.ReadMoreAsync(CancellationToken.None));
                Assert.IsFalse(codec.TryReadFrame(16384, out _));
                codec.CompleteRead(await codec.ReadMoreAsync(CancellationToken.None));
                Assert.IsFalse(codec.TryReadFrame(16384, out _));
                Assert.AreEqual(activeBefore + 1, ByteArrayPool.GetDiagnostics().ActiveCount, "the partial payload");
                int end = await codec.ReadMoreAsync(CancellationToken.None);
                Assert.Throws<IOException>(() => codec.CompleteRead(end));

                codec.ReleaseReadBuffer();
                codec.ReleaseReadBuffer();
                AssertActiveBuffers(activeBefore);
            });
        }

        // The connection ends with unread bodies queued and the read loop inside a payload; the fixture's
        // [TearDown] checks for lost buffers, this test also for a buffer returned twice.
        [Test]
        public void ReadPath_ConnectionDisposedInsideAPayloadWithUnreadBodies_ReturnsEveryBufferOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var before = ByteArrayPool.GetDiagnostics();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/partial"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int streamId = (await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                var response = await WithWatchdogResult(responseTask, cts.Token);

                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, 16384), cts.Token);
                Assert.AreEqual(10, await response.Body.ReadAsync(new byte[10], 0, 10, cts.Token));
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, 16384), cts.Token);
                var partial = DataFrameBytes(16384, 0);
                partial[8] = (byte)streamId;
                await serverStream.WriteAsync(partial, 0, 9000, cts.Token);
                var codec = typeof(Http2Connection).GetField("_codec", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(conn);
                var pending = typeof(Http2FrameCodec).GetField("_pendingPayloadRead", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsTrue(
                    SpinWait.SpinUntil(() => (int)pending.GetValue(codec) == 9000 - 9, 5000),
                    "the read loop is inside the third payload");

                conn.Dispose();
                await response.DisposeAsync();

                // The read loop ends on its own after Dispose.
                Assert.IsTrue(
                    SpinWait.SpinUntil(() => ByteArrayPool.GetDiagnostics().ActiveCount <= before.ActiveCount, 5000),
                    "a buffer was not returned");
                AssertActiveBuffers(before.ActiveCount);
            });
        }

        private static void AssertActiveBuffers(long expected) =>
            Assert.AreEqual(expected, ByteArrayPool.GetDiagnostics().ActiveCount, "outstanding pooled buffers (fewer: returned twice)");

        private static byte[] DataFrameBytes(int frameLength, int padLength)
        {
            var bytes = new byte[9 + frameLength];
            bytes[0] = (byte)(frameLength >> 16);
            bytes[1] = (byte)(frameLength >> 8);
            bytes[2] = (byte)frameLength;
            bytes[4] = (byte)(padLength > 0 ? Http2FrameFlags.Padded : Http2FrameFlags.None);
            bytes[8] = 1;
            for (int i = 0; i < frameLength; i++)
                bytes[9 + i] = (byte)(i * 13);
            if (padLength > 0)
                bytes[9] = (byte)padLength;
            return bytes;
        }

        private static void AssertPattern(byte[] data, int payloadOffset)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] != (byte)((payloadOffset + i) * 13))
                    Assert.Fail("payload byte " + i + " differs");
            }
        }
    }
}
