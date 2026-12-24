using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #845: the frame reader reads through <c>Stream.ReadAsync(Memory&lt;byte&gt;)</c> only. The <c>byte[]</c> overload
    /// returns a <c>Task</c>, so on a SAEA stream every pending read through it allocates.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketFrameReaderMemoryOverloadTests
    {
        // Guard only: the stream always completes synchronously.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

        [Test]
        public void SmallFrame_IsReadThroughTheMemoryOverload()
        {
            AssertReadsUseMemory(payloadLength: 20, expectedReads: 1);
        }

        // One read fills the receive buffer, the next one takes the rest straight into the payload buffer.
        [Test]
        public void PayloadLargerThanTheReceiveBuffer_IsReadThroughTheMemoryOverload()
        {
            AssertReadsUseMemory(payloadLength: 3 * WebSocketFrameReader.ReceiveBufferSize, expectedReads: 2);
        }

        private static void AssertReadsUseMemory(int payloadLength, int expectedReads)
        {
            AssertAsync.Run(async () =>
            {
                var payload = new byte[payloadLength];
                for (int i = 0; i < payload.Length; i++)
                    payload[i] = (byte)(i * 31 + 7);

                using var stream = new OverloadCountingStream(BinaryFrame(payload));
                using var reader = new WebSocketFrameReader();
                using var lease = await reader.ReadAsync(stream, false, CancellationToken.None).ConfigureAwait(false);

                Assert.IsNotNull(lease);
                CollectionAssert.AreEqual(payload, lease.Frame.Payload.ToArray());
                Assert.AreEqual(0, stream.ArrayReads, "reads through the byte[] overload");
                Assert.AreEqual(expectedReads, stream.MemoryReads, "reads through the Memory overload");
            }, Guard);
        }

        /// <summary>One final, unmasked binary server frame (RFC 6455 section 5.2), up to 65535 payload bytes.</summary>
        private static byte[] BinaryFrame(byte[] payload)
        {
            var header = payload.Length <= 125
                ? new byte[] { 0x82, (byte)payload.Length }
                : new byte[] { 0x82, 126, (byte)(payload.Length >> 8), (byte)payload.Length };
            var frame = new byte[header.Length + payload.Length];
            Buffer.BlockCopy(header, 0, frame, 0, header.Length);
            Buffer.BlockCopy(payload, 0, frame, header.Length, payload.Length);
            return frame;
        }

        private sealed class OverloadCountingStream : MemoryStream
        {
            public OverloadCountingStream(byte[] bytes)
                : base(bytes, writable: false)
            {
            }

            public int ArrayReads { get; private set; }

            public int MemoryReads { get; private set; }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ArrayReads++;
                return Task.FromResult(Read(buffer, offset, count));
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                MemoryReads++;
                return new ValueTask<int>(Read(buffer.Span));
            }
        }
    }
}
