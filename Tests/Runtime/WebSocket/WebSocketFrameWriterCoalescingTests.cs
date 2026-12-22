using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1149: the header leaves with the first payload chunk, a frame up to the default fragmentation threshold is one
    /// stream write, and the pooled write buffer is capped and returned once on success, failure and cancellation.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketFrameWriterCoalescingTests
    {
        private const int DefaultThreshold = 64 * 1024;

        [TestCase(0, 6)]
        [TestCase(1, 6)]
        [TestCase(125, 6)]
        [TestCase(126, 8)]
        [TestCase(8 * 1024, 8)]
        [TestCase(65535, 8)]
        [TestCase(DefaultThreshold, 14)]
        public void FrameUpToTheThreshold_IsOneStreamWrite(int payloadLength, int headerLength)
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(payloadLength);
                var stream = new FrameIoRecordingStream();
                using var writer = new WebSocketFrameWriter();

                await writer.WriteFrameAsync(stream, WebSocketOpcode.Binary, true, payload, CancellationToken.None);

                Assert.AreEqual(1, stream.Writes.Count, "stream writes");
                Assert.AreEqual(headerLength + payloadLength, stream.Writes[0].Length);
                CollectionAssert.AreEqual(payload, await ReadSingleFrameAsync(stream.WrittenBytes()));
            });
        }

        [Test]
        public void FrameAboveTheCap_IsChunked_WithTheHeaderInTheFirstWrite()
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(2 * DefaultThreshold + 3);
                var stream = new FrameIoRecordingStream();
                using var writer = new WebSocketFrameWriter();

                await writer.WriteFrameAsync(stream, WebSocketOpcode.Binary, true, payload, CancellationToken.None);

                CollectionAssert.AreEqual(
                    new[] { 14 + DefaultThreshold, DefaultThreshold, 3 },
                    stream.Writes.ConvertAll(write => write.Length));
                CollectionAssert.AreEqual(payload, await ReadSingleFrameAsync(stream.WrittenBytes()));
            });
        }

        [Test]
        public void OneMegabyteMessage_OnAConnection_TakesOneWritePerFragment()
        {
            AssertAsync.Run(async () =>
            {
                WriteCountingStream clientStream = null;
                using var peer = new InMemoryWebSocketPeer(inner => clientStream = new WriteCountingStream(inner));
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4);
                Assert.AreEqual(DefaultThreshold, options.FragmentationThreshold, "test premise");
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(
                        new Uri("ws://localhost/coalesced"), peer, options, CancellationToken.None);

                    var payload = Pattern(1024 * 1024);
                    clientStream.Heads.Clear();
                    await connection.SendBinaryAsync(payload, CancellationToken.None);

                    Assert.AreEqual(16, clientStream.Heads.Count, "stream writes for a 1 MB message (bound: 32)");

                    // RFC 6455 section 5.3: a fresh key per frame, here bytes 10-13 of each 14-byte header.
                    var maskKeys = new HashSet<int>();
                    foreach (var head in clientStream.Heads)
                        maskKeys.Add(BitConverter.ToInt32(head, 10));
                    Assert.AreEqual(16, maskKeys.Count, "distinct masking keys");

                    using var received = new MemoryStream();
                    for (int i = 0; i < 16; i++)
                    {
                        var frame = await peer.ReadFrameAsync(TimeSpan.FromSeconds(20));
                        Assert.AreEqual(i == 0 ? WebSocketOpcode.Binary : WebSocketOpcode.Continuation, frame.Opcode);
                        Assert.AreEqual(i == 15, frame.IsFinal);
                        received.Write(frame.Payload, 0, frame.Payload.Length);
                    }

                    CollectionAssert.AreEqual(payload, received.ToArray());
                    Assert.AreEqual(0, peer.FramingViolations);
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            });
        }

        public enum WriteEnd
        {
            Success,
            Failure,
            Cancellation
        }

        [Test]
        public void WriteBuffer_IsReturnedOnce([Values] WriteEnd end, [Values(100, 3 * DefaultThreshold)] int payloadLength)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource();
                int lastWrite = payloadLength <= DefaultThreshold ? 0 : 1;
                var stream = new FrameIoRecordingStream
                {
                    OnWrite = index =>
                    {
                        if (index != lastWrite)
                            return;
                        if (end == WriteEnd.Failure)
                            throw new IOException("reset");
                        if (end == WriteEnd.Cancellation)
                            cts.Cancel();
                    }
                };
                using var writer = new WebSocketFrameWriter();
                var payload = Pattern(payloadLength);

                var before = ByteArrayPool.GetDiagnostics();
                Exception failure = null;
                try
                {
                    await writer.WriteFrameAsync(stream, WebSocketOpcode.Binary, true, payload, cts.Token);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                var after = ByteArrayPool.GetDiagnostics();
                Assert.AreEqual(end == WriteEnd.Failure, failure is IOException, "outcome: " + failure);
                Assert.AreEqual(end == WriteEnd.Cancellation, failure is OperationCanceledException, "outcome: " + failure);
                Assert.AreEqual(1, after.RentCount - before.RentCount, "rented");
                Assert.AreEqual(1, after.ReturnCount - before.ReturnCount, "returned");
            });
        }

        private static async Task<byte[]> ReadSingleFrameAsync(byte[] wire)
        {
            using var stream = new MemoryStream(wire);
            using var reader = new WebSocketFrameReader(rejectMaskedServerFrames: false);
            using var lease = await reader.ReadAsync(stream, false, CancellationToken.None);
            Assert.IsTrue(lease.Frame.IsFinal);
            Assert.AreEqual(wire.Length, lease.FrameByteCount, "bytes behind the frame");
            return lease.Frame.Payload.ToArray();
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(i * 31 + i / 251);

            return bytes;
        }

        /// <summary>Passes everything through and keeps the first bytes of every write.</summary>
        private sealed class WriteCountingStream : Stream
        {
            private readonly Stream _inner;

            public WriteCountingStream(Stream inner)
            {
                _inner = inner;
            }

            public List<byte[]> Heads { get; } = new List<byte[]>();

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                var head = new byte[14];
                Buffer.BlockCopy(buffer, offset, head, 0, Math.Min(count, head.Length));
                Heads.Add(head);
                return _inner.WriteAsync(buffer, offset, count, cancellationToken);
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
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
