using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #2021: with the default options too, an inbound message is decoded to its end (blocks may follow a final block,
    /// RFC 7692 section 7.2.1) or fails; a shortened one never reaches the application.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketDeflateMessageEndTests
    {
        private const int KiB = 1024;
        private const string NoTakeover = "permessage-deflate; server_no_context_takeover";
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // RFC 7692 sections 7.2.3.1 and 7.2.3.4.
        private static readonly byte[] Hello = { 0xF2, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00 };
        private static readonly byte[] HelloInAFinalBlock = { 0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00, 0x00 };

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [Test]
        public void BlocksAfterAFinalBlock_AreDecoded()
        {
            using var extension = Negotiated();
            var twoFinalBlocks = new byte[]
            {
                0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00,
                0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00,
                0x00,
            };

            Assert.AreEqual("HelloHello", InflateText(extension, twoFinalBlocks));

            // The limit counts what follows the final block.
            using var limited = Negotiated(maxMessageSize: 9);
            AssertFails(limited, twoFinalBlocks, WebSocketError.DecompressedMessageTooLarge);
        }

        [TestCase(new byte[] { 0xF2, 0x48, 0xCD }, TestName = "MessageThatEndsInsideABlock_Fails(fixed codes)")]
        [TestCase(new byte[] { 0x00, 0xFF, 0x00, 0x00, 0xFF, 0x48 }, TestName = "MessageThatEndsInsideABlock_Fails(stored)")]
        [TestCase(new byte[] { 0x05, 0xC0 }, TestName = "MessageThatEndsInsideABlock_Fails(dynamic header)")]
        [TestCase(
            new byte[] { 0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00, 0xF2, 0x48, 0xCD },
            TestName = "MessageThatEndsInsideABlock_Fails(behind a final block)")]
        public void MessageThatEndsInsideABlock_Fails(byte[] wire)
        {
            using var extension = Negotiated();
            long active = ByteArrayPool.GetDiagnostics().ActiveCount;

            AssertFails(extension, wire, WebSocketError.DecompressionFailed);

            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "every rented buffer is returned");
            Assert.AreEqual("Hello", InflateText(extension, Hello), "the next message does not depend on it");
        }

        // Every cut of messages with one final block, except inside the padding behind it. In some, the 00 00 FF FF a
        // receiver appends contains the bits of the missing end-of-block code.
        [Test]
        public void EveryCutOfAMessage_Fails()
        {
            using var extension = Negotiated();
            for (int seed = 0; seed < 20; seed++)
            {
                byte[] wire = DeflatedByRuntime(Skewed(500 + seed, seed), CompressionLevel.Optimal);
                Assert.AreEqual(1, wire[0] & 1, "one final block");
                for (int length = 1; length < wire.Length - 1; length++)
                    AssertFails(extension, wire.AsSpan(0, length).ToArray(), WebSocketError.DecompressionFailed);
            }
        }

        // The removed 00 00 FF FF are a stored block's length fields and nothing else: here they would be the
        // literals, the end-of-block code or the stored bytes of a block that is cut short.
        [TestCase(new byte[] { 0x4B, 0x04 }, TestName = "RemovedBytes_AreNotReadAsBlockContent(end of block)")]
        [TestCase(new byte[] { 0x01, 0x04, 0x00, 0xFB, 0xFF }, TestName = "RemovedBytes_AreNotReadAsBlockContent(stored)")]
        public void RemovedBytes_AreNotReadAsBlockContent(byte[] wire)
        {
            using var extension = Negotiated();
            AssertFails(extension, wire, WebSocketError.DecompressionFailed);
        }

        // RFC 7692 section 7.2.1 has the sender put an empty block behind a final one and remove its 00 00 FF FF. A
        // server that leaves either out sent the whole message, and worked before.
        [Test]
        public void CompleteMessageWithALooseEnd_IsAccepted()
        {
            using var extension = Negotiated();

            Assert.AreEqual("Hello", InflateText(extension, HelloInAFinalBlock));
            Assert.AreEqual("Hello", InflateText(extension, HelloInAFinalBlock.AsSpan(0, 7).ToArray()));
            Assert.AreEqual("Hello", InflateText(
                extension, new byte[] { 0xF2, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00, 0x00, 0x00, 0xFF, 0xFF }));
            Assert.AreEqual(string.Empty, InflateText(extension, new byte[0]));
            Assert.AreEqual(string.Empty, InflateText(extension, new byte[] { 0x00 }));
        }

        // Sizes around the first array and its doublings, matches of every period (overlapping ones included), and
        // codes longer than the decoder's fast table. Mono's DeflateStream ignores the level.
        [Test]
        public void Messages_DecodeToWhatTheRuntimeCompressed(
            [Values(CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal)] CompressionLevel level)
        {
            using var extension = Negotiated();
            for (int length = 1; length < 1200; length += 7)
            {
                AssertDecodes(extension, JsonLike(length), level);
                AssertDecodes(extension, Periodic(length, period: 1 + (length % 70)), level);
                AssertDecodes(extension, Skewed(length, length), level);
            }

            foreach (int length in new[] { 32 * KiB - 1, 32 * KiB, 32 * KiB + 1, 64 * KiB, 300 * KiB })
            {
                AssertDecodes(extension, JsonLike(length), level);
                AssertDecodes(extension, Periodic(length, period: 1), level);
                AssertDecodes(extension, Periodic(length, period: 259), level);
                AssertDecodes(extension, Skewed(length, length), level);
            }
        }

        // Built by hand: not every runtime's DeflateStream writes stored blocks at CompressionLevel.NoCompression.
        [Test]
        public void StoredBlocks_AreDecoded()
        {
            using var extension = Negotiated();
            foreach (int length in new[] { 1, 255, 256, 257, 65535, 65536, 200000 })
            {
                byte[] plain = Skewed(length, length);
                using var wire = new MemoryStream();
                for (int start = 0; start < length; start += 65535)
                {
                    int count = Math.Min(65535, length - start);
                    wire.Write(new byte[] { 0x00, (byte)count, (byte)(count >> 8), (byte)~count, (byte)(~count >> 8) }, 0, 5);
                    wire.Write(plain, start, count);
                }

                wire.WriteByte(0x00);
                byte[] decoded = Inflate(extension, wire.ToArray());
                Assert.IsTrue(plain.AsSpan().SequenceEqual(decoded), "{0} bytes", length);
            }
        }

        [Test]
        public void Connection_TruncatedMessage_ClosesWith1007()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer
                {
                    HandshakeExtensionsHeader = NoTakeover,
                    AllowedRsvMask = 0x40,
                };
                await using var connection = new WebSocketConnection();
                await connection.ConnectAsync(
                    new Uri("ws://localhost/deflate"),
                    peer,
                    new WebSocketConnectionOptions
                    {
                        HandshakeTimeout = Guard,
                        CloseHandshakeTimeout = TimeSpan.FromMilliseconds(500),
                        PingInterval = TimeSpan.Zero,
                        IdleTimeout = TimeSpan.Zero,
                    }.AllowLoopbackCleartext().WithCompression(),
                    CancellationToken.None).ConfigureAwait(false);

                // A compressed text frame with "Hello" cut inside its block.
                await peer.SendRawAsync(new byte[] { 0x80 | 0x40 | 0x01, 3, 0xF2, 0x48, 0xCD }).ConfigureAwait(false);

                var close = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Close, close.Opcode);
                Assert.AreEqual(1007, (close.Payload[0] << 8) | close.Payload[1]);
            });
        }

        private static PerMessageDeflateExtension Negotiated(int maxMessageSize = 1024 * KiB)
        {
            var extension = new PerMessageDeflateExtension(maxMessageSize: maxMessageSize);
            Assert.IsTrue(extension.AcceptNegotiation(WebSocketExtensionParameters.Parse(NoTakeover)));
            return extension;
        }

        private static byte[] Inflate(PerMessageDeflateExtension extension, byte[] wire)
        {
            using var owner = extension.TransformInbound(wire, WebSocketOpcode.Binary, 0x40);
            return owner.Memory.ToArray();
        }

        private static string InflateText(PerMessageDeflateExtension extension, byte[] wire) =>
            Encoding.ASCII.GetString(Inflate(extension, wire));

        private static void AssertFails(PerMessageDeflateExtension extension, byte[] wire, WebSocketError expected)
        {
            var error = Assert.Throws<WebSocketException>(() => Inflate(extension, wire));
            Assert.AreEqual(expected, error.Error);
        }

        private static void AssertDecodes(PerMessageDeflateExtension extension, byte[] plain, CompressionLevel level)
        {
            byte[] decoded = Inflate(extension, DeflatedByRuntime(plain, level));
            Assert.IsTrue(plain.AsSpan().SequenceEqual(decoded), "{0} bytes", plain.Length);
        }

        // One message with a final block, which every runtime's DeflateStream writes, and the padding behind it.
        private static byte[] DeflatedByRuntime(byte[] plain, CompressionLevel level)
        {
            using var output = new MemoryStream();
            using (var deflate = new DeflateStream(output, level, leaveOpen: true))
                deflate.Write(plain, 0, plain.Length);
            output.WriteByte(0x00);
            return output.ToArray();
        }

        private static byte[] JsonLike(int length)
        {
            var text = new StringBuilder(length + 64);
            for (int i = 0; text.Length < length; i++)
                text.Append("{\"id\":").Append(i).Append(",\"price\":").Append((i * 7919) % 10007).Append("},");
            return Encoding.ASCII.GetBytes(text.ToString(0, length));
        }

        private static byte[] Periodic(int length, int period)
        {
            var bytes = new byte[length];
            var random = new Random(period);
            for (int i = 0; i < length; i++)
                bytes[i] = i < period ? (byte)random.Next(256) : bytes[i - period];
            return bytes;
        }

        // Few common values and many rare ones, whose Huffman codes are long.
        private static byte[] Skewed(int length, int seed)
        {
            var bytes = new byte[length];
            var random = new Random(seed);
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(256 * Math.Pow(random.NextDouble(), 12));
            return bytes;
        }
    }
}
