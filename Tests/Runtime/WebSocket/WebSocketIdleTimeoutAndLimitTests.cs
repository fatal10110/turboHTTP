using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// IdleTimeout is enforced on its own timer, also with PingInterval zero, and closes with a 1001 Close frame
    /// before falling back to an abort (#1137). WithCompression's decompression limit is the MaxMessageSize in
    /// effect when the connection opens, not the one current when WithCompression was called (#1141).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketIdleTimeoutAndLimitTests
    {
        private const string DeflateResponse =
            "permessage-deflate; server_no_context_takeover; client_no_context_takeover";

        private static readonly Uri TestUri = new Uri("ws://localhost/idle");
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        [Test]
        public void IdleTimeout_WithPingIntervalZero_SendsGoingAwayCloseAndCloses()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.IdleTimeout = TimeSpan.FromMilliseconds(150);

                // A silent peer: only the idle path can finalize the connection, so the outcome is deterministic.
                using var peer = new InMemoryWebSocketPeer { ReplyToClose = false };
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    // No application message is sent or received: the idle timer must close the connection.
                    var frame = await peer.ReadFrameAsync(WaitTimeout).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, frame.Opcode, "Expected the idle-timeout Close frame.");
                    Assert.GreaterOrEqual(frame.Payload.Length, 2);
                    Assert.AreEqual(
                        (int)WebSocketCloseCode.GoingAway,
                        (frame.Payload[0] << 8) | frame.Payload[1],
                        "The idle Close must carry 1001 (Going Away).");

                    await WaitUntilAsync(() => connection.State == WebSocketState.Closed, "Never closed.")
                        .ConfigureAwait(false);

                    Assert.AreEqual(WebSocketCloseCode.GoingAway, connection.CloseStatus?.Code);
                    var terminal = connection.TerminalError as WebSocketException;
                    Assert.IsNotNull(terminal, "TerminalError: " + connection.TerminalError);
                    Assert.AreEqual(WebSocketError.ConnectionClosed, terminal.Error);
                    StringAssert.Contains("idle timeout", terminal.Message);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void IdleTimeout_CloseFrameCannotBeWritten_AbortsAfterCloseHandshakeTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.IdleTimeout = TimeSpan.FromMilliseconds(100);
                options.CloseHandshakeTimeout = TimeSpan.FromMilliseconds(200);

                StallingWriteStream stalling = null;
                using var peer = new InMemoryWebSocketPeer(inner => stalling = new StallingWriteStream(inner));
                var connection = new WebSocketConnection();
                try
                {
                    // The peer stops reading once the client starts its Close frame: the idle Close
                    // never reaches the wire. Armed from construction, so it does not race the timer.
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    await WaitUntilAsync(
                        () => connection.State == WebSocketState.Closed,
                        "A stalled idle Close was never aborted.").ConfigureAwait(false);

                    Assert.Greater(stalling.StalledWrites, 0, "The idle Close write was never attempted.");
                    Assert.AreEqual(WebSocketCloseCode.GoingAway, connection.CloseStatus?.Code);
                    var terminal = connection.TerminalError as WebSocketException;
                    Assert.IsNotNull(terminal, "TerminalError: " + connection.TerminalError);
                    Assert.AreEqual(WebSocketError.ConnectionClosed, terminal.Error);
                }
                finally
                {
                    // Abort first: a graceful dispose would wait on the stalled write if the assertions failed.
                    connection.Abort();
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void WithCompression_DecompressionLimitIsMaxMessageSizeAtConnectTime()
        {
            // Set before WithCompression.
            var before = new WebSocketConnectionOptions { MaxMessageSize = 2 * 1024 * 1024 }.WithCompression();
            Assert.AreEqual(2 * 1024 * 1024, CreatedDeflateLimit(before));

            // Raised after WithCompression.
            var raised = new WebSocketConnectionOptions { MaxMessageSize = 1024 }.WithCompression();
            raised.MaxMessageSize = 8 * 1024 * 1024;
            Assert.AreEqual(8 * 1024 * 1024, CreatedDeflateLimit(raised));

            // Lowered after WithRequiredCompression.
            var lowered = new WebSocketConnectionOptions().WithRequiredCompression();
            lowered.MaxMessageSize = 4096;
            Assert.AreEqual(4096, CreatedDeflateLimit(lowered));

            // A clone changed after the copy uses its own value.
            var clone = before.Clone();
            clone.MaxMessageSize = 64 * 1024;
            Assert.AreEqual(64 * 1024, CreatedDeflateLimit(clone));
            Assert.AreEqual(2 * 1024 * 1024, CreatedDeflateLimit(before));
        }

        [Test]
        public void ExplicitDeflateExtension_KeepsItsOwnLimit()
        {
            var options = new WebSocketConnectionOptions()
                .WithExtension(() => new PerMessageDeflateExtension(null, maxMessageSize: 64));
            options.MaxMessageSize = 8 * 1024 * 1024;

            Assert.AreEqual(64, CreatedDeflateLimit(options));
        }

        [Test]
        public void WithCompression_ThenMaxMessageSizeRaised_ReceivesMessageOverTheOldLimit()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.MaxMessageSize = 64;
                options.MaxFrameSize = 64;
                options.FragmentationThreshold = 64;
                options.WithCompression();

                // Raised after WithCompression: the extension must inflate up to the new limit.
                options.MaxMessageSize = 64 * 1024;
                options.MaxFrameSize = 64 * 1024;

                using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = DeflateResponse };
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    var text = new string('x', 4096);
                    await peer.SendRawAsync(BuildCompressedServerFrame(text)).ConfigureAwait(false);

                    using var timeout = new CancellationTokenSource(WaitTimeout);
                    using var message = await connection.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    Assert.AreEqual(text.Length, message.Length, "TerminalError: " + connection.TerminalError);
                    Assert.AreEqual(WebSocketState.Open, connection.State);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        private static int CreatedDeflateLimit(WebSocketConnectionOptions options)
        {
            var extensions = WebSocketConnection.CreateConnectionExtensions(options);
            try
            {
                Assert.AreEqual(1, extensions.Count);
                var deflate = extensions[0] as PerMessageDeflateExtension;
                Assert.IsNotNull(deflate);
                return deflate.MaxMessageSize;
            }
            finally
            {
                foreach (var extension in extensions)
                    extension.Dispose();
            }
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

        private static byte[] BuildCompressedServerFrame(string text)
        {
            var compressor = new PerMessageDeflateExtension(
                new PerMessageDeflateOptions(compressionThreshold: 0),
                maxMessageSize: 1024 * 1024);
            try
            {
                Assert.IsTrue(compressor.AcceptNegotiation(WebSocketExtensionParameters.Parse(DeflateResponse)));
                using var compressed = compressor.TransformOutbound(
                    Encoding.UTF8.GetBytes(text),
                    WebSocketOpcode.Binary,
                    out byte rsvBits);
                Assert.IsNotNull(compressed);

                // Unmasked server frame: FIN, the extension's RSV bits, opcode Binary (RFC 6455 section 5.2).
                var body = compressed.Memory.Span;
                Assert.Less(body.Length, 126, "The test frame uses the 7-bit payload length.");
                var frame = new byte[2 + body.Length];
                frame[0] = (byte)(0x80 | rsvBits | 0x02);
                frame[1] = (byte)body.Length;
                body.CopyTo(new Span<byte>(frame, 2, body.Length));
                return frame;
            }
            finally
            {
                compressor.Dispose();
            }
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, string message)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate())
            {
                if (deadline.Elapsed > WaitTimeout)
                    Assert.Fail(message);

                // Polling a state predicate under a deadline, not a sleep used as synchronization.
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// From the first write that starts a Close frame (opcode 0x8 in the first byte; the handshake
        /// starts with 'G'), every write never completes and ignores its token until the stream is disposed.
        /// </summary>
        private sealed class StallingWriteStream : Stream
        {
            private readonly Stream _inner;
            private readonly TaskCompletionSource<bool> _disposed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _stalled;
            private int _stalledWrites;

            public StallingWriteStream(Stream inner)
            {
                _inner = inner;
            }

            public int StalledWrites => Volatile.Read(ref _stalledWrites);

            private bool ShouldStall(byte firstByte, int count)
            {
                if (count > 0 && (firstByte & 0x0F) == 0x8)
                    Interlocked.Exchange(ref _stalled, 1);

                return Volatile.Read(ref _stalled) != 0;
            }

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return _inner.ReadAsync(buffer, offset, count, cancellationToken);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (ShouldStall(count > 0 ? buffer[offset] : (byte)0, count))
                    throw new NotSupportedException("Synchronous writes are not expected.");

                _inner.Write(buffer, offset, count);
            }

            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (ShouldStall(count > 0 ? buffer[offset] : (byte)0, count))
                {
                    await StallUntilDisposedAsync().ConfigureAwait(false);
                    return;
                }

                await _inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (ShouldStall(buffer.Length > 0 ? buffer.Span[0] : (byte)0, buffer.Length))
                {
                    await StallUntilDisposedAsync().ConfigureAwait(false);
                    return;
                }

                await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            public override void Flush() => _inner.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _disposed.TrySetResult(true);
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }

            private async Task StallUntilDisposedAsync()
            {
                Interlocked.Increment(ref _stalledWrites);
                await _disposed.Task.ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(StallingWriteStream));
            }
        }
    }
}
