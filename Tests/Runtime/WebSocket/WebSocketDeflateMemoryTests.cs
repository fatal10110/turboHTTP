using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1097: permessage-deflate compresses and inflates into pooled buffers that become the message's owner. The bytes
    /// on the wire, the size limit and the clean start of every message stay as they were.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketDeflateMemoryTests
    {
        private const int KiB = 1024;
        private const string NoTakeover = "permessage-deflate; server_no_context_takeover; client_no_context_takeover";
        private const string ServerKeepsInflater = "permessage-deflate; server_no_context_takeover";

        private static readonly byte[] Tail = { 0x00, 0x00, 0xFF, 0xFF };

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

#if NETCOREAPP
        // Managed bytes one warm 100 KB message may allocate. What is left outbound is the DeflateStream with its zlib
        // handle objects, which .NET Standard 2.1 cannot reset, and the returned owner; native zlib state is not
        // counted. Inbound it is the owner alone (#2021).
        private const int OutboundTarget = 512;
        private const int InboundTarget = 64;

        [TestCase(NoTakeover)]
        [TestCase(ServerKeepsInflater)]
        public void HundredKilobyteMessage_AllocatesNoPayloadSizedMemory(string agreed)
        {
            using var extension = Negotiated(agreed);
            byte[] small = JsonLike(KiB);
            byte[] large = JsonLike(100 * KiB);
            byte[] smallWire = Compress(extension, small);
            byte[] largeWire = Compress(extension, large);

            long outboundSmall = ThreadAllocations.PerRun(
                () => extension.TransformOutbound(small, WebSocketOpcode.Text, out _).Dispose());
            long outboundLarge = ThreadAllocations.PerRun(
                () => extension.TransformOutbound(large, WebSocketOpcode.Text, out _).Dispose());
            long inboundSmall = ThreadAllocations.PerRun(
                () => extension.TransformInbound(smallWire, WebSocketOpcode.Text, 0x40).Dispose());
            long inboundLarge = ThreadAllocations.PerRun(
                () => extension.TransformInbound(largeWire, WebSocketOpcode.Text, 0x40).Dispose());

            TestContext.WriteLine(
                $"[#1097] heap bytes per message, 1 KB / 100 KB ({largeWire.Length} compressed): " +
                $"outbound {outboundSmall} / {outboundLarge}, inbound {inboundSmall} / {inboundLarge}");
            Assert.LessOrEqual(outboundLarge, OutboundTarget, "outbound");
            Assert.LessOrEqual(inboundLarge, InboundTarget, "inbound");
            Assert.AreEqual(outboundSmall, outboundLarge, "outbound allocations do not depend on the message size");
            Assert.AreEqual(inboundSmall, inboundLarge, "inbound allocations do not depend on the message size");
        }
#endif

        // The bytes the encoder sent before it wrote into a pooled buffer: everything up to the sync flush without its
        // 00 00 FF FF, or the whole stream and one 0x00 where Flush is not a sync flush (Unity Mono).
        [Test]
        public void TransformOutbound_SendsTheBytesOfOneDeflateStreamPerMessage(
            [Values(1, 6)] int level,
            [Values(0, 1, 200, 1024, 1025, 64 * KiB, 100 * KiB)] int length)
        {
            using var extension = Negotiated(NoTakeover, level: level);
            foreach (byte[] plain in new[] { JsonLike(length), Random(length), new byte[length] })
            {
                byte[] expected = ReferenceMessage(plain, PerMessageDeflateExtension.MapCompressionLevel(level));
                CollectionAssert.AreEqual(expected, Compress(extension, plain));
            }
        }

        [Test]
        public void RoundTrip_ManyMessagesOnOneInstance_KeepsEveryPayloadAndLeaksNoBuffer()
        {
            long active = ByteArrayPool.GetDiagnostics().ActiveCount;
            using var extension = Negotiated(ServerKeepsInflater);
            foreach (int length in new[] { 100 * KiB, 1, 0, 255, 256, 257, 64 * KiB, 64 * KiB + 1, 3 })
            {
                foreach (byte[] plain in new[] { JsonLike(length), Random(length), new byte[length] })
                {
                    using var restored = extension.TransformInbound(
                        Compress(extension, plain), WebSocketOpcode.Binary, 0x40);
                    CollectionAssert.AreEqual(plain, restored.Memory.ToArray(), "{0} bytes", length);
                }
            }

            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "every rented buffer is returned");
        }

        [Test]
        public void Owners_StayValidWhileLaterMessagesAreTransformed()
        {
            using var extension = Negotiated(NoTakeover);
            byte[] first = JsonLike(5000);
            byte[] second = Random(5000);

            using var firstWire = extension.TransformOutbound(first, WebSocketOpcode.Binary, out _);
            using var secondWire = extension.TransformOutbound(second, WebSocketOpcode.Binary, out _);
            using var firstPlain = extension.TransformInbound(firstWire.Memory, WebSocketOpcode.Binary, 0x40);
            using var secondPlain = extension.TransformInbound(secondWire.Memory, WebSocketOpcode.Binary, 0x40);

            CollectionAssert.AreEqual(first, firstPlain.Memory.ToArray());
            CollectionAssert.AreEqual(second, secondPlain.Memory.ToArray());
        }

        [Test]
        public void TransformInbound_MessageReferringToThePreviousOne_Fails()
        {
            using var extension = Negotiated(NoTakeover);
            byte[] secret = Encoding.ASCII.GetBytes("bytes of the first message");
            using (var restored = extension.TransformInbound(
                Compress(extension, secret), WebSocketOpcode.Binary, 0x40))
            {
                CollectionAssert.AreEqual(secret, restored.Memory.ToArray());
            }

            // A fixed-Huffman block that starts with a match (length 3, distance 1), end of block, sync flush header.
            var backReference = new byte[] { 0x02, 0x02, 0x00, 0x00 };
            var error = Assert.Throws<WebSocketException>(
                () => extension.TransformInbound(backReference, WebSocketOpcode.Binary, 0x40));
            Assert.AreEqual(WebSocketError.DecompressionFailed, error.Error);

            // A failed message leaves nothing behind either.
            using var next = extension.TransformInbound(Compress(extension, secret), WebSocketOpcode.Binary, 0x40);
            CollectionAssert.AreEqual(secret, next.Memory.ToArray());
        }

        // 256 and 65536: the limit is also the length of the pooled array.
        [Test]
        public void TransformInbound_StopsAtTheLimitAndReturnsItsBuffers(
            [Values(1, 256, 1000, 64 * KiB, 100000)] int limit,
            [Values(0, 1, 500000)] int excess)
        {
            using var sender = Negotiated(NoTakeover);
            using var receiver = Negotiated(NoTakeover, maxMessageSize: limit);
            foreach (byte[] plain in new[] { JsonLike(limit + excess), Random(limit + excess), new byte[limit + excess] })
            {
                byte[] wire = Compress(sender, plain);
                long active = ByteArrayPool.GetDiagnostics().ActiveCount;
                if (excess == 0)
                {
                    using var restored = receiver.TransformInbound(wire, WebSocketOpcode.Binary, 0x40);
                    CollectionAssert.AreEqual(plain, restored.Memory.ToArray());
                }
                else
                {
                    var error = Assert.Throws<WebSocketException>(
                        () => receiver.TransformInbound(wire, WebSocketOpcode.Binary, 0x40));
                    Assert.AreEqual(WebSocketError.DecompressedMessageTooLarge, error.Error);
                }

                Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "every rented buffer is returned");
            }
        }

        // The connection sends under its message lock while the receive loop inflates (IWebSocketExtension).
        [Test]
        public void BothDirections_RunConcurrentlyOnOneInstance()
        {
            using var extension = Negotiated(NoTakeover);
            byte[] plain = JsonLike(20 * KiB);
            byte[] wire = Compress(extension, plain);

            System.Threading.Tasks.Parallel.Invoke(
                () =>
                {
                    for (int i = 0; i < 100; i++)
                        CollectionAssert.AreEqual(wire, Compress(extension, plain));
                },
                () =>
                {
                    for (int i = 0; i < 100; i++)
                    {
                        using var restored = extension.TransformInbound(wire, WebSocketOpcode.Binary, 0x40);
                        CollectionAssert.AreEqual(plain, restored.Memory.ToArray());
                    }
                });
        }

        private static byte[] ReferenceMessage(byte[] plain, CompressionLevel level)
        {
            using var output = new MemoryStream();
            int flushed;
            using (var deflate = new DeflateStream(output, level, leaveOpen: true))
            {
                if (plain.Length > 0)
                    deflate.Write(plain, 0, plain.Length);
                deflate.Flush();
                flushed = (int)output.Length;
            }

            byte[] all = output.ToArray();
            if (EndsWithTail(all, flushed))
                return all.AsSpan(0, flushed - Tail.Length).ToArray();
            if (EndsWithTail(all, all.Length))
                return all.AsSpan(0, all.Length - Tail.Length).ToArray();

            Array.Resize(ref all, all.Length + 1);
            return all;
        }

        private static bool EndsWithTail(byte[] bytes, int length) => bytes.AsSpan(0, length).EndsWith(Tail);

        private static PerMessageDeflateExtension Negotiated(string agreed, int maxMessageSize = 1024 * KiB, int level = 6)
        {
            var extension = new PerMessageDeflateExtension(
                new PerMessageDeflateOptions(compressionLevel: level, compressionThreshold: 0),
                maxMessageSize);
            Assert.IsTrue(extension.AcceptNegotiation(WebSocketExtensionParameters.Parse(agreed)));
            return extension;
        }

        private static byte[] Compress(PerMessageDeflateExtension extension, byte[] plain)
        {
            using var owner = extension.TransformOutbound(plain, WebSocketOpcode.Binary, out byte rsvBits);
            Assert.AreEqual(0x40, rsvBits);
            return owner.Memory.ToArray();
        }

        private static byte[] JsonLike(int length)
        {
            var text = new StringBuilder(length + 64);
            for (int i = 0; text.Length < length; i++)
                text.Append("{\"id\":").Append(i).Append(",\"price\":").Append((i * 7919) % 10007).Append("},");
            return Encoding.ASCII.GetBytes(text.ToString(0, length));
        }

        private static byte[] Random(int length)
        {
            var bytes = new byte[length];
            new Random(1097).NextBytes(bytes);
            return bytes;
        }
    }
}
