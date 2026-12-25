using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1814: the frame codec writes through <c>Stream.WriteAsync(ReadOnlyMemory&lt;byte&gt;)</c> only. The
    /// <c>byte[]</c> overload returns a <c>Task</c>, so on a SAEA stream every pending write through it allocates.
    /// </summary>
    [TestFixture]
    public sealed class Http2FrameCodecMemoryOverloadTests
    {
        [TestCase(0, 1)]
        [TestCase(8, 1)] // the reused control frame buffer
        [TestCase(16375, 1)]
        [TestCase(40000, 3)]
        public void Frame_IsWrittenThroughTheMemoryOverload(int payloadLength, int expectedWrites)
        {
            AssertAsync.Run(async () =>
            {
                var stream = new OverloadCountingStream();
                var payload = new byte[payloadLength];
                for (int i = 0; i < payload.Length; i++)
                    payload[i] = (byte)(i * 31 + 7);

                await new Http2FrameCodec(stream).WriteFrameAsync(
                    Http2FrameType.Data, Http2FrameFlags.None, 1, payload, CancellationToken.None);

                Assert.AreEqual(0, stream.ArrayWrites, "writes through the byte[] overload");
                Assert.AreEqual(expectedWrites, stream.MemoryWrites, "writes through the Memory overload");
                var wire = stream.ToArray();
                Assert.AreEqual(Http2Constants.FrameHeaderSize + payloadLength, wire.Length);
                CollectionAssert.AreEqual(payload, wire.AsSpan(Http2Constants.FrameHeaderSize).ToArray());
            });
        }

        [Test]
        public void ConnectionPreface_IsWrittenThroughTheMemoryOverload()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new OverloadCountingStream();

                await new Http2FrameCodec(stream).WritePrefaceAsync(CancellationToken.None);

                Assert.AreEqual(0, stream.ArrayWrites, "writes through the byte[] overload");
                Assert.AreEqual(1, stream.MemoryWrites, "writes through the Memory overload");
                CollectionAssert.AreEqual(Http2Constants.ConnectionPreface, stream.ToArray());
            });
        }

        private sealed class OverloadCountingStream : MemoryStream
        {
            public int ArrayWrites { get; private set; }

            public int MemoryWrites { get; private set; }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ArrayWrites++;
                Write(buffer, offset, count);
                return Task.CompletedTask;
            }

            public override ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                MemoryWrites++;
                Write(buffer.Span);
                return default;
            }
        }
    }
}
