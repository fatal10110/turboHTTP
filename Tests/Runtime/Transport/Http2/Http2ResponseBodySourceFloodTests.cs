using System;
using System.Buffers;
using System.IO;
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
    /// #723, RFC 9113 Section 10.5: receive buffering counts payload bytes, so a peer that sends 1-byte
    /// DATA frames to a reader that is not consuming must not pin one pooled array and one queue slot per
    /// byte. Small payloads are coalesced into a staged chunk, and more than
    /// <see cref="Http2ResponseBodySource.MaxUnconsumedTinyDataFrames"/> unread tiny frames reset the
    /// stream with ENHANCE_YOUR_CALM.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void TinyDataFlood_UnreadBody_CoalescesIntoAtMostTwoPooledArrays()
        {
            AssertAsync.Run(async () =>
            {
                const int frames = Http2ResponseBodySource.MaxUnconsumedTinyDataFrames;
                var (request, connection, source) = CreateFloodSource(frames);
                try
                {
                    var payload = new byte[1];
                    var before = ByteArrayPool.GetDiagnostics();
                    for (var i = 0; i < frames; i++)
                    {
                        payload[0] = (byte)i;
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(payload, 0, 1, flowControlledLength: 1),
                            "frame " + i);
                    }

                    var rented = ByteArrayPool.GetDiagnostics().RentCount - before.RentCount;
                    // Stated bound: the first frame is published to the empty queue, the rest share one
                    // staged CoalescedChunkBytes chunk: 1 + ceil((N - 1) / CoalescedChunkBytes) arrays.
                    Assert.LessOrEqual(rented, 2, "pooled arrays rented for " + frames + " one-byte frames");
                    Assert.AreEqual(frames, source.BufferedBytes);

                    source.Complete();

                    var buffer = new byte[frames * 2];
                    var total = 0;
                    var chunks = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(total), CancellationToken.None)) > 0)
                    {
                        total += read;
                        chunks++;
                    }

                    // One read returns at most one chunk: the queue held at most two slots.
                    Assert.LessOrEqual(chunks, 2, "queue slots for " + frames + " one-byte frames");
                    Assert.AreEqual(frames, total);
                    for (var i = 0; i < frames; i++)
                        Assert.AreEqual((byte)i, buffer[i], "byte " + i);
                    Assert.AreEqual(0, source.BufferedBytes);
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void TinyDataFlood_PastTheLimit_ReturnsTooManySmallFrames()
        {
            AssertAsync.Run(async () =>
            {
                const int frames = Http2ResponseBodySource.MaxUnconsumedTinyDataFrames;
                var (request, connection, source) = CreateFloodSource(frames + 1);
                try
                {
                    var payload = new byte[1];
                    for (var i = 0; i < frames; i++)
                    {
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(payload, 0, 1, flowControlledLength: 1));
                    }

                    Assert.AreEqual(
                        Http2ResponseBodyEnqueueResult.TooManySmallFrames,
                        source.TryEnqueueData(payload, 0, 1, flowControlledLength: 1));
                    Assert.AreEqual(frames, source.BufferedBytes, "the rejected frame is not buffered");
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void TinyDataFrames_ReaderKeepsUp_NeverReachTheLimit()
        {
            AssertAsync.Run(async () =>
            {
                const int frames = Http2ResponseBodySource.MaxUnconsumedTinyDataFrames * 3;
                var (request, connection, source) = CreateFloodSource(frames);
                try
                {
                    var payload = new byte[1];
                    var buffer = new byte[16];
                    for (var i = 0; i < frames; i++)
                    {
                        payload[0] = (byte)i;
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(payload, 0, 1, flowControlledLength: 1),
                            "frame " + i);
                        Assert.AreEqual(1, await source.ReadAsync(buffer, CancellationToken.None));
                        Assert.AreEqual((byte)i, buffer[0]);
                    }

                    Assert.AreEqual(0, source.BufferedBytes);
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void MixedDataSizes_CoalescingKeepsOrderAndByteAccounting()
        {
            AssertAsync.Run(async () =>
            {
                // 1 is published, 1 + 2000 share a staged chunk, 5000 flushes it and is its own chunk,
                // 3 + 1 share a new staged chunk that the end of the stream publishes.
                var sizes = new[] { 1, 1, 2000, 5000, 3, 1 };
                var expected = BuildFloodPayload(sizes, out var totalBytes);
                var (request, connection, source) = CreateFloodSource(totalBytes);
                try
                {
                    var offset = 0;
                    foreach (var size in sizes)
                    {
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(expected, offset, size, flowControlledLength: size + 10));
                        offset += size;
                    }

                    Assert.AreEqual(totalBytes, source.BufferedBytes);
                    source.Complete();

                    var buffer = new byte[totalBytes + 16];
                    var total = 0;
                    var chunks = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(total), CancellationToken.None)) > 0)
                    {
                        total += read;
                        chunks++;
                    }

                    Assert.AreEqual(totalBytes, total);
                    CollectionAssert.AreEqual(expected, new ArraySegment<byte>(buffer, 0, total));
                    Assert.AreEqual(4, chunks, "1 | 1+2000 | 5000 | 3+1");
                    Assert.AreEqual(0, source.BufferedBytes);
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void CoalescedChunks_Detach_KeepOrderAndReleaseAccounting()
        {
            var sizes = new[] { 2, 3, 4, 5 };
            var expected = BuildFloodPayload(sizes, out var totalBytes);
            var (request, connection, source) = CreateFloodSource(totalBytes);
            try
            {
                var offset = 0;
                foreach (var size in sizes)
                {
                    Assert.AreEqual(
                        Http2ResponseBodyEnqueueResult.Accepted,
                        source.TryEnqueueData(expected, offset, size, flowControlledLength: size));
                    offset += size;
                }

                source.Complete();
                Assert.IsTrue(source.TryDetachBufferedBody(out var body));
                CollectionAssert.AreEqual(expected, body.Sequence.ToArray());
                Assert.AreEqual(0, source.BufferedBytes);
                body.DisposeOwnedResources();
            }
            finally
            {
                request.Dispose();
                connection.Dispose();
            }
        }

        [Test]
        public void StagedChunk_AbortedBody_ReturnsEveryPooledArray()
        {
            AssertAsync.Run(async () =>
            {
                var (request, connection, source) = CreateFloodSource(64);
                try
                {
                    var payload = new byte[1];
                    var before = ByteArrayPool.GetDiagnostics();
                    // The first frame is queued, the others are staged and never published.
                    for (var i = 0; i < 10; i++)
                    {
                        Assert.AreEqual(
                            Http2ResponseBodyEnqueueResult.Accepted,
                            source.TryEnqueueData(payload, 0, 1, flowControlledLength: 1));
                    }

                    Assert.AreEqual(2, ByteArrayPool.GetDiagnostics().RentCount - before.RentCount);

                    await source.DisposeAsync();

                    var after = ByteArrayPool.GetDiagnostics();
                    Assert.AreEqual(
                        after.RentCount - before.RentCount,
                        after.ReturnCount - before.ReturnCount,
                        "the staged chunk is returned with the queued one");
                    Assert.AreEqual(0, source.BufferedBytes);
                    Assert.AreEqual(
                        Http2ResponseBodyEnqueueResult.Aborted,
                        source.TryEnqueueData(payload, 0, 1, flowControlledLength: 1));
                }
                finally
                {
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void TinyDataFlood_UnreadStream_IsResetWithEnhanceYourCalm()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/tiny-flood"));
                var context = new RequestContext(request);
                var responseTask = conn.SendStreamingRequestAsync(request, context, cts.Token).AsTask();

                var requestHeaders = await serverCodec.ReadFrameAsync(16384, cts.Token);
                int streamId = requestHeaders.StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                await using var response = await responseTask;

                // The body is never read: one frame past the bound resets the stream.
                var payload = new byte[] { (byte)'x' };
                for (var i = 0; i <= Http2ResponseBodySource.MaxUnconsumedTinyDataFrames; i++)
                {
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Data,
                        Flags = Http2FrameFlags.None,
                        StreamId = streamId,
                        Payload = payload,
                        Length = 1
                    }, cts.Token);
                }

                // RFC 9113 Section 10.5: a stream error of type ENHANCE_YOUR_CALM, not a connection error.
                var reset = await ReadMatchingFrameAsync(
                    serverCodec,
                    f => f.Type == Http2FrameType.RstStream || f.Type == Http2FrameType.GoAway,
                    10000);
                Assert.AreEqual(Http2FrameType.RstStream, reset.Type);
                Assert.AreEqual(streamId, reset.StreamId);
                Assert.AreEqual((uint)Http2ErrorCode.EnhanceYourCalm, ReadErrorCode(reset));

                var error = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    var buffer = new byte[4096];
                    while (await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token) > 0)
                    {
                    }
                });
                Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type);
                StringAssert.Contains("ENHANCE_YOUR_CALM", error.HttpError.Message);

                conn.Dispose();
            });
        }

        [Test]
        public void StagedChunk_OpenStream_ReaderTakesItWithoutComplete()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (request, connection, source) = CreateFloodSource(2);
                try
                {
                    var before = ByteArrayPool.GetDiagnostics();
                    // A is published to the empty queue; B arrives while A is still queued and is staged.
                    Assert.AreEqual(Http2ResponseBodyEnqueueResult.Accepted,
                        source.TryEnqueueData(new byte[] { (byte)'A' }, 0, 1, flowControlledLength: 1));
                    Assert.AreEqual(Http2ResponseBodyEnqueueResult.Accepted,
                        source.TryEnqueueData(new byte[] { (byte)'B' }, 0, 1, flowControlledLength: 1));
                    Assert.AreEqual(2, ByteArrayPool.GetDiagnostics().RentCount - before.RentCount,
                        "A published, B staged in its own coalescing buffer");

                    // No Complete(): the staged chunk must still reach the reader while the stream is open.
                    var buffer = new byte[8];
                    Assert.AreEqual(1, await source.ReadAsync(buffer.AsMemory(0, 1), cts.Token));
                    Assert.AreEqual((byte)'A', buffer[0]);
                    Assert.AreEqual(1, await source.ReadAsync(buffer.AsMemory(1, 1), cts.Token));
                    Assert.AreEqual((byte)'B', buffer[1]);
                    Assert.AreEqual(0, source.BufferedBytes);
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void StagedChunk_ReaderWaitingOnEmptyQueue_SecondReadReturnsStagedPayload()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (request, connection, source) = CreateFloodSource(2);
                try
                {
                    var buffer = new byte[8];
                    // The reader waits first; A is handed to it while A may still count as queued, so B
                    // can be staged. Either way the second read must return B without Complete().
                    var first = source.ReadAsync(buffer.AsMemory(0, 1), cts.Token).AsTask();
                    Assert.IsFalse(first.IsCompleted, "the reader waits on an empty queue");

                    Assert.AreEqual(Http2ResponseBodyEnqueueResult.Accepted,
                        source.TryEnqueueData(new byte[] { (byte)'A' }, 0, 1, flowControlledLength: 1));
                    Assert.AreEqual(Http2ResponseBodyEnqueueResult.Accepted,
                        source.TryEnqueueData(new byte[] { (byte)'B' }, 0, 1, flowControlledLength: 1));

                    Assert.AreEqual(1, await first);
                    Assert.AreEqual((byte)'A', buffer[0]);
                    Assert.AreEqual(1, await source.ReadAsync(buffer.AsMemory(1, 1), cts.Token));
                    Assert.AreEqual((byte)'B', buffer[1]);
                    Assert.AreEqual(0, source.BufferedBytes);
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void EmptyDataFrames_PastTheLimit_ReturnTooManySmallFrames()
        {
            AssertAsync.Run(async () =>
            {
                var (request, connection, source) = CreateFloodSource(1);
                try
                {
                    for (var i = 0; i < Http2ResponseBodySource.MaxUnconsumedTinyDataFrames; i++)
                        Assert.AreEqual(Http2ResponseBodyEnqueueResult.Accepted, source.OnEmptyDataFrame(), "frame " + i);

                    Assert.AreEqual(Http2ResponseBodyEnqueueResult.TooManySmallFrames, source.OnEmptyDataFrame());
                }
                finally
                {
                    await source.DisposeAsync();
                    request.Dispose();
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void EmptyDataFlood_UnreadStream_IsResetWithEnhanceYourCalm()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/empty-flood"));
                var context = new RequestContext(request);
                var responseTask = conn.SendStreamingRequestAsync(request, context, cts.Token).AsTask();

                var requestHeaders = await serverCodec.ReadFrameAsync(16384, cts.Token);
                int streamId = requestHeaders.StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                await using var response = await responseTask;

                // CVE-2019-9518: empty DATA frames without END_STREAM, alternating unpadded and padded
                // (Pad Length 0, so one flow-controlled byte and no payload). One past the bound resets.
                var empty = Array.Empty<byte>();
                var padOnly = new byte[] { 0 };
                for (var i = 0; i <= Http2ResponseBodySource.MaxUnconsumedTinyDataFrames; i++)
                {
                    var padded = (i & 1) == 1;
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Data,
                        Flags = padded ? Http2FrameFlags.Padded : Http2FrameFlags.None,
                        StreamId = streamId,
                        Payload = padded ? padOnly : empty,
                        Length = padded ? 1 : 0
                    }, cts.Token);
                }

                var reset = await ReadMatchingFrameAsync(
                    serverCodec,
                    f => f.Type == Http2FrameType.RstStream || f.Type == Http2FrameType.GoAway,
                    10000);
                Assert.AreEqual(Http2FrameType.RstStream, reset.Type);
                Assert.AreEqual(streamId, reset.StreamId);
                Assert.AreEqual((uint)Http2ErrorCode.EnhanceYourCalm, ReadErrorCode(reset));

                var error = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    var buffer = new byte[64];
                    while (await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token) > 0)
                    {
                        // Drain until the reset surfaces.
                    }
                });
                Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type);
                StringAssert.Contains("ENHANCE_YOUR_CALM", error.HttpError.Message);

                conn.Dispose();
            });
        }

        private static (UHttpRequest request, Http2Connection connection, Http2ResponseBodySource source)
            CreateFloodSource(long length)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://flood.local/h2"));
            var connection = new Http2Connection(
                Stream.Null, "flood.local", 443, new Http2Options(), new StreamingOptions());
            var stream = new Http2Stream();
            stream.Initialize(1, request, NoOpHttpHandler.Instance, new RequestContext(request), 65535, 65535, connection);
            return (request, connection, new Http2ResponseBodySource(connection, stream, length, completed: false));
        }

        private static byte[] BuildFloodPayload(int[] sizes, out int totalBytes)
        {
            totalBytes = 0;
            foreach (var size in sizes)
                totalBytes += size;

            var payload = new byte[totalBytes];
            for (var i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i * 7 + 1);
            return payload;
        }
    }
}
