using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Frame-length encoding (#1148), interim 1xx responses before the 101 (#1152) and the
    /// server_max_window_bits syntax (#1098).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketFrameAndHandshakeEdgeTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/edge");

        // --- #1148: RFC 6455 section 5.2, the minimal number of bytes must encode the payload length. ---

        [TestCase(0)]
        [TestCase(5)]
        [TestCase(125)]
        public void FrameReader_NonMinimal16BitLength_FailsWithInvalidFrame(int length)
        {
            var header = new byte[4];
            header[0] = 0x82;
            header[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(header, 2, 2), (ushort)length);

            AssertInvalidFrame(Concat(header, new byte[length]));
        }

        [TestCase(0UL)]
        [TestCase(125UL)]
        [TestCase(126UL)]
        [TestCase(65535UL)]
        public void FrameReader_NonMinimal64BitLength_FailsWithInvalidFrame(ulong length)
        {
            var header = new byte[10];
            header[0] = 0x82;
            header[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(new Span<byte>(header, 2, 8), length);

            AssertInvalidFrame(Concat(header, new byte[(int)length]));
        }

        [TestCase(125)]
        [TestCase(126)]
        [TestCase(65535)]
        [TestCase(65536)]
        public void FrameReader_MinimalLengthEncodings_StillParse(int length)
        {
            AssertAsync.Run(async () =>
            {
                byte[] header;
                if (length <= 125)
                {
                    header = new byte[] { 0x82, (byte)length };
                }
                else if (length <= 0xFFFF)
                {
                    header = new byte[4];
                    header[0] = 0x82;
                    header[1] = 126;
                    BinaryPrimitives.WriteUInt16BigEndian(new Span<byte>(header, 2, 2), (ushort)length);
                }
                else
                {
                    header = new byte[10];
                    header[0] = 0x82;
                    header[1] = 127;
                    BinaryPrimitives.WriteUInt64BigEndian(new Span<byte>(header, 2, 8), (ulong)length);
                }

                using var stream = new MemoryStream(Concat(header, new byte[length]));
                using var reader = new WebSocketFrameReader(rejectMaskedServerFrames: false);

                using var lease = await reader.ReadAsync(stream, fragmentedMessageInProgress: false, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(lease);
                Assert.AreEqual(WebSocketOpcode.Binary, lease.Frame.Opcode);
                Assert.AreEqual(length, lease.Frame.Payload.Length);
            });
        }

        // --- #1152: RFC 9110 section 15.2, interim 1xx responses precede the final 101. ---

        [Test]
        public void Handshake_EarlyHintsThen101_InOneRead_Succeeds()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var frame = new byte[] { 0x81, 0x02, (byte)'h', (byte)'i' };
                using var stream = new ScriptedResponseStream(
                    endWithEof: false,
                    Concat(Ascii(EarlyHints() + Final101(request.ClientKey)), frame));

                var result = await WebSocketHandshakeValidator.ValidateAsync(stream, request, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsTrue(result.Success, result.ErrorMessage);
                Assert.AreEqual(101, result.StatusCode);
                CollectionAssert.AreEqual(frame, result.PrefetchedBytes);
                Assert.AreEqual(0, stream.BlockedReads, "The validator read past the 101 head.");
            });
        }

        [Test]
        public void Handshake_EarlyHintsThen101_SplitAcrossReads_Succeeds()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                string text = EarlyHints() + Final101(request.ClientKey);
                int split = EarlyHints().Length + 10;
                using var stream = new ScriptedResponseStream(
                    endWithEof: false,
                    Ascii(text.Substring(0, split)),
                    Ascii(text.Substring(split)));

                var result = await WebSocketHandshakeValidator.ValidateAsync(stream, request, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsTrue(result.Success, result.ErrorMessage);
                Assert.AreEqual(0, result.PrefetchedBytes.Length);
                Assert.AreEqual(0, stream.BlockedReads, "The validator read past the 101 head.");
            });
        }

        [Test]
        public void Handshake_LargeInterimHead_KeepsEveryByteAfterThe101()
        {
            AssertAsync.Run(async () =>
            {
                // The 9 KiB interim head grows the reader's buffer, so the bytes read past it outnumber
                // what the next head read takes first: the rest must still reach PrefetchedBytes in order.
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var frames = new byte[7000];
                for (int i = 0; i < frames.Length; i++)
                    frames[i] = (byte)(i % 251);

                string interim = "HTTP/1.1 103 Early Hints\r\n" + PaddingLines(9000) + "\r\n";
                using var stream = new ScriptedResponseStream(
                    endWithEof: false,
                    Concat(Ascii(interim + Final101(request.ClientKey)), frames));

                var result = await WebSocketHandshakeValidator.ValidateAsync(
                        stream,
                        request,
                        CancellationToken.None,
                        maxResponseHeaderBytes: 32 * 1024)
                    .ConfigureAwait(false);

                Assert.IsTrue(result.Success, result.ErrorMessage);
                CollectionAssert.AreEqual(frames, result.PrefetchedBytes);
            });
        }

        [Test]
        public void Handshake_InterimResponsesUpToLimit_Succeeds()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var sb = new StringBuilder();
                for (int i = 0; i < WebSocketHandshakeValidator.MaxInterimResponses; i++)
                    sb.Append(i % 2 == 0 ? "HTTP/1.1 100 Continue\r\n\r\n" : EarlyHints());
                sb.Append(Final101(request.ClientKey));

                using var stream = new ScriptedResponseStream(endWithEof: true, Ascii(sb.ToString()));
                var result = await WebSocketHandshakeValidator.ValidateAsync(stream, request, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsTrue(result.Success, result.ErrorMessage);
            });
        }

        [Test]
        public void Handshake_MoreInterimResponsesThanLimit_FailsHandshake()
        {
            AssertAsync.Run(async () =>
            {
                var request = WebSocketHandshake.BuildRequest(TestUri);
                var sb = new StringBuilder();
                for (int i = 0; i < WebSocketHandshakeValidator.MaxInterimResponses + 1; i++)
                    sb.Append(EarlyHints());
                sb.Append(Final101(request.ClientKey));

                using var stream = new ScriptedResponseStream(endWithEof: true, Ascii(sb.ToString()));
                var result = await WebSocketHandshakeValidator.ValidateAsync(stream, request, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsFalse(result.Success);
                Assert.AreEqual(103, result.StatusCode);
                StringAssert.Contains("interim", result.ErrorMessage);

                // WebSocketConnection maps this exception to WebSocketError.HandshakeFailed.
                Assert.Throws<WebSocketHandshakeException>(result.ThrowIfFailed);
            });
        }

        [Test]
        public void Handshake_InterimHeadsShareTheHeaderByteBudget()
        {
            AssertAsync.Run(async () =>
            {
                // Each head fits 1024 bytes on its own; together they do not.
                var request = WebSocketHandshake.BuildRequest(TestUri);
                string interim = "HTTP/1.1 103 Early Hints\r\n" + PaddingLines(600) + "\r\n";
                string final = Final101(request.ClientKey, PaddingLines(500));
                Assert.Less(interim.Length, 1024);
                Assert.Less(final.Length, 1024);

                using var stream = new ScriptedResponseStream(endWithEof: true, Ascii(interim + final));
                var result = await WebSocketHandshakeValidator.ValidateAsync(
                        stream,
                        request,
                        CancellationToken.None,
                        maxResponseHeaderBytes: 1024)
                    .ConfigureAwait(false);

                Assert.IsFalse(result.Success);
            });
        }

        // --- #1098: RFC 7692 section 7.1.2.1, server_max_window_bits is 8..15 without sign, space or leading 0. ---

        [TestCase("+015")]
        [TestCase("+15")]
        [TestCase("\" 15\"")]
        [TestCase("\"15 \"")]
        [TestCase("08")]
        [TestCase("015")]
        [TestCase("7")]
        [TestCase("16")]
        [TestCase("-8")]
        [TestCase("\"\"")]
        [TestCase("\"١٥\"")]
        public void Deflate_InvalidServerMaxWindowBits_FailsNegotiation(string value)
        {
            using var deflate = new PerMessageDeflateExtension();
            var response = WebSocketExtensionParameters.Parse(
                "permessage-deflate; server_no_context_takeover; server_max_window_bits=" + value);

            Assert.IsFalse(deflate.AcceptNegotiation(response));
        }

        [TestCase("8")]
        [TestCase("9")]
        [TestCase("10")]
        [TestCase("12")]
        [TestCase("15")]
        [TestCase("\"11\"")]
        public void Deflate_PlainServerMaxWindowBits_Accepted(string value)
        {
            using var deflate = new PerMessageDeflateExtension();
            var response = WebSocketExtensionParameters.Parse(
                "permessage-deflate; server_no_context_takeover; server_max_window_bits=" + value);

            Assert.IsTrue(deflate.AcceptNegotiation(response));
        }

        private static void AssertInvalidFrame(byte[] bytes)
        {
            AssertAsync.Run(async () =>
            {
                using var stream = new MemoryStream(bytes);
                using var reader = new WebSocketFrameReader(rejectMaskedServerFrames: false);

                try
                {
                    using var lease = await reader.ReadAsync(stream, fragmentedMessageInProgress: false, CancellationToken.None)
                        .ConfigureAwait(false);
                    Assert.Fail("A non-minimal payload length encoding was accepted.");
                }
                catch (WebSocketProtocolException ex)
                {
                    Assert.AreEqual(WebSocketError.InvalidFrame, ex.Error);
                    Assert.AreEqual(WebSocketCloseCode.ProtocolError, ex.CloseCode);
                }
            });
        }

        private static string EarlyHints()
        {
            return "HTTP/1.1 103 Early Hints\r\nLink: </style.css>; rel=preload\r\n\r\n";
        }

        private static string Final101(string clientKey, string extraLines = "")
        {
            return "HTTP/1.1 101 Switching Protocols\r\n" +
                   "Upgrade: websocket\r\n" +
                   "Connection: Upgrade\r\n" +
                   "Sec-WebSocket-Accept: " + WebSocketConstants.ComputeAcceptKey(clientKey) + "\r\n" +
                   extraLines +
                   "\r\n";
        }

        // Field lines of at most about 1 KiB each, totalling at least the requested bytes.
        private static string PaddingLines(int bytes)
        {
            var sb = new StringBuilder();
            int index = 0;
            while (sb.Length < bytes)
            {
                int valueLength = Math.Min(1000, Math.Max(1, bytes - sb.Length));
                sb.Append("X-Pad-").Append(index++).Append(": ").Append('a', valueLength).Append("\r\n");
            }

            return sb.ToString();
        }

        private static byte[] Concat(byte[] first, byte[] second)
        {
            var result = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, result, 0, first.Length);
            Buffer.BlockCopy(second, 0, result, first.Length, second.Length);
            return result;
        }

        private static byte[] Ascii(string text)
        {
            return Encoding.ASCII.GetBytes(text);
        }
    }
}
