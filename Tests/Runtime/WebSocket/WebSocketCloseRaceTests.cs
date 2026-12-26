using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1133: whichever paths end a connection at once, it is finalized once: one Closed event, at most one Error, one
    /// close status that later calls do not change, and no timer source left behind.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketCloseRaceTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/close-race");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        private const int Iterations = 25;
        private const int PeerCode = 4001;

        public enum LocalCloser
        {
            CloseAsync,
            Abort,
            Dispose,
            DisposeAsync
        }

        [Test]
        public void PeerClose_RacingLocalClose_FinalizesOnce([Values] LocalCloser closer)
        {
            AssertAsync.Run(async () =>
            {
                for (int iteration = 0; iteration < Iterations; iteration++)
                {
                    using var peer = new InMemoryWebSocketPeer();
                    var connection = new WebSocketConnection();
                    var events = new CloseEvents(connection);
                    try
                    {
                        var options = new WebSocketConnectionOptions
                        {
                            AllowCleartext = true,
                            PingInterval = TimeSpan.FromMinutes(1),
                            IdleTimeout = TimeSpan.FromMinutes(5)
                        };
                        await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None).ConfigureAwait(false);

                        var go = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var peerClose = SendPeerCloseAsync(peer, go.Task);
                        var localClose = CloseLocallyAsync(connection, closer, go.Task);
                        go.SetResult(true);

                        await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                            Task.WhenAll(peerClose, localClose, events.Closed), Guard,
                            "The connection did not close.").ConfigureAwait(false);

                        Assert.AreEqual(WebSocketState.Closed, connection.State);
                        var status = connection.CloseStatus;
                        Assert.IsTrue(status.HasValue);

                        // 1006 is the only status that comes with an error: a received Close is a clean end (#1127).
                        bool abnormal = status.Value.Code == WebSocketCloseCode.AbnormalClosure;
                        Assert.AreEqual(abnormal, connection.TerminalError != null, "Code " + status.Value.Code);
                        Assert.AreEqual(abnormal ? 1 : 0, events.ErrorCount);
                        Assert.IsFalse(connection.KeepAliveSourceHeld, "The timer source was not released.");

                        connection.FinalizeClose(
                            new WebSocketCloseStatus(WebSocketCloseCode.GoingAway, "late"),
                            new InvalidOperationException("late"));
                        connection.Dispose();

                        Assert.AreEqual(1, events.ClosedCount);
                        Assert.AreEqual(abnormal ? 1 : 0, events.ErrorCount);
                        Assert.AreEqual(status.Value.Code, connection.CloseStatus.Value.Code);
                        Assert.AreEqual(status.Value.Reason, connection.CloseStatus.Value.Reason);
                    }
                    finally
                    {
                        connection.Dispose();
                    }
                }
            });
        }

        [Test]
        public void FinalizeClose_SecondCall_ChangesNothing()
        {
            var connection = new WebSocketConnection();
            var events = new CloseEvents(connection);
            var first = new WebSocketException(WebSocketError.ConnectionClosed, "first");

            connection.FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), first);
            connection.FinalizeClose(
                new WebSocketCloseStatus(WebSocketCloseCode.NormalClosure),
                new WebSocketException(WebSocketError.ConnectionClosed, "second"));

            Assert.AreEqual(1, events.ClosedCount);
            Assert.AreEqual(1, events.ErrorCount);
            Assert.AreSame(first, connection.TerminalError);
            Assert.AreEqual(WebSocketCloseCode.AbnormalClosure, connection.CloseStatus.Value.Code);
        }

        private static async Task SendPeerCloseAsync(InMemoryWebSocketPeer peer, Task go)
        {
            await go.ConfigureAwait(false);
            var payload = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(payload, PeerCode);
            try
            {
                await peer.SendFrameAsync(WebSocketOpcode.Close, payload, fin: true).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The local side won and the transport is gone.
            }
        }

        private static async Task CloseLocallyAsync(WebSocketConnection connection, LocalCloser closer, Task go)
        {
            await go.ConfigureAwait(false);
            switch (closer)
            {
                case LocalCloser.CloseAsync:
                    await connection.CloseAsync(WebSocketCloseCode.NormalClosure, "local", CancellationToken.None)
                        .ConfigureAwait(false);
                    break;
                case LocalCloser.Abort:
                    connection.Abort();
                    break;
                case LocalCloser.Dispose:
                    connection.Dispose();
                    break;
                case LocalCloser.DisposeAsync:
                    await connection.DisposeAsync().ConfigureAwait(false);
                    break;
            }
        }

        private sealed class CloseEvents
        {
            private readonly TaskCompletionSource<bool> _closed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _closedCount;
            private int _errorCount;

            public CloseEvents(WebSocketConnection connection)
            {
                connection.Error += (_, __) => Interlocked.Increment(ref _errorCount);
                connection.StateChanged += (_, state) =>
                {
                    if (state != WebSocketState.Closed)
                        return;

                    Interlocked.Increment(ref _closedCount);
                    _closed.TrySetResult(true);
                };
            }

            public Task Closed => _closed.Task;

            public int ClosedCount => Volatile.Read(ref _closedCount);

            public int ErrorCount => Volatile.Read(ref _errorCount);
        }
    }
}
