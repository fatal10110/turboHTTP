using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1150: masking eight bytes at a time gives octet i XOR key octet (i mod 4), as RFC 6455 section 5.3 defines it,
    /// wherever the payload starts in the buffer and in the message.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketMaskingTests
    {
        private const uint Key = 0xA1B2C3D4;

        [Test]
        public void ApplyMask_IsTheBytewiseMask_AtEveryStartOffsetAndLength()
        {
            for (int start = 0; start < 16; start++)
            {
                for (int payloadOffset = 0; payloadOffset < 8; payloadOffset++)
                {
                    for (int length = 0; length <= 64; length++)
                    {
                        // The bytes around the masked range must stay as they are.
                        var original = Pattern(start + length + 16);
                        var masked = (byte[])original.Clone();

                        WebSocketFrameWriter.ApplyMaskInPlace(masked, start, length, Key, payloadOffset);

                        CollectionAssert.AreEqual(
                            MaskBytewise(original, start, length, payloadOffset),
                            masked,
                            $"start {start}, payload offset {payloadOffset}, length {length}");
                    }
                }
            }
        }

        [Test]
        public void ApplyMask_IsTheBytewiseMask_ForOneMegabyte([Values(0, 1, 2, 3)] int payloadOffset)
        {
            const int length = 1024 * 1024;
            var original = Pattern(14 + length + 1);
            var masked = (byte[])original.Clone();

            WebSocketFrameWriter.ApplyMaskInPlace(masked, 14, length, Key, payloadOffset);

            Assert.IsTrue(MaskBytewise(original, 14, length, payloadOffset).AsSpan().SequenceEqual(masked));
        }

        // Fails when bytes that fill a word are left to the bytewise tail.
        [Test]
        public void MaskWords_MasksEveryWholeWord([Range(0, 40)] int length)
        {
            var original = Pattern(length);
            var masked = (byte[])original.Clone();

            int done = WebSocketFrameWriter.MaskWords(masked, Key);

            Assert.AreEqual(length - length % 8, done, "bytes masked by words");
            CollectionAssert.AreEqual(MaskBytewise(original, 0, done, 0), masked);
        }

        [Test]
        public void WrittenFrame_CarriesTheBytewiseMaskedPayload([Values(0, 5, 125, 126, 1000, 65535, 65536, 65536 + 13)] int length)
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(length);
                var stream = new FrameIoRecordingStream();
                using var writer = new WebSocketFrameWriter();

                await writer.WriteFrameAsync(stream, WebSocketOpcode.Binary, true, payload, CancellationToken.None);

                var wire = stream.WrittenBytes();
                int header = wire.Length - length;
                for (int i = 0; i < length; i++)
                    wire[header + i] ^= wire[header - 4 + i % 4];

                Assert.IsTrue(payload.AsSpan().SequenceEqual(wire.AsSpan(header)));
            });
        }

        private static byte[] MaskBytewise(byte[] source, int start, int count, int payloadOffset)
        {
            var key = new[] { (byte)0xA1, (byte)0xB2, (byte)0xC3, (byte)0xD4 };
            var masked = (byte[])source.Clone();
            for (int i = 0; i < count; i++)
                masked[start + i] ^= key[(payloadOffset + i) % 4];

            return masked;
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(i * 31 + 7);

            return bytes;
        }
    }
}
