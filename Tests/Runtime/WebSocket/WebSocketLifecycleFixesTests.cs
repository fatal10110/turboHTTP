using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// WebSocketConnection lifecycle and ownership: a close that completes inside the connect (#1138), the
    /// published close status (#1126), the closing handshake behind a full receive queue (#1123), the receive
    /// backlog at abort, dispose and client close (#1117), the peer's status after a failed Close reply (#1127)
    /// and URI validation at the connect entry points (#1093).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketLifecycleFixesTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/lifecycle");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [SetUp]
        public void DrainFinalizers()
        {
            // The pool counters are process wide: finalizers of earlier tests must not shift a delta mid-test.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        // #1138: the receive loop runs to its end without waiting (Close frame and EOF right behind the 101), on the
        // pool (#1652), so FinalizeClose runs before, while or after ConnectAsync starts the timers. The timer
        // source must not outlive it in any of these orders.
        [Test]
        public void Connect_CloseAndEofBehind101_ReportsPeerStatus_AndReleasesTimerSource()
        {
            AssertAsync.Run(async () =>
            {
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 8);
                options.PingInterval = TimeSpan.FromSeconds(30);
                options.IdleTimeout = TimeSpan.FromSeconds(30);

                using var transport = new ScriptedTransport(CloseFrame(4001, "bye"));
                var connection = new WebSocketConnection();
                Exception error = null;
                connection.Error += (_, ex) => error = ex;
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.StateChanged += (_, state) =>
                {
                    if (state == WebSocketState.Closed)
                        closed.TrySetResult(true);
                };
                try
                {
                    await connection.ConnectAsync(TestUri, transport, options, CancellationToken.None)
                        .ConfigureAwait(false);
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                            closed.Task, TimeSpan.FromSeconds(10), "The connection did not close.")
                        .ConfigureAwait(false);

                    Assert.IsTrue(transport.Stream.EndOfStreamRead, "The receive loop did not reach EOF.");
                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual((WebSocketCloseCode)4001, connection.CloseStatus?.Code);
                    Assert.AreEqual("bye", connection.CloseStatus?.Reason);
                    Assert.IsNull(connection.TerminalError);
                    Assert.IsNull(error);
                    Assert.IsFalse(connection.KeepAliveSourceHeld,
                        "The keep-alive source created after the close was never released.");
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        // #1126: the close status is one immutable reference published whole; no separate flag and struct
        // that a reader on another thread could see torn.
        [Test]
        public void CloseStatus_IsPublishedAsOneImmutableHolder()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(WebSocketCloseCoordinator);

            Assert.IsNull(type.GetField("_hasCloseStatus", flags), "A separate has-status flag can be read torn.");
            foreach (var name in new[] { "_closeStatus", "_receivedCloseStatus" })
            {
                var field = type.GetField(name, flags);
                Assert.IsNotNull(field, name);
                Assert.IsFalse(field.FieldType.IsValueType, name + " must be a reference published whole.");
                foreach (var member in field.FieldType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    Assert.IsTrue(member.IsInitOnly, name + " holder field " + member.Name + " must be immutable.");
            }
        }

        // #1123: a full receive queue and a parked receive loop; CloseAsync must reach the peer's Close.
        [Test]
        public void CloseAsync_ReceiveLoopParkedOnFullQueue_CompletesWithPeerStatus()
        {
            AssertAsync.Run(async () =>
            {
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 1);
                options.CloseHandshakeTimeout = TimeSpan.FromSeconds(60);

                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                Exception error = null;
                connection.Error += (_, ex) => error = ex;
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    await peer.SendManyTextAsync(4).ConfigureAwait(false);
                    await WaitUntilAsync(() => connection.IsReceiveLoopParked, "The receive loop never parked.")
                        .ConfigureAwait(false);

                    var closeTask = connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);

                    // Far below the 60 s CloseHandshakeTimeout: the loop must not wait for a reader.
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(closeTask, Guard,
                        "CloseAsync waited for a reader of the full receive queue.").ConfigureAwait(false);

                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.NormalClosure, connection.CloseStatus?.Code);
                    Assert.IsNull(connection.TerminalError);
                    Assert.IsNull(error, "No Error is raised for a clean close: " + error);
                    Assert.Greater(connection.ClosingDiscardedMessages, 0, "Nothing was discarded.");

                    // What was queued before the close stays readable (#217).
                    using (var first = await connection.ReceiveAsync(CancellationToken.None).ConfigureAwait(false))
                        Assert.AreEqual("m0", first.Text);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        public enum BacklogCloser
        {
            Abort,
            Dispose,
            DisposeAsync
        }

        // #1117: messages left in the connection's queue return their pooled buffers.
        [TestCase(BacklogCloser.Abort)]
        [TestCase(BacklogCloser.Dispose)]
        [TestCase(BacklogCloser.DisposeAsync)]
        public void ConnectionClose_WithQueuedBacklog_ReturnsPooledBuffers(BacklogCloser closer)
        {
            AssertAsync.Run(async () =>
            {
                long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 8);

                var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    await peer.SendManyTextAsync(4).ConfigureAwait(false);
                    await WaitUntilAsync(() => connection.ReceiveQueueCount == 4, "The backlog was not queued.")
                        .ConfigureAwait(false);

                    switch (closer)
                    {
                        case BacklogCloser.Abort:
                            connection.Abort();
                            break;
                        case BacklogCloser.Dispose:
                            connection.Dispose();
                            break;
                        default:
                            await connection.DisposeAsync().ConfigureAwait(false);
                            break;
                    }

                    Assert.AreEqual(0, connection.ReceiveQueueCount, "The backlog was not drained.");
                }
                finally
                {
                    connection.Dispose();
                    peer.Dispose();
                }

                await WaitUntilAsync(
                    () => ByteArrayPool.GetDiagnostics().ActiveCount <= baseline,
                    "Pooled buffers are still outstanding.").ConfigureAwait(false);
            });
        }

        // #1117: a client closed with a backlog behind its pull queue: what the client queue holds stays readable,
        // the rest (the connection's hand-off and anything parked) returns its buffers.
        [Test]
        public void ClientCloseAsync_WithBacklog_ReturnsPooledBuffers()
        {
            AssertAsync.Run(async () =>
            {
                long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 2);
                options.CloseHandshakeTimeout = TimeSpan.FromSeconds(60);

                var peer = new InMemoryWebSocketPeer();
                var client = new WebSocketClient(peer);
                try
                {
                    await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

                    // Pull mode: two in the client queue, one held by the pump, one in the connection's hand-off,
                    // the rest behind the parked receive loop.
                    await peer.SendManyTextAsync(8).ConfigureAwait(false);
                    var connection = GetConnection(client);
                    await WaitUntilAsync(() => connection.ReceiveQueueCount == 1, "The hand-off queue never filled.")
                        .ConfigureAwait(false);

                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                        client.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None),
                        Guard,
                        "CloseAsync did not complete.").ConfigureAwait(false);

                    Assert.AreEqual(0, connection.ReceiveQueueCount, "The hand-off queue was not drained.");

                    // Read what the client queue kept, then the closed error.
                    while (true)
                    {
                        WebSocketMessage message;
                        try
                        {
                            message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (WebSocketException)
                        {
                            break;
                        }

                        message.Dispose();
                    }

                    await WaitUntilAsync(
                        () => ByteArrayPool.GetDiagnostics().ActiveCount <= baseline,
                        "Pooled buffers are still outstanding.").ConfigureAwait(false);
                }
                finally
                {
                    client.Dispose();
                    peer.Dispose();
                }
            });
        }

        // #1127 (RFC 6455 section 7.1.5): the peer resets right after its Close, so the reply write fails. The
        // close code is the one the peer sent and no Error is raised.
        [Test]
        public void PeerClose_ReplyWriteFails_KeepsPeerStatus_NoError()
        {
            AssertAsync.Run(async () =>
            {
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 8);

                FailingWriteStream failing = null;
                using var peer = new InMemoryWebSocketPeer(inner => failing = new FailingWriteStream(inner));
                var connection = new WebSocketConnection();
                Exception error = null;
                connection.Error += (_, ex) => error = ex;
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    failing.FailWrites();
                    await peer.SendFrameAsync(WebSocketOpcode.Close, ClosePayload(4002, "gone"), fin: true)
                        .ConfigureAwait(false);

                    await WaitUntilAsync(() => connection.State == WebSocketState.Closed, "The connection did not close.")
                        .ConfigureAwait(false);

                    Assert.Greater(failing.FailedWrites, 0, "The reply write never failed.");
                    Assert.AreEqual((WebSocketCloseCode)4002, connection.CloseStatus?.Code);
                    Assert.AreEqual("gone", connection.CloseStatus?.Reason);
                    Assert.IsNull(connection.TerminalError, "TerminalError: " + connection.TerminalError);
                    Assert.IsNull(error, "A failed Close reply raised Error: " + error);
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        // #1093 (RFC 6455 section 3): rejected before the Connecting transition, any event or the transport.
        [TestCase("https://example.com/socket")]
        [TestCase("/socket")]
        public void ConnectionConnect_InvalidUri_ThrowsArgumentException_BeforeAnyStateChange(string text)
        {
            AssertAsync.Run(async () =>
            {
                var uri = new Uri(text, UriKind.RelativeOrAbsolute);
                using var transport = new CountingTransport();
                var connection = new WebSocketConnection();
                int events = 0;
                connection.StateChanged += (_, __) => events++;
                connection.Error += (_, __) => events++;
                try
                {
                    await ExpectArgumentExceptionAsync(() =>
                        connection.ConnectAsync(uri, transport, null, CancellationToken.None)).ConfigureAwait(false);

                    Assert.AreEqual(WebSocketState.None, connection.State);
                    Assert.AreEqual(0, events, "No StateChanged or Error is raised.");
                    Assert.AreEqual(0, transport.Connects, "The transport is not called.");
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        [TestCase("https://example.com/socket")]
        [TestCase("/socket")]
        public void ClientConnect_InvalidUri_ThrowsArgumentException_BeforeAnyStateChange(string text)
        {
            AssertAsync.Run(async () =>
            {
                var uri = new Uri(text, UriKind.RelativeOrAbsolute);
                using var transport = new CountingTransport();
                using var client = new WebSocketClient(transport);
                using var resilient = new ResilientWebSocketClient(transport);
                int events = 0;
                client.OnError += _ => events++;
                client.OnClosed += (_, __) => events++;
                resilient.OnError += _ => events++;
                resilient.OnClosed += (_, __) => events++;

                await ExpectArgumentExceptionAsync(() => client.ConnectAsync(uri, CancellationToken.None))
                    .ConfigureAwait(false);
                await ExpectArgumentExceptionAsync(() => resilient.ConnectAsync(uri, CancellationToken.None))
                    .ConfigureAwait(false);

                Assert.AreEqual(WebSocketState.None, client.State);
                Assert.AreEqual(WebSocketState.None, resilient.State);
                Assert.AreEqual(0, events, "No OnError or OnClosed is raised.");
                Assert.AreEqual(0, transport.Connects, "The transport is not called.");
            });
        }

        private static async Task ExpectArgumentExceptionAsync(Func<Task> connect)
        {
            Exception failure = null;
            try
            {
                await connect().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Assert.IsNotNull(failure, "ConnectAsync accepted the URI.");
            Assert.IsInstanceOf<ArgumentException>(failure, failure.ToString());
        }

        private static WebSocketConnection GetConnection(WebSocketClient client)
        {
            var field = typeof(WebSocketClient).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "WebSocketClient._connection");
            return (WebSocketConnection)field.GetValue(client);
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string message)
        {
            // A bounded poll on a condition, never a fixed delay before an assertion.
            var deadline = DateTime.UtcNow + Guard;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail(message);
                await Task.Delay(5).ConfigureAwait(false);
            }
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

        private static byte[] CloseFrame(int code, string reason)
        {
            var payload = ClosePayload(code, reason);
            var frame = new byte[2 + payload.Length];
            frame[0] = 0x88; // FIN + Close, unmasked (server to client)
            frame[1] = (byte)payload.Length;
            Buffer.BlockCopy(payload, 0, frame, 2, payload.Length);
            return frame;
        }

        /// <summary>Hands out one <see cref="ScriptedStream"/>; every call completes synchronously.</summary>
        private sealed class ScriptedTransport : IWebSocketTransport
        {
            public ScriptedTransport(byte[] framesAfterHandshake)
            {
                Stream = new ScriptedStream(framesAfterHandshake);
            }

            public ScriptedStream Stream { get; }

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                return Task.FromResult<Stream>(Stream);
            }

            public void Dispose()
            {
                Stream.Dispose();
            }
        }

        /// <summary>
        /// Answers the upgrade request with a 101 followed by the given frames and then EOF, all from completed
        /// reads, so the connection's receive loop runs to its end inside the connect.
        /// </summary>
        private sealed class ScriptedStream : Stream
        {
            private readonly byte[] _frames;
            private readonly StringBuilder _request = new StringBuilder();
            private byte[] _script;
            private int _position;
            private int _eofReads;

            public ScriptedStream(byte[] frames)
            {
                _frames = frames;
            }

            public bool EndOfStreamRead => Volatile.Read(ref _eofReads) > 0;

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_script == null)
                    _script = BuildScript();

                int available = _script.Length - _position;
                if (available <= 0)
                {
                    Interlocked.Increment(ref _eofReads);
                    return 0;
                }

                int n = Math.Min(available, count);
                Buffer.BlockCopy(_script, _position, buffer, offset, n);
                _position += n;
                return n;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                return Task.FromResult(Read(buffer, offset, count));
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (_script == null)
                    _request.Append(Encoding.ASCII.GetString(buffer, offset, count));
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Write(buffer, offset, count);
                return Task.CompletedTask;
            }

            public override void Flush()
            {
            }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            private byte[] BuildScript()
            {
                string key = null;
                foreach (var line in _request.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None))
                {
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                        key = line.Substring("Sec-WebSocket-Key:".Length).Trim();
                }

                Assert.IsNotNull(key, "The upgrade request was not written before the first read.");
                var response = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Sec-WebSocket-Accept: " + WebSocketConstants.ComputeAcceptKey(key) + "\r\n" +
                    "\r\n");
                var script = new byte[response.Length + _frames.Length];
                Buffer.BlockCopy(response, 0, script, 0, response.Length);
                Buffer.BlockCopy(_frames, 0, script, response.Length, _frames.Length);
                return script;
            }
        }

        /// <summary>Passes everything through until <see cref="FailWrites"/>; then every write fails like a reset.</summary>
        private sealed class FailingWriteStream : Stream
        {
            private readonly Stream _inner;
            private int _fail;
            private int _failedWrites;

            public FailingWriteStream(Stream inner)
            {
                _inner = inner;
            }

            public int FailedWrites => Volatile.Read(ref _failedWrites);

            public void FailWrites() => Volatile.Write(ref _fail, 1);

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
                => _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override void Write(byte[] buffer, int offset, int count)
            {
                ThrowIfFailing();
                _inner.Write(buffer, offset, count);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ThrowIfFailing();
                return _inner.WriteAsync(buffer, offset, count, cancellationToken);
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                ThrowIfFailing();
                return _inner.WriteAsync(buffer, cancellationToken);
            }

            public override void Flush() => _inner.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();

                base.Dispose(disposing);
            }

            private void ThrowIfFailing()
            {
                if (Volatile.Read(ref _fail) == 0)
                    return;

                Interlocked.Increment(ref _failedWrites);
                throw new IOException("Connection reset by peer.");
            }
        }

        /// <summary>Counts connect calls; never opens a stream.</summary>
        private sealed class CountingTransport : IWebSocketTransport
        {
            private int _connects;

            public int Connects => Volatile.Read(ref _connects);

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                Interlocked.Increment(ref _connects);
                return Task.FromException<Stream>(new IOException("The transport must not be called."));
            }

            public void Dispose()
            {
            }
        }
    }
}
