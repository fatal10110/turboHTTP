using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #890: every server frame type reaches the client in reads capped by a schedule (1 byte, primes, seeded),
    /// so the 2-14 byte base header (RFC 6455 section 5.2), its 16- and 64-bit extended lengths and the payload
    /// are each split across reads, as TCP may segment them. The HTTP upgrade response is split the same way.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketSplitReadTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/split-read");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

        [Test]
        public void DataFrames_TextBinaryAndExtendedLengths_ArriveWholeUnderSplitReads(
            [Values] Http2FrameCodecSplitReadTests.Schedule schedule)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer(clientReads: Http2FrameCodecSplitReadTests.Create(schedule));
                using var client = new WebSocketClient(peer);
                using var cts = new CancellationTokenSource(Guard);
                await client.ConnectAsync(TestUri, new WebSocketConnectionOptions().AllowLoopbackCleartext(), cts.Token);

                var medium = Pattern(300);    // 16-bit extended length (126)
                var large = Pattern(70000);   // 64-bit extended length (127)
                await peer.SendTextAsync("hello");
                await peer.SendFrameAsync(WebSocketOpcode.Binary, medium, fin: true);
                await peer.SendFrameAsync(WebSocketOpcode.Binary, large, fin: true);

                using (var text = await client.ReceiveAsync(cts.Token))
                {
                    Assert.AreEqual(WebSocketMessageType.Text, text.Type);
                    Assert.AreEqual("hello", text.Text);
                }

                using (var binary = await client.ReceiveAsync(cts.Token))
                    AssertPayload(medium, binary, "16-bit length");

                using (var binary = await client.ReceiveAsync(cts.Token))
                    AssertPayload(large, binary, "64-bit length");
            }, Guard);
        }

        [Test]
        public void ContinuationPingPongAndClose_AreHandledUnderSplitReads(
            [Values] Http2FrameCodecSplitReadTests.Schedule schedule)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer(clientReads: Http2FrameCodecSplitReadTests.Create(schedule));
                using var client = new WebSocketClient(peer);
                using var cts = new CancellationTokenSource(Guard);
                var closed = new TaskCompletionSource<WebSocketCloseCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnClosed += (code, _) => closed.TrySetResult(code);
                await client.ConnectAsync(TestUri, new WebSocketConnectionOptions().AllowLoopbackCleartext(), cts.Token);

                // Text, then continuation, then a final continuation; a Ping and an unsolicited Pong between the
                // fragments (control frames may interleave, RFC 6455 section 5.4).
                await peer.SendFrameAsync(WebSocketOpcode.Text, Encoding.UTF8.GetBytes("frag"), fin: false);
                await peer.SendFrameAsync(WebSocketOpcode.Ping, Encoding.UTF8.GetBytes("are-you-there"), fin: true);
                await peer.SendFrameAsync(WebSocketOpcode.Continuation, Encoding.UTF8.GetBytes("ment"), fin: false);
                await peer.SendFrameAsync(WebSocketOpcode.Pong, Encoding.UTF8.GetBytes("unsolicited"), fin: true);
                await peer.SendFrameAsync(WebSocketOpcode.Continuation, Encoding.UTF8.GetBytes("ed"), fin: true);

                using (var message = await client.ReceiveAsync(cts.Token))
                    Assert.AreEqual("fragmented", message.Text, "the fragments reassemble across split reads");

                // The Ping's payload came back in the client's Pong (RFC 6455 section 5.5.3).
                var pong = await peer.ReadFrameAsync(Guard);
                Assert.AreEqual(WebSocketOpcode.Pong, pong.Opcode);
                Assert.AreEqual("are-you-there", Encoding.UTF8.GetString(pong.Payload));

                // Close 4001 "bye": the client sees the peer's code.
                await peer.SendFrameAsync(WebSocketOpcode.Close, new byte[] { 0x0F, 0xA1, (byte)'b', (byte)'y', (byte)'e' }, fin: true);
                var first = await Task.WhenAny(closed.Task, Task.Delay(Guard));
                Assert.AreSame(closed.Task, first, "the peer's Close frame was not processed");
                Assert.AreEqual((WebSocketCloseCode)4001, await closed.Task);
            }, Guard);
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(i * 7 + (i >> 8));
            return bytes;
        }

        private static void AssertPayload(byte[] expected, WebSocketMessage message, string what)
        {
            Assert.AreEqual(WebSocketMessageType.Binary, message.Type, what);
            var actual = message.Data.Span;
            Assert.AreEqual(expected.Length, actual.Length, what + ": length");
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != actual[i])
                    Assert.Fail(what + ": payload byte " + i + " differs");
            }
        }
    }
}
