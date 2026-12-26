using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// FramesSent and BytesSent against what the peer received (#1133): the frames it read, and the bytes the client
    /// put on the wire for them, headers and mask keys included.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketSendWireStatsTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/send-wire-stats");
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // Around the threshold.
        [TestCase(64, 0, 1)]
        [TestCase(64, 63, 1)]
        [TestCase(64, 64, 1)]
        [TestCase(64, 65, 2)]
        [TestCase(64, 192, 3)]
        // Both header lengths in one message: 126, 126 and 1 payload bytes.
        [TestCase(126, 253, 3)]
        // Around the payload length encodings (RFC 6455 section 5.2).
        [TestCase(100_000, 125, 1)]
        [TestCase(100_000, 126, 1)]
        [TestCase(100_000, 65_535, 1)]
        [TestCase(100_000, 65_536, 1)]
        public void Message_CountsTheFramesThePeerReceived(int threshold, int length, int expectedFrames)
        {
            AssertAsync.Run(async () =>
            {
                using var session = await Session.ConnectAsync(threshold).ConfigureAwait(false);
                byte[] payload = CreatePayload(length);

                await session.Connection.SendBinaryAsync(payload, CancellationToken.None).ConfigureAwait(false);

                session.AssertSent(expectedFrames);
                var received = await session.ReadMessageAsync().ConfigureAwait(false);
                Assert.AreEqual(expectedFrames, received.Frames);
                CollectionAssert.AreEqual(payload, received.Payload);
                Assert.AreEqual(1, session.Connection.Metrics.MessagesSent);

                await session.CloseAndAssertAsync("bye").ConfigureAwait(false);
            });
        }

        [TestCase(1, 1)]
        [TestCase(0, 1)]
        [TestCase(-1, 2)]
        public void CompressedMessage_CountsTheFramesThePeerReceived(int thresholdOffset, int expectedFrames)
        {
            AssertAsync.Run(async () =>
            {
                byte[] payload = CreatePayload(400);
                int compressedLength;
                using (var frames = await ClientWireCaptureStream.SendBinaryAsync(
                    payload,
                    fragmentationThreshold: 100_000,
                    new PerMessageDeflateOptions(compressionThreshold: 0)).ConfigureAwait(false))
                using (var reader = new WebSocketFrameReader(allowedRsvMask: 0x40, rejectMaskedServerFrames: false))
                using (var lease = await reader.ReadAsync(frames, false, CancellationToken.None).ConfigureAwait(false))
                {
                    Assert.IsTrue(lease.Frame.IsRsv1Set, "test premise: the message is compressed");
                    compressedLength = lease.Frame.Payload.Length;
                }

                Assert.AreNotEqual(payload.Length, compressedLength, "test premise");

                // The threshold applies to the compressed payload, below, at and above it.
                using var session = await Session.ConnectAsync(compressedLength + thresholdOffset, compressed: true)
                    .ConfigureAwait(false);
                await session.Connection.SendBinaryAsync(payload, CancellationToken.None).ConfigureAwait(false);

                session.AssertSent(expectedFrames);
                var received = await session.ReadMessageAsync().ConfigureAwait(false);
                Assert.AreEqual(expectedFrames, received.Frames);
                Assert.AreEqual(compressedLength, received.Payload.Length);

                var metrics = session.Connection.Metrics;
                Assert.AreEqual(compressedLength, metrics.CompressedBytesSent);
                Assert.AreEqual(payload.Length, metrics.UncompressedBytesSent);

                await session.CloseAndAssertAsync("bye").ConfigureAwait(false);
            });
        }

        [Test]
        public void PongBetweenFragments_IsCountedOnce_AndNotInTheMessage()
        {
            AssertAsync.Run(async () =>
            {
                using var session = await Session.ConnectAsync(threshold: 200).ConfigureAwait(false);
                var held = session.Wire.HoldNextFlush();
                var send = session.Connection.SendBinaryAsync(CreatePayload(500), CancellationToken.None);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(held, Guard, "The first fragment was not written.")
                    .ConfigureAwait(false);

                await session.Peer.SendFrameAsync(WebSocketOpcode.Ping, new byte[] { 1, 2, 3 }, fin: true)
                    .ConfigureAwait(false);
                await WebSocketCloseSemanticsTests.WaitUntilAsync(
                    () => session.Connection.ControlFramesWaitingForSendLock > 0,
                    "The Pong did not wait for the frame lock.").ConfigureAwait(false);
                session.Wire.ReleaseFlush();
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(send, Guard, "The send did not finish.")
                    .ConfigureAwait(false);

                // Three fragments and the Pong. The Pong was recorded under the frame lock the second fragment took.
                session.AssertSent(4);
                Assert.AreEqual(1, session.Connection.Metrics.MessagesSent);

                var opcodes = new List<WebSocketOpcode>();
                for (int i = 0; i < 4; i++)
                    opcodes.Add((await session.Peer.ReadFrameAsync(Guard).ConfigureAwait(false)).Opcode);
                CollectionAssert.AreEqual(
                    new[]
                    {
                        WebSocketOpcode.Binary, WebSocketOpcode.Pong, WebSocketOpcode.Continuation,
                        WebSocketOpcode.Continuation
                    },
                    opcodes);

                await session.CloseAndAssertAsync("bye").ConfigureAwait(false);
            });
        }

        [Test]
        public void KeepAlivePing_CountsTheFrameThePeerReceived()
        {
            AssertAsync.Run(async () =>
            {
                // No Pong and a long timeout: exactly one Ping goes out.
                using var session = await Session.ConnectAsync(
                    threshold: 200,
                    pingInterval: TimeSpan.FromMilliseconds(20)).ConfigureAwait(false);

                var ping = await session.Peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Ping, ping.Opcode);
                Assert.AreEqual(8, ping.Payload.Length);

                await session.CloseAndAssertAsync("bye", framesBefore: 1).ConfigureAwait(false);
            });
        }

        [Test]
        public void CloseWithTruncatedReason_CountsTheBytesThePeerReceived()
        {
            AssertAsync.Run(async () =>
            {
                using var session = await Session.ConnectAsync(threshold: 64).ConfigureAwait(false);

                // 200 UTF-8 bytes, cut to the 123 a Close frame has room for; one more would split a character.
                byte[] body = await session.CloseAndAssertAsync(new string('\u00e9', 100)).ConfigureAwait(false);
                Assert.AreEqual(2 + 122, body.Length);
            });
        }

        [Test]
        public void CloseReplyWithoutBody_CountsTheBytesThePeerReceived()
        {
            AssertAsync.Run(async () =>
            {
                using var session = await Session.ConnectAsync(threshold: 64).ConfigureAwait(false);
                await session.Peer.SendFrameAsync(WebSocketOpcode.Close, Array.Empty<byte>(), fin: true)
                    .ConfigureAwait(false);

                var reply = await session.Peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Close, reply.Opcode);
                Assert.AreEqual(0, reply.Payload.Length);

                await WebSocketCloseSemanticsTests.WaitUntilAsync(
                    () => session.Connection.State == WebSocketState.Closed,
                    "The connection did not close.").ConfigureAwait(false);
                session.AssertSent(1);
            });
        }

        // Pseudo-random over 16 symbols: compressible, yet far longer than a run would be.
        private static byte[] CreatePayload(int length)
        {
            var random = new Random(1133);
            var payload = new byte[length];
            for (int i = 0; i < length; i++)
                payload[i] = (byte)random.Next(16);

            return payload;
        }

        private readonly struct ReceivedMessage
        {
            public ReceivedMessage(int frames, byte[] payload)
            {
                Frames = frames;
                Payload = payload;
            }

            public int Frames { get; }
            public byte[] Payload { get; }
        }

        /// <summary>A connection with metrics, its peer, and the bytes written since the handshake.</summary>
        private sealed class Session : IDisposable
        {
            private Session(InMemoryWebSocketPeer peer, WebSocketConnection connection)
            {
                Peer = peer;
                Connection = connection;
            }

            public InMemoryWebSocketPeer Peer { get; }
            public WebSocketConnection Connection { get; }
            public ClientWireCaptureStream Wire { get; private set; }

            public static async Task<Session> ConnectAsync(
                int threshold,
                bool compressed = false,
                TimeSpan pingInterval = default)
            {
                Session session = null;
                bool keepAlive = pingInterval > TimeSpan.Zero;
                var peer = new InMemoryWebSocketPeer(inner => session.Wire = new ClientWireCaptureStream(inner))
                {
                    AnswerPings = !keepAlive
                };
                var options = WebSocketCloseSemanticsTests.CreateOptions();
                options.FragmentationThreshold = threshold;
                options.PingInterval = pingInterval;
                options.PongTimeout = Guard;
                if (compressed)
                {
                    options.WithCompression(new PerMessageDeflateOptions(compressionThreshold: 0));
                    peer.HandshakeExtensionsHeader = ClientWireCaptureStream.DeflateHeader;
                    peer.AllowedRsvMask = 0x40;
                }

                session = new Session(peer, new WebSocketConnection());
                try
                {
                    await session.Connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);
                    return session;
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }

            /// <summary>The metrics equal the bytes on the wire and <paramref name="frames"/> frames.</summary>
            public void AssertSent(int frames)
            {
                var metrics = Connection.Metrics;
                Assert.AreEqual(frames, metrics.FramesSent, "frames");
                Assert.AreEqual(Wire.FrameBytes, metrics.BytesSent, "bytes");
            }

            public async Task<ReceivedMessage> ReadMessageAsync()
            {
                var payload = new List<byte>();
                int frames = 0;
                bool final;
                do
                {
                    var frame = await Peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(frames == 0 ? WebSocketOpcode.Binary : WebSocketOpcode.Continuation, frame.Opcode);
                    payload.AddRange(frame.Payload);
                    final = frame.IsFinal;
                    frames++;
                }
                while (!final);

                return new ReceivedMessage(frames, payload.ToArray());
            }

            /// <summary>Closes and checks that the next frame, a Close, is the only one added to the metrics.</summary>
            public async Task<byte[]> CloseAndAssertAsync(string reason, int? framesBefore = null)
            {
                long before = framesBefore ?? Connection.Metrics.FramesSent;
                await Connection.CloseAsync(WebSocketCloseCode.NormalClosure, reason, CancellationToken.None)
                    .ConfigureAwait(false);

                var close = await Peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Close, close.Opcode);
                AssertSent((int)before + 1);
                Assert.AreEqual(0, Peer.FramingViolations);
                return close.Payload;
            }

            public void Dispose()
            {
                Connection.Dispose();
                Peer.Dispose();
            }
        }
    }
}
