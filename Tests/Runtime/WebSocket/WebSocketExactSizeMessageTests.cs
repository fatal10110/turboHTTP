using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1096: a fragmented message whose array is allocated at its exact size, because a pooled one would break the
    /// memory bound, is delivered like any other and its array never goes to the pool.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketExactSizeMessageTests
    {
        private const int MessageSize = 4097;
        private static readonly Uri TestUri = new Uri("ws://localhost/exact-size");

        // Guard only: it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [Test]
        public void ExactSizeMessage_IsDeliveredAndNotReturnedToThePool([Values] bool takeArray)
        {
            AssertAsync.Run(async () =>
            {
                var payload = AsciiPattern();
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                try
                {
                    await connection.ConnectAsync(
                        TestUri, peer, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None);
                    await peer.SendRawAsync(ScriptedReceiveStream.FragmentedMessage(payload, 1000));

                    using var guard = new CancellationTokenSource(Guard);
                    var message = await connection.ReceiveAsync(guard.Token);
                    Assert.IsTrue(message.Data.Span.SequenceEqual(payload), "the payload differs");
                    Assert.IsTrue(MemoryMarshal.TryGetArray(message.Data, out var data));
                    Assert.AreEqual(MessageSize, data.Array.Length, "the array has the exact size");

                    if (takeArray)
                        Assert.AreSame(data.Array, message.TakeArray(), "an exact-size array is handed over, not copied");
                    else
                        message.Dispose();
                }
                finally
                {
                    await connection.DisposeAsync();
                }

                AssertPoolBalanced(baseline);
            });
        }

        [Test]
        public void ExactSizeTextWithInvalidUtf8_FailsAndIsNotReturnedToThePool()
        {
            AssertAsync.Run(async () =>
            {
                var payload = AsciiPattern();
                payload[MessageSize - 1] = 0xFF;
                var wire = ScriptedReceiveStream.FragmentedMessage(payload, 1000);
                wire[0] = 0x01; // A text message instead of a binary one.

                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                try
                {
                    await connection.ConnectAsync(
                        TestUri, peer, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None);
                    await peer.SendRawAsync(wire);
                    Assert.IsTrue(SpinWait.SpinUntil(() => connection.State == WebSocketState.Closed, Guard), "not closed");
                }
                finally
                {
                    await connection.DisposeAsync();
                }

                AssertPoolBalanced(baseline);
            });
        }

        // The mask key goes on across the arrays a fragment is spread over (RFC 6455 section 5.3).
        [Test]
        public void MaskedFragments_SpreadOverSeveralArrays_AreUnmasked([Values(1, 5, 30, 1000, 4096)] int fragmentSize)
        {
            AssertAsync.Run(async () =>
            {
                var payload = AsciiPattern();
                var mask = new byte[] { 0x11, 0x22, 0x33, 0x44 };
                using var wire = new MemoryStream();
                for (int offset = 0; offset < payload.Length; offset += fragmentSize)
                {
                    int count = Math.Min(fragmentSize, payload.Length - offset);
                    bool isFinal = offset + count == payload.Length;
                    wire.WriteByte((byte)((offset == 0 ? 0x02 : 0x00) | (isFinal ? 0x80 : 0)));
                    if (count < 126)
                    {
                        wire.WriteByte((byte)(0x80 | count));
                    }
                    else
                    {
                        wire.WriteByte(0x80 | 126);
                        wire.WriteByte((byte)(count >> 8));
                        wire.WriteByte((byte)count);
                    }

                    wire.Write(mask, 0, mask.Length);
                    for (int i = 0; i < count; i++)
                        wire.WriteByte((byte)(payload[offset + i] ^ mask[i % 4]));
                }

                wire.Position = 0;
                using var reader = new WebSocketFrameReader(rejectMaskedServerFrames: false);
                var assembler = new MessageAssembler(maxFragmentCount: MessageSize);
                WebSocketAssembledMessage message;
                while (!assembler.TryAssemble(await reader.ReadAsync(wire, assembler, CancellationToken.None), out message))
                {
                }

                using (message)
                    Assert.IsTrue(message.Payload.Span.SequenceEqual(payload), "the payload differs");
            });
        }

        private static void AssertPoolBalanced(long baseline)
        {
            // A returned array that was never rented would leave the count below the baseline.
            Assert.IsTrue(
                SpinWait.SpinUntil(() => ByteArrayPool.GetDiagnostics().ActiveCount == baseline, Guard),
                "pooled arrays outstanding: " + (ByteArrayPool.GetDiagnostics().ActiveCount - baseline));
        }

        private static byte[] AsciiPattern()
        {
            var bytes = new byte[MessageSize];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)('0' + i % 71);

            return bytes;
        }
    }
}
