using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1814: the frame writer writes through <c>Stream.WriteAsync(ReadOnlyMemory&lt;byte&gt;)</c> only. The
    /// <c>byte[]</c> overload returns a <c>Task</c>, so on a SAEA stream every pending write through it allocates.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketFrameWriterMemoryOverloadTests
    {
        // Payload, header with masking key (RFC 6455 Section 5.2), writes: one per started 64 KiB of payload.
        [TestCase(0, 6, 1)]
        [TestCase(20, 6, 1)]
        [TestCase(128 * 1024 + 3, 14, 3)]
        public void Frame_IsWrittenThroughTheMemoryOverload(int payloadLength, int headerLength, int expectedWrites)
        {
            AssertAsync.Run(async () =>
            {
                var stream = new OverloadCountingStream();
                using var writer = new WebSocketFrameWriter();

                await writer.WriteFrameAsync(
                    stream, WebSocketOpcode.Binary, true, new byte[payloadLength], CancellationToken.None);

                Assert.AreEqual(0, stream.ArrayWrites, "writes through the byte[] overload");
                Assert.AreEqual(expectedWrites, stream.MemoryWrites, "writes through the Memory overload");
                Assert.AreEqual(headerLength + payloadLength, stream.Length);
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
