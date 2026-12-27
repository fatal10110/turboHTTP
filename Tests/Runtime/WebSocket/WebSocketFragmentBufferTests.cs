using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1096: the fragments of a message are read into a few arrays that grow under MaxMessageSize. The limits are checked
    /// on the fragment's header, before memory grows, and pooled arrays go back once however the message ends.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketFragmentBufferTests
    {
        private const byte FirstFragment = 0x02;
        private const byte Continuation = 0x00;
        private const byte LastFragment = 0x80;
        private const byte Ping = 0x89;

        private static readonly Uri TestUri = new Uri("ws://localhost/fragment-buffer");

        // Guard only: it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [Test]
        public void DefaultOptions_4MiBMessageIn4KiBFragments_Delivered()
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(WebSocketConstants.DefaultMaxMessageSize);
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(
                        TestUri, peer, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None);
                    await peer.SendRawAsync(ScriptedReceiveStream.FragmentedMessage(payload, 4096));

                    using var guard = new CancellationTokenSource(Guard);
                    using var message = await connection.ReceiveAsync(guard.Token);
                    Assert.IsTrue(message.Data.Span.SequenceEqual(payload), "the payload differs");
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            });
        }

        [Test]
        public void Fragments_AreReadIntoAFewArrays([Values(1, 125, 4096, 40000)] int fragmentSize)
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(Math.Min(100000, fragmentSize * 1000));
                using var stream = new MemoryStream(ScriptedReceiveStream.FragmentedMessage(payload, fragmentSize));
                using var reader = new WebSocketFrameReader();
                var assembler = new MessageAssembler();

                var before = ByteArrayPool.GetDiagnostics();
                using (var message = await ReadMessageAsync(reader, stream, assembler))
                {
                    Assert.AreEqual(WebSocketOpcode.Binary, message.Opcode);
                    Assert.IsTrue(message.Payload.Span.SequenceEqual(payload), "the payload differs");
                }

                reader.Dispose();
                var after = ByteArrayPool.GetDiagnostics();

                // The receive buffer, and a few arrays per doubling at most up to 128 KiB.
                Assert.LessOrEqual(after.RentCount - before.RentCount, 1 + 18, "rents");
                Assert.AreEqual(before.ActiveCount, after.ActiveCount, "pooled arrays outstanding");
            });
        }

        // RFC 6455 section 5.4: control frames may be injected between fragments, and a fragment may be empty.
        [Test]
        public void MaskedAndEmptyFragmentsWithPingsBetween_AssembleTheSameBytes()
        {
            AssertAsync.Run(async () =>
            {
                using var stream = new MemoryStream();
                await AppendMaskedAsync(stream, FirstFragment, Array.Empty<byte>());
                await AppendMaskedAsync(stream, Continuation, new byte[] { 1, 2, 3 });
                await AppendMaskedAsync(stream, Ping, new byte[] { 9, 9 });
                await AppendMaskedAsync(stream, Continuation, Array.Empty<byte>());
                await AppendMaskedAsync(stream, Continuation, new byte[] { 4, 5, 6, 7, 8 });
                await AppendMaskedAsync(stream, LastFragment, new byte[] { 9 });
                stream.Position = 0;

                using var reader = new WebSocketFrameReader(rejectMaskedServerFrames: false);
                var assembler = new MessageAssembler();
                using (var ping = await ReadMessageAsync(reader, stream, assembler))
                {
                    Assert.AreEqual(WebSocketOpcode.Ping, ping.Opcode);
                    CollectionAssert.AreEqual(new byte[] { 9, 9 }, ping.Payload.ToArray());
                }

                using var message = await ReadMessageAsync(reader, stream, assembler);
                Assert.AreEqual(WebSocketOpcode.Binary, message.Opcode);
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, message.Payload.ToArray());
            });
        }

        [Test]
        public void OnlyEmptyFragments_AssembleAnEmptyMessage()
        {
            AssertAsync.Run(async () =>
            {
                using var stream = new MemoryStream(new byte[] { FirstFragment, 0, Continuation, 0, LastFragment, 0 });
                using var reader = new WebSocketFrameReader();
                var assembler = new MessageAssembler();

                using var message = await ReadMessageAsync(reader, stream, assembler);
                Assert.AreEqual(0, message.PayloadLength);
                Assert.IsFalse(assembler.FragmentedMessageInProgress);
            });
        }

        public enum Limit
        {
            MessageSize,
            FragmentCount
        }

        [Test]
        public void FragmentOverALimit_IsRejectedOnItsHeaderBeforeTheBufferGrows([Values] Limit limit)
        {
            AssertAsync.Run(async () =>
            {
                // The offending fragment is a header without a payload: reading on would fail with an IOException.
                using var wire = new MemoryStream();
                ScriptedReceiveStream.AppendFrame(wire, FirstFragment, Pattern(600), 0, 600);
                wire.Write(new byte[] { LastFragment, 126, 600 >> 8, 600 & 0xFF }, 0, 4);
                wire.Position = 0;

                var start = ByteArrayPool.GetDiagnostics();
                using var reader = new WebSocketFrameReader();
                var assembler = limit == Limit.MessageSize
                    ? new MessageAssembler(maxMessageSize: 1199)
                    : new MessageAssembler(maxFragmentCount: 1);
                Assert.IsFalse(assembler.TryAssemble(await reader.ReadAsync(wire, assembler, CancellationToken.None), out _));

                var before = ByteArrayPool.GetDiagnostics();
                var ex = AssertAsync.ThrowsAsync<WebSocketProtocolException>(
                    () => reader.ReadAsync(wire, assembler, CancellationToken.None).AsTask());
                var after = ByteArrayPool.GetDiagnostics();

                Assert.AreEqual(WebSocketCloseCode.MessageTooBig, ex.CloseCode);
                Assert.AreEqual(
                    limit == Limit.MessageSize ? WebSocketError.MessageTooLarge : WebSocketError.ProtocolViolation,
                    ex.Error);
                Assert.AreEqual(before.RentCount, after.RentCount, "rents for the rejected fragment");
                Assert.IsFalse(assembler.FragmentedMessageInProgress);

                reader.Dispose();
                assembler.Reset();
                AssertBalanced(start);
            });
        }

        [Test]
        public void EndOfStreamInsideAFragment_ResetReturnsTheBufferOnce()
        {
            var wire = ScriptedReceiveStream.FragmentedMessage(Pattern(30000), 10000);
            using var stream = new MemoryStream(wire, 0, 15000);
            var start = ByteArrayPool.GetDiagnostics();
            using var reader = new WebSocketFrameReader();
            var assembler = new MessageAssembler();

            AssertAsync.ThrowsAsync<IOException>(() => ReadMessageAsync(reader, stream, assembler));

            reader.Dispose();
            assembler.Reset();
            assembler.Reset();
            AssertBalanced(start);
        }

        [Test]
        public void LeaseStillHeld_FailsTheNextRead()
        {
            AssertAsync.Run(async () =>
            {
                using var stream = new MemoryStream(new byte[] { 0x82, 1, 7, 0x82, 1, 8 });
                using var reader = new WebSocketFrameReader();
                using (await reader.ReadAsync(stream, false, CancellationToken.None))
                {
                    AssertAsync.ThrowsAsync<InvalidOperationException>(
                        () => reader.ReadAsync(stream, false, CancellationToken.None).AsTask());
                }

                using var next = await reader.ReadAsync(stream, false, CancellationToken.None);
                CollectionAssert.AreEqual(new byte[] { 8 }, next.Frame.Payload.ToArray());
            });
        }

        public enum ConnectionEnd
        {
            Close,
            Abort,
            DisposeAsync,
            PeerEof,
            ProtocolError
        }

        [Test]
        public void ConnectionEndInsideAFragmentedMessage_ReturnsTheBuffer([Values] ConnectionEnd end)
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

                    // A whole message, a whole fragment and half of the next one, in one write: once the message is
                    // received the loop goes on to the pending read inside the second fragment.
                    using (var wire = new MemoryStream())
                    {
                        ScriptedReceiveStream.AppendFrame(wire, 0x82, Pattern(10), 0, 10);
                        var fragments = ScriptedReceiveStream.FragmentedMessage(Pattern(3000), 1000);
                        wire.Write(fragments, 0, 1500);
                        await peer.SendRawAsync(wire.ToArray());
                    }

                    using (var guard = new CancellationTokenSource(Guard))
                    using (await connection.ReceiveAsync(guard.Token))
                    {
                    }

                    Assert.IsTrue(SpinWait.SpinUntil(() => peer.ClientReadPending, Guard), "no read inside the fragment");
                    switch (end)
                    {
                        case ConnectionEnd.Close:
                            // The rest of the fragment first, so the peer's Close reply is a frame of its own between
                            // the fragments.
                            await peer.SendRawAsync(new byte[508]);
                            await connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);
                            break;
                        case ConnectionEnd.Abort:
                            connection.Abort();
                            break;
                        case ConnectionEnd.DisposeAsync:
                            await connection.DisposeAsync();
                            break;
                        case ConnectionEnd.PeerEof:
                            peer.CloseTransport();
                            break;
                        default:
                            // The rest of the fragment, then a new data frame inside the message.
                            await peer.SendRawAsync(new byte[508]);
                            await peer.SendRawAsync(new byte[] { 0x82, 0 });
                            break;
                    }

                    Assert.IsTrue(SpinWait.SpinUntil(() => connection.State == WebSocketState.Closed, Guard), "not closed");
                }
                finally
                {
                    connection.Dispose();
                    peer.Dispose();
                }

                Assert.IsTrue(
                    SpinWait.SpinUntil(() => ByteArrayPool.GetDiagnostics().ActiveCount <= baseline, Guard),
                    "pooled arrays outstanding: " + (ByteArrayPool.GetDiagnostics().ActiveCount - baseline));
            });
        }

        private static void AssertBalanced(ByteArrayPoolDiagnostics start)
        {
            var end = ByteArrayPool.GetDiagnostics();
            Assert.Greater(end.RentCount, start.RentCount, "test premise: pooled arrays were rented");
            Assert.AreEqual(end.RentCount - start.RentCount, end.ReturnCount - start.ReturnCount, "returns");
        }

        private static async Task<WebSocketAssembledMessage> ReadMessageAsync(
            WebSocketFrameReader reader,
            Stream stream,
            MessageAssembler assembler)
        {
            while (true)
            {
                var lease = await reader.ReadAsync(stream, assembler, CancellationToken.None);
                Assert.IsNotNull(lease, "unexpected end of stream");
                if (assembler.TryAssemble(lease, out var message))
                    return message;
            }
        }

        /// <summary>One masked frame with a payload of up to 125 bytes.</summary>
        private static Task AppendMaskedAsync(Stream stream, byte firstByte, byte[] payload)
        {
            var mask = new byte[] { 0x11, 0x22, 0x33, 0x44 };
            var frame = new byte[6 + payload.Length];
            frame[0] = firstByte;
            frame[1] = (byte)(0x80 | payload.Length);
            Buffer.BlockCopy(mask, 0, frame, 2, 4);
            for (int i = 0; i < payload.Length; i++)
                frame[6 + i] = (byte)(payload[i] ^ mask[i % 4]);

            return stream.WriteAsync(frame, 0, frame.Length);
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
