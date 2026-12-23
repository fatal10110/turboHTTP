using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Closing-handshake edge cases (RFC 6455 sections 5.5.1, 7.1.1, 7.1.5 and 7.4.1): a reason the Close frame
    /// cannot encode is rejected before any state change (#1121), a zero CloseHandshakeTimeout means no limit on
    /// every path and DisposeAsync takes its budget from the option (#1122), a transport closed without a Close
    /// frame is an abnormal 1006 closure (#1124), and a compressed message that does not inflate closes with
    /// 1007 while every receive-path limit keeps its specific error (#1125).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketCloseEdgeTests
    {
        private const string DeflateResponse =
            "permessage-deflate; server_no_context_takeover; client_no_context_takeover";

        private static readonly Uri TestUri = new Uri("ws://localhost/close-edge");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [TestCase(true)]
        [TestCase(false)]
        public void CloseAsync_ReasonNotUtf8Encodable_ThrowsBeforeStateChange_ThenValidCloseCompletes(bool highSurrogate)
        {
            // Built at run time: a lone surrogate does not survive an attribute argument's UTF-8 encoding.
            string reason = "bad " + (highSurrogate ? '\uD800' : '\uDC00') + " reason";

            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(), CancellationToken.None)
                        .ConfigureAwait(false);

                    AssertAsync.ThrowsAsync<ArgumentException>(
                        () => connection.CloseAsync(WebSocketCloseCode.NormalClosure, reason, CancellationToken.None));
                    Assert.AreEqual(WebSocketState.Open, connection.State, "The rejected reason changed the state.");
                    Assert.IsNull(connection.CloseStatus);

                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                        connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None),
                        Guard,
                        "The valid CloseAsync did not complete.").ConfigureAwait(false);

                    var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, frame.Opcode);
                    Assert.AreEqual(1000, (frame.Payload[0] << 8) | frame.Payload[1]);
                    Assert.AreEqual("bye", Encoding.UTF8.GetString(frame.Payload, 2, frame.Payload.Length - 2));

                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.NormalClosure, connection.CloseStatus?.Code);
                    Assert.IsNull(connection.TerminalError);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void CloseAsync_LoneSurrogatePastTruncationPoint_IsRejected()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(), CancellationToken.None)
                        .ConfigureAwait(false);

                    // The same check as the WebSocketCloseStatus constructor: the whole reason must be encodable,
                    // even the part the 123-byte limit would cut off. The surrogate comes from a string
                    // constructor call, not a literal: IL2CPP's string-literal encoding loses a lone surrogate,
                    // and Roslyn folds a constant char in a concatenation into a literal (#1514).
                    AssertAsync.ThrowsAsync<ArgumentException>(
                        () => connection.CloseAsync(
                            WebSocketCloseCode.NormalClosure,
                            new string('a', 200) + new string((char)0xD800, 1),
                            CancellationToken.None));
                    Assert.AreEqual(WebSocketState.Open, connection.State);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void CloseAsync_LongValidReason_IsTruncatedTo123Bytes()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(), CancellationToken.None)
                        .ConfigureAwait(false);

                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                        connection.CloseAsync(WebSocketCloseCode.NormalClosure, new string('a', 200), CancellationToken.None),
                        Guard,
                        "CloseAsync did not complete.").ConfigureAwait(false);

                    // RFC 6455 section 5.5.1: a control frame payload is at most 125 bytes, 2 of them the code.
                    var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, frame.Opcode);
                    Assert.AreEqual(125, frame.Payload.Length);
                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void CloseAsync_ZeroCloseHandshakeTimeout_WaitsForThePeersClose()
        {
            AssertAsync.Run(async () =>
            {
                // The peer answers by hand below, after the window in which the old code had already aborted.
                using var peer = new InMemoryWebSocketPeer { ReplyToClose = false };
                var options = CreateOptions();
                options.CloseHandshakeTimeout = TimeSpan.Zero;

                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    var closeTask = connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);
                    var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, frame.Opcode);

                    // Zero is no limit (#1122), as on the peer-initiated path, not "abort at once":
                    // CloseHandshakeLimit_ZeroIsNoLimit pins that no timer is armed. Here the peer, its Close still
                    // owed, sends a message: an aborted connection would not deliver it.
                    await peer.SendTextAsync("still open").ConfigureAwait(false);
                    using (var receiveCts = new CancellationTokenSource(Guard))
                    using (var message = await connection.ReceiveAsync(receiveCts.Token).ConfigureAwait(false))
                        Assert.AreEqual("still open", message.Text);
                    Assert.IsFalse(closeTask.IsCompleted, "CloseAsync gave up although zero means no limit.");
                    Assert.AreEqual(WebSocketState.Closing, connection.State);

                    await peer.SendFrameAsync(WebSocketOpcode.Close, frame.Payload, fin: true).ConfigureAwait(false);
                    peer.CloseTransport();

                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(closeTask, Guard,
                        "CloseAsync did not complete after the peer's Close.").ConfigureAwait(false);
                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.NormalClosure, connection.CloseStatus?.Code);
                    Assert.IsNull(connection.TerminalError);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void PeerClose_ZeroCloseHandshakeTimeout_WaitsForServerToCloseTransport()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer { CloseTransportAfterCloseHandshake = false };
                var options = CreateOptions();
                options.CloseHandshakeTimeout = TimeSpan.Zero;

                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    await peer.SendFrameAsync(WebSocketOpcode.Close, ClosePayload(1001, "away"), fin: true)
                        .ConfigureAwait(false);

                    var reply = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, reply.Opcode);
                    Assert.AreEqual(1001, (reply.Payload[0] << 8) | reply.Payload[1]);

                    // Zero is no limit on this path too (#1122): the client waits for the server's FIN like a
                    // local close does, instead of closing TCP first right after its reply.
                    await WebSocketCloseSemanticsTests.WaitForServerFinWaitAsync(connection, peer).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketState.Closing, connection.State,
                        "The client closed the transport before the server did.");

                    peer.CloseTransport();

                    await WaitUntilAsync(() => connection.State == WebSocketState.Closed,
                        "The client did not close after the server's FIN.").ConfigureAwait(false);
                    Assert.AreEqual(WebSocketCloseCode.GoingAway, connection.CloseStatus?.Code);
                    Assert.AreEqual("away", connection.CloseStatus?.Reason);
                    Assert.IsNull(connection.TerminalError);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void CloseHandshakeLimit_ZeroIsNoLimit()
        {
            var options = CreateOptions();

            options.CloseHandshakeTimeout = TimeSpan.FromSeconds(3);
            Assert.AreEqual(TimeSpan.FromSeconds(3), WebSocketConnection.GetCloseHandshakeLimit(options));

            // CancellationTokenSource.CancelAfter(TimeSpan.Zero) would cancel at once; infinite never does (#1122).
            options.CloseHandshakeTimeout = TimeSpan.Zero;
            Assert.AreEqual(Timeout.InfiniteTimeSpan, WebSocketConnection.GetCloseHandshakeLimit(options));
        }

        [Test]
        public void DisposeCloseBudget_IsCloseHandshakeTimeout_AndDefaultWhenZero()
        {
            var options = CreateOptions();

            options.CloseHandshakeTimeout = TimeSpan.FromSeconds(3);
            Assert.AreEqual(TimeSpan.FromSeconds(3), WebSocketConnection.GetDisposeCloseBudget(options));

            options.CloseHandshakeTimeout = TimeSpan.FromMilliseconds(250);
            Assert.AreEqual(TimeSpan.FromMilliseconds(250), WebSocketConnection.GetDisposeCloseBudget(options));

            // Zero is no limit for CloseAsync, but disposal never waits on a silent peer indefinitely.
            options.CloseHandshakeTimeout = TimeSpan.Zero;
            Assert.AreEqual(
                WebSocketConstants.DefaultCloseHandshakeTimeout,
                WebSocketConnection.GetDisposeCloseBudget(options));
        }

        [Test]
        public void CloseAsync_ServerClosesTransportWithoutCloseFrame_Reports1006()
        {
            AssertAsync.Run(async () =>
            {
                // The silent peer records the client's Close and neither replies nor closes the transport.
                using var peer = new InMemoryWebSocketPeer { ReplyToClose = false };
                await using var client = new WebSocketClient(peer);
                var closed = new TaskCompletionSource<WebSocketCloseCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnClosed += (code, _) => closed.TrySetResult(code);

                var options = CreateOptions();
                options.CloseHandshakeTimeout = TimeSpan.FromSeconds(60);
                await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

                var closeTask = client.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);
                var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Close, frame.Opcode);

                // TCP closes with no Close frame from the server: RFC 6455 section 7.1.5 makes the close code 1006.
                peer.CloseTransport();

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(closeTask, Guard,
                    "CloseAsync did not complete after the transport closed.").ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(closed.Task, Guard,
                    "OnClosed was not raised.").ConfigureAwait(false);

                Assert.AreEqual(WebSocketCloseCode.AbnormalClosure, closed.Task.Result);
                Assert.AreEqual(WebSocketState.Closed, client.State);
            });
        }

        [Test]
        public void CloseAsync_ConnectionServerClosesTransportWithoutCloseFrame_FinalizesAbnormally()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer { ReplyToClose = false };
                var options = CreateOptions();
                options.CloseHandshakeTimeout = TimeSpan.FromSeconds(60);

                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    var closeTask = connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);
                    var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, frame.Opcode);

                    peer.CloseTransport();

                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(closeTask, Guard,
                        "CloseAsync did not complete after the transport closed.").ConfigureAwait(false);

                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.AbnormalClosure, connection.CloseStatus?.Code);
                    var terminal = connection.TerminalError as WebSocketException;
                    Assert.IsNotNull(terminal, "TerminalError: " + connection.TerminalError);
                    Assert.AreEqual(WebSocketError.ConnectionClosed, terminal.Error);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void PeerClose_ThenTransportClose_ReportsThePeersStatus()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(), CancellationToken.None)
                        .ConfigureAwait(false);

                    await peer.SendFrameAsync(WebSocketOpcode.Close, ClosePayload(1001, "away"), fin: true)
                        .ConfigureAwait(false);
                    var reply = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, reply.Opcode);

                    // A Close frame was received, so the EOF that follows keeps the peer's status.
                    peer.CloseTransport();

                    await WaitUntilAsync(() => connection.State == WebSocketState.Closed,
                        "The client did not close after the server's FIN.").ConfigureAwait(false);
                    Assert.AreEqual(WebSocketCloseCode.GoingAway, connection.CloseStatus?.Code);
                    Assert.AreEqual("away", connection.CloseStatus?.Reason);
                    Assert.IsNull(connection.TerminalError);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [Test]
        public void CorruptCompressedMessage_ClosesWith1007_AndKeepsDecompressionFailed()
        {
            // RSV1 set (permessage-deflate) with a deflate block of the reserved type 11: it cannot inflate.
            var frame = new byte[] { 0x80 | 0x40 | 0x02, 5, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
            RunReceiveFailure(
                CreateDeflateOptions(),
                DeflateResponse,
                frame,
                WebSocketCloseCode.InvalidPayload,
                WebSocketError.DecompressionFailed);
        }

        [Test]
        public void InvalidUtf8Text_ClosesWith1007_AndKeepsInvalidUtf8()
        {
            RunReceiveFailure(
                CreateOptions(),
                null,
                new byte[] { 0x81, 2, 0xC3, 0x28 },
                WebSocketCloseCode.InvalidPayload,
                WebSocketError.InvalidUtf8);
        }

        [Test]
        public void MessageOverMaxMessageSize_ClosesWith1009_AndKeepsMessageTooLarge()
        {
            var options = CreateOptions();
            options.MaxMessageSize = 64;
            options.MaxFrameSize = 64;
            options.FragmentationThreshold = 64;

            RunReceiveFailure(
                options,
                null,
                BuildServerFrame(0x82, 100),
                WebSocketCloseCode.MessageTooBig,
                WebSocketError.MessageTooLarge);
        }

        [Test]
        public void FrameOverMaxFrameSize_ClosesWith1009_AndKeepsFrameTooLarge()
        {
            var options = CreateOptions();
            options.MaxMessageSize = 1024;
            options.MaxFrameSize = 32;
            options.FragmentationThreshold = 32;

            RunReceiveFailure(
                options,
                null,
                BuildServerFrame(0x82, 50),
                WebSocketCloseCode.MessageTooBig,
                WebSocketError.FrameTooLarge);
        }

        private static void RunReceiveFailure(
            WebSocketConnectionOptions options,
            string extensionsHeader,
            byte[] serverFrame,
            WebSocketCloseCode expectedCode,
            WebSocketError expectedError)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = extensionsHeader };
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    await peer.SendRawAsync(serverFrame).ConfigureAwait(false);

                    // RFC 6455 section 7.4.1: the client's Close carries the code for the failure.
                    var close = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, close.Opcode);
                    Assert.AreEqual((int)expectedCode, (close.Payload[0] << 8) | close.Payload[1]);

                    await WaitUntilAsync(() => connection.State == WebSocketState.Closed,
                        "The connection did not close.").ConfigureAwait(false);
                    Assert.AreEqual(expectedCode, connection.CloseStatus?.Code);
                    var terminal = connection.TerminalError as WebSocketException;
                    Assert.IsNotNull(terminal, "TerminalError: " + connection.TerminalError);
                    Assert.AreEqual(expectedError, terminal.Error);
                    Assert.AreEqual(expectedCode, terminal.CloseCode);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                CloseHandshakeTimeout = TimeSpan.FromSeconds(2),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero
            }.AllowLoopbackCleartext();
        }

        private static WebSocketConnectionOptions CreateDeflateOptions()
        {
            return CreateOptions().WithExtension(() => new PerMessageDeflateExtension(
                new PerMessageDeflateOptions(compressionThreshold: 0),
                maxMessageSize: 1024));
        }

        private static byte[] BuildServerFrame(byte firstByte, int payloadLength)
        {
            // Unmasked server frame with the 7-bit length form (RFC 6455 section 5.2).
            Assert.Less(payloadLength, 126);
            var frame = new byte[2 + payloadLength];
            frame[0] = firstByte;
            frame[1] = (byte)payloadLength;
            for (int i = 2; i < frame.Length; i++)
                frame[i] = (byte)'x';
            return frame;
        }

        private static byte[] ClosePayload(int code, string reason)
        {
            var reasonBytes = Encoding.UTF8.GetBytes(reason);
            var payload = new byte[2 + reasonBytes.Length];
            payload[0] = (byte)(code >> 8);
            payload[1] = (byte)code;
            Buffer.BlockCopy(reasonBytes, 0, payload, 2, reasonBytes.Length);
            return payload;
        }

        private static Task WaitUntilAsync(Func<bool> condition, string message)
        {
            return WebSocketCloseSemanticsTests.WaitUntilAsync(condition, message);
        }
    }
}
