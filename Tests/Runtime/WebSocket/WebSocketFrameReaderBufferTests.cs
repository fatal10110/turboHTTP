using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1147: the frame reader takes headers and small payloads from one pooled receive buffer, so frames that arrive in
    /// one segment cost one stream read, reads large payloads straight into the payload buffer, and returns the receive
    /// buffer once however the connection ends.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketFrameReaderBufferTests
    {
        private const int ReceiveBufferSize = 16 * 1024;
        private static readonly Uri TestUri = new Uri("ws://localhost/receive-buffer");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [Test]
        public void SmallFramesInOneSegment_CostOneStreamRead()
        {
            AssertAsync.Run(async () =>
            {
                // Empty, 7-bit and 16-bit lengths: 1, 2 and 3 reads each before the receive buffer.
                var payloads = Enumerable.Range(0, 60).Select(i => Pattern(i % 3 == 0 ? 0 : i % 3 == 1 ? 20 : 200, i)).ToArray();
                var stream = new FrameIoRecordingStream(Concat(payloads.Select(p => Frame(p)).ToArray()));
                using var reader = new WebSocketFrameReader();

                foreach (var payload in payloads)
                    await AssertNextFrameAsync(reader, stream, payload);

                Assert.AreEqual(1, stream.ReadRequests.Count, "stream reads for 60 small frames in one segment");
                Assert.IsNull(await reader.ReadAsync(stream, false, CancellationToken.None), "EOF between frames is clean");
            });
        }

        [Test]
        public void SmallFramesAcrossSegments_CostOneReadPerSegment()
        {
            AssertAsync.Run(async () =>
            {
                var payloads = Enumerable.Range(0, 30).Select(i => Pattern(200, i)).ToArray();
                var wire = Concat(payloads.Select(p => Frame(p)).ToArray());

                // Frames are 204 bytes. The cuts fall inside a base header, an extended length and a payload.
                int[] cuts = { 204 * 5 + 1, 204 * 11 + 3, 204 * 20 + 100 };
                var stream = new FrameIoRecordingStream(
                    Slice(wire, 0, cuts[0]),
                    Slice(wire, cuts[0], cuts[1]),
                    Slice(wire, cuts[1], cuts[2]),
                    Slice(wire, cuts[2], wire.Length));
                using var reader = new WebSocketFrameReader();

                foreach (var payload in payloads)
                    await AssertNextFrameAsync(reader, stream, payload);

                Assert.AreEqual(4, stream.ReadRequests.Count, "stream reads for 30 small frames in 4 segments");
            });
        }

        [Test]
        public void LargePayload_IsReadStraightIntoThePayloadBuffer()
        {
            AssertAsync.Run(async () =>
            {
                var large = Pattern(100000, 3);
                var small = Pattern(50, 4);
                var stream = new FrameIoRecordingStream(Concat(Frame(large), Frame(small)));
                using var reader = new WebSocketFrameReader();

                await AssertNextFrameAsync(reader, stream, large);
                await AssertNextFrameAsync(reader, stream, small);

                // The first read fills the receive buffer (10 header bytes); one read takes all the rest.
                int missing = 10 + large.Length - ReceiveBufferSize;
                CollectionAssert.AreEqual(new[] { ReceiveBufferSize, missing, ReceiveBufferSize }, stream.ReadRequests);
            });
        }

        [Test]
        public void EndOfStreamInsideAFrame_StillFails([Values(1, 3, 100)] int length)
        {
            var stream = new FrameIoRecordingStream(Slice(Frame(Pattern(200, 1)), 0, length));
            using var reader = new WebSocketFrameReader();

            AssertAsync.ThrowsAsync<IOException>(() => reader.ReadAsync(stream, false, CancellationToken.None).AsTask());
        }

        // #1131: each frame had its own reads before the buffer. A consumer that drains buffered frames slowly must not
        // make the peer look silent to the keep-alive.
        [Test]
        public void BufferedFrame_CountsAsPeerLivenessWhenItIsTaken()
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(20, 1);
                var stream = new FrameIoRecordingStream(Concat(Frame(payload), Frame(payload)));
                using var reader = new WebSocketFrameReader();
                await AssertNextFrameAsync(reader, stream, payload);

                long firstFrame = reader.LastBytesReceivedTimestamp;
                SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() > firstFrame);
                await AssertNextFrameAsync(reader, stream, payload);

                Assert.Greater(reader.LastBytesReceivedTimestamp, firstFrame);
            });
        }

        public enum ReaderEnd
        {
            Eof,
            ReadFailure,
            Canceled,
            ProtocolError
        }

        [Test]
        public void Dispose_ReturnsTheReceiveBufferOnce([Values] ReaderEnd end)
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(20, 1);
                using var cts = new CancellationTokenSource();
                var stream = end == ReaderEnd.ProtocolError
                    ? new FrameIoRecordingStream(Concat(Frame(payload), new byte[] { 0x83, 0x00 }))
                    : new FrameIoRecordingStream(Frame(payload));
                if (end == ReaderEnd.ReadFailure)
                    stream.ReadFailure = new IOException("reset");

                var before = ByteArrayPool.GetDiagnostics();
                var reader = new WebSocketFrameReader();
                await AssertNextFrameAsync(reader, stream, payload);
                if (end == ReaderEnd.Canceled)
                    cts.Cancel();

                Exception failure = null;
                try
                {
                    Assert.IsNull(await reader.ReadAsync(stream, false, cts.Token));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.AreEqual(end != ReaderEnd.Eof, failure != null, "unexpected outcome: " + failure);
                reader.Dispose();
                reader.Dispose();

                var after = ByteArrayPool.GetDiagnostics();
                Assert.AreEqual(2, after.RentCount - before.RentCount, "one receive buffer and one payload");
                Assert.AreEqual(2, after.ReturnCount - before.ReturnCount);
                AssertAsync.ThrowsAsync<ObjectDisposedException>(
                    () => reader.ReadAsync(stream, false, CancellationToken.None).AsTask());
            });
        }

        public enum ConnectionEnd
        {
            Close,
            Abort,
            DisposeAsync,
            PeerEof
        }

        [Test]
        public void ConnectionEnd_ReturnsTheReceiveBuffer([Values] ConnectionEnd end)
        {
            AssertAsync.Run(async () =>
            {
                long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(
                        TestUri, peer, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None);

                    // The loop has rented its buffer once a message arrived; its next read is then pending.
                    await peer.SendTextAsync("hello");
                    using (var timeout = new CancellationTokenSource(Guard))
                    using (await connection.ReceiveAsync(timeout.Token))
                    {
                    }

                    switch (end)
                    {
                        case ConnectionEnd.Close:
                            await connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);
                            break;
                        case ConnectionEnd.Abort:
                            connection.Abort();
                            break;
                        case ConnectionEnd.DisposeAsync:
                            await connection.DisposeAsync();
                            break;
                        default:
                            peer.CloseTransport();
                            break;
                    }

                    Assert.IsTrue(
                        SpinWait.SpinUntil(() => connection.State == WebSocketState.Closed, Guard), "not closed");
                }
                finally
                {
                    if (end != ConnectionEnd.PeerEof)
                        peer.Dispose();
                }

                try
                {
                    Assert.IsTrue(
                        SpinWait.SpinUntil(() => ByteArrayPool.GetDiagnostics().ActiveCount <= baseline, Guard),
                        "pooled arrays outstanding: " + (ByteArrayPool.GetDiagnostics().ActiveCount - baseline));
                }
                finally
                {
                    connection.Dispose();
                    peer.Dispose();
                }
            });
        }

        // The read that ends the 101 also carries one frame and the head of the next: those bytes come first, and the
        // frame they start continues with the bytes that arrive later.
        [Test]
        public void BytesReadWithTheHandshake_ComeBeforeLaterReads()
        {
            AssertAsync.Run(async () =>
            {
                var payloads = new[] { Pattern(20, 1), Pattern(300, 2), Pattern(20, 3) };
                var wire = Concat(Frame(payloads[0]), Frame(payloads[1]), Frame(payloads[2]));
                const int behind101 = 22 + 3; // frame 1 and three of the four header bytes of frame 2

                HandshakeTailStream clientStream = null;
                using var peer = new InMemoryWebSocketPeer(
                    inner => clientStream = new HandshakeTailStream(inner, Slice(wire, 0, behind101)));
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(
                        TestUri, peer, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None);
                    Assert.IsTrue(clientStream.TailDelivered, "test premise: the tail arrived with the 101");
                    await peer.SendRawAsync(Slice(wire, behind101, wire.Length));

                    using var timeout = new CancellationTokenSource(Guard);
                    foreach (var payload in payloads)
                    {
                        using var message = await connection.ReceiveAsync(timeout.Token);
                        CollectionAssert.AreEqual(payload, message.Data.ToArray());
                    }
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            });
        }

        private static async Task AssertNextFrameAsync(WebSocketFrameReader reader, Stream stream, byte[] expected)
        {
            using var lease = await reader.ReadAsync(stream, false, CancellationToken.None);
            Assert.IsNotNull(lease);
            Assert.AreEqual(WebSocketOpcode.Binary, lease.Frame.Opcode);
            CollectionAssert.AreEqual(expected, lease.Frame.Payload.ToArray());
        }

        /// <summary>One final, unmasked binary server frame (RFC 6455 section 5.2).</summary>
        private static byte[] Frame(byte[] payload)
        {
            byte[] header;
            if (payload.Length <= 125)
            {
                header = new byte[] { 0x82, (byte)payload.Length };
            }
            else if (payload.Length <= 0xFFFF)
            {
                header = new byte[] { 0x82, 126, (byte)(payload.Length >> 8), (byte)payload.Length };
            }
            else
            {
                header = new byte[]
                {
                    0x82, 127, 0, 0, 0, 0,
                    (byte)(payload.Length >> 24), (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length
                };
            }

            return Concat(header, payload);
        }

        private static byte[] Pattern(int length, int seed)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(i * 31 + seed);

            return bytes;
        }

        private static byte[] Slice(byte[] bytes, int start, int end)
        {
            var slice = new byte[end - start];
            Buffer.BlockCopy(bytes, start, slice, 0, slice.Length);
            return slice;
        }

        private static byte[] Concat(params byte[][] parts)
        {
            using var all = new MemoryStream();
            foreach (var part in parts)
                all.Write(part, 0, part.Length);

            return all.ToArray();
        }

        /// <summary>Appends bytes to the first read (the 101 response), as one TCP segment may carry both.</summary>
        private sealed class HandshakeTailStream : Stream
        {
            private readonly Stream _inner;
            private byte[] _tail;

            public HandshakeTailStream(Stream inner, byte[] tail)
            {
                _inner = inner;
                _tail = tail;
            }

            public bool TailDelivered => Volatile.Read(ref _tail) == null;

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                int read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                var tail = Interlocked.Exchange(ref _tail, null);
                if (tail == null)
                    return read;

                if (count - read < tail.Length)
                    throw new InvalidOperationException("The first read has no room for the tail.");

                Buffer.BlockCopy(tail, 0, buffer, offset + read, tail.Length);
                return read + tail.Length;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.WriteAsync(buffer, offset, count, cancellationToken);

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override void Flush() => _inner.Flush();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();

                base.Dispose(disposing);
            }
        }
    }
}
