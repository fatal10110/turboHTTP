using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// <see cref="WebSocketConnection.CloseAsync"/> and <see cref="WebSocketConnection.DisposeAsync"/> stay within
    /// their budgets when the Close frame write stalls on TCP backpressure and ignores its token: the expired budget
    /// aborts the connection (RFC 6455 section 7.1.1), which faults the write (#1374).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketCloseStallTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/close-stall");

        // A hang guard only: every bound under test is far shorter.
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        [Test]
        public void CloseAsync_CloseWriteStalled_AbortsAtCloseHandshakeTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.CloseHandshakeTimeout = TimeSpan.FromMilliseconds(200);

                StallingWriteStream stalling = null;
                using var peer = new InMemoryWebSocketPeer(inner => stalling = new StallingWriteStream(inner));
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    stalling.Stall();
                    var closeTask = connection.CloseAsync(
                        WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);

                    await AssertCompletesAsync(closeTask, "CloseAsync behind a stalled Close write")
                        .ConfigureAwait(false);
                    await closeTask.ConfigureAwait(false);

                    Assert.Greater(stalling.StalledWrites, 0, "The Close write never stalled.");
                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.AbnormalClosure, connection.CloseStatus?.Code);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void CloseAsync_CallerCanceledWhileCloseWriteStalled_AbortsAndThrowsCanceled()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();

                StallingWriteStream stalling = null;
                using var peer = new InMemoryWebSocketPeer(inner => stalling = new StallingWriteStream(inner));
                var connection = new WebSocketConnection();
                using var cts = new CancellationTokenSource();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    stalling.Stall();
                    var closeTask = connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", cts.Token);
                    await WaitUntilAsync(() => stalling.StalledWrites > 0, "The Close write never stalled.")
                        .ConfigureAwait(false);

                    cts.Cancel();

                    await AssertCompletesAsync(closeTask, "canceled CloseAsync behind a stalled Close write")
                        .ConfigureAwait(false);
                    try
                    {
                        await closeTask.ConfigureAwait(false);
                        Assert.Fail("A canceled CloseAsync completed without an OperationCanceledException.");
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected (#86): the canceled close aborts and rethrows.
                    }

                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.AbnormalClosure, connection.CloseStatus?.Code);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void DisposeAsync_CloseWriteStalled_AbortsAtDisposeBudget()
        {
            AssertAsync.Run(async () =>
            {
                // DisposeAsync's budget is CloseHandshakeTimeout (#1122), well inside the hang guard.
                var options = CreateOptions();
                options.CloseHandshakeTimeout = TimeSpan.FromSeconds(1);

                StallingWriteStream stalling = null;
                using var peer = new InMemoryWebSocketPeer(inner => stalling = new StallingWriteStream(inner));
                var connection = new WebSocketConnection();
                await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                    .ConfigureAwait(false);

                stalling.Stall();
                var disposeTask = connection.DisposeAsync().AsTask();

                await AssertCompletesAsync(disposeTask, "DisposeAsync behind a stalled Close write")
                    .ConfigureAwait(false);
                await disposeTask.ConfigureAwait(false);

                Assert.Greater(stalling.StalledWrites, 0, "The Close write never stalled.");
                Assert.AreEqual(WebSocketState.Closed, connection.State);
                Assert.AreEqual(WebSocketCloseCode.AbnormalClosure, connection.CloseStatus?.Code);
            });
        }

        [Test]
        public void PeerClose_ReplyWriteStalled_AbortsAtCloseHandshakeTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.CloseHandshakeTimeout = TimeSpan.FromMilliseconds(200);

                StallingWriteStream stalling = null;
                using var peer = new InMemoryWebSocketPeer(inner => stalling = new StallingWriteStream(inner));
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    // The receive loop's reply Close stalls; a CloseAsync then finds the Close already sent and
                    // the peer's Close already received, and waits only for the receive loop to end.
                    stalling.Stall();
                    await peer.SendFrameAsync(WebSocketOpcode.Close, new byte[] { 0x03, 0xE8 }, fin: true)
                        .ConfigureAwait(false);
                    await WaitUntilAsync(() => stalling.StalledWrites > 0, "The reply Close write never stalled.")
                        .ConfigureAwait(false);

                    var closeTask = connection.CloseAsync(
                        WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None);

                    await AssertCompletesAsync(closeTask, "CloseAsync behind a stalled reply Close write")
                        .ConfigureAwait(false);
                    await closeTask.ConfigureAwait(false);

                    // The stalled reply is still aborted at the timeout (#1374), but the peer's Close was received:
                    // RFC 6455 section 7.1.5 makes its 1000 the close code, not 1006, and no error is recorded (#1127).
                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.NormalClosure, connection.CloseStatus?.Code);
                    Assert.IsNull(connection.TerminalError);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                CloseHandshakeTimeout = TimeSpan.FromSeconds(30),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero
            }.AllowLoopbackCleartext();
        }

        private static async Task AssertCompletesAsync(Task task, string what)
        {
            var finished = await Task.WhenAny(task, Task.Delay(WaitTimeout)).ConfigureAwait(false);
            Assert.AreSame(task, finished, "The " + what + " never completed.");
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
        /// Client stream whose writes, once <see cref="Stall"/> is called, never complete and ignore their token
        /// (a socket send blocked on a zero TCP window); disposing the stream faults them.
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

            public void Stall() => Interlocked.Exchange(ref _stalled, 1);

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
                if (Volatile.Read(ref _stalled) != 0)
                    throw new NotSupportedException("Synchronous writes are not expected.");

                _inner.Write(buffer, offset, count);
            }

            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (Volatile.Read(ref _stalled) != 0)
                {
                    await StallUntilDisposedAsync().ConfigureAwait(false);
                    return;
                }

                await _inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Volatile.Read(ref _stalled) != 0)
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
