using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// <see cref="ResilientWebSocketClient"/> ownership and reconnect decisions: a failed CloseAsync never orphans
    /// the live child (#1102), a child that finished connecting after a close or dispose is released instead of
    /// published (#1103), a 3xx handshake answer ends the reconnect loop with its status and Location (#1107),
    /// the default policy reconnects on 1012 and 1013 (#1158), and a superseded child's late metrics callback
    /// leaves the snapshot alone (#1554).
    /// </summary>
    [TestFixture]
    public sealed class ResilientWebSocketClientRaceTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/resilient-race");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // 1001 Going Away: a close code the default policy reconnects on.
        private static readonly byte[] GoingAwayPayload = { 0x03, 0xE9 };

        private const string RedirectLocation = "wss://moved.example/ws";

        [Test]
        public void CloseAsync_ReservedCode_FailsBeforeDetaching_ConnectionStaysOwned()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new RaceTransport();
                await using var client = new ResilientWebSocketClient(transport);
                int closed = 0;
                client.OnClosed += (_, __) => Interlocked.Increment(ref closed);

                await client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None)
                    .ConfigureAwait(false);

                var error = await CaptureAsync(() =>
                    client.CloseAsync(WebSocketCloseCode.AbnormalClosure, null, CancellationToken.None))
                    .ConfigureAwait(false);

                Assert.IsInstanceOf<WebSocketException>(error);
                Assert.AreEqual(WebSocketError.InvalidCloseCode, ((WebSocketException)error).Error);
                Assert.AreEqual(WebSocketState.Open, client.State, "The rejected close detached the connection.");
                Assert.AreEqual(0, Volatile.Read(ref closed), "The rejected close raised OnClosed.");

                // The connection is still the client's: it delivers, and a valid close ends it.
                await transport.Peer(0).SendTextAsync("still-owned").ConfigureAwait(false);
                var receive = client.ReceiveAsync(CancellationToken.None).AsTask();
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(receive, Guard,
                    "The connection stopped delivering after the rejected close.").ConfigureAwait(false);
                using (var message = receive.Result)
                    Assert.AreEqual("still-owned", message.Text);

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                    client.CloseAsync(WebSocketCloseCode.NormalClosure, null, CancellationToken.None), Guard,
                    "A valid close after the rejected one did not complete.").ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(transport.Peer(0).ReaderCompleted, Guard,
                    "The connection stayed open after the valid close.").ConfigureAwait(false);
                Assert.AreEqual(1, Volatile.Read(ref closed));
            });
        }

        [Test]
        public void CloseAsync_ChildCloseThrows_AbortsChild_AndSecondCloseDoesNotBlock()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new RaceTransport();
                await using var client = new ResilientWebSocketClient(transport);
                int closed = 0;
                client.OnClosed += (_, __) => Interlocked.Increment(ref closed);

                await client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None)
                    .ConfigureAwait(false);

                // A lone surrogate has no UTF-8 form: the code passes, the child's CloseAsync throws. It is built
                // at run time, not written as a literal: IL2CPP's string-literal encoding loses a lone surrogate,
                // so a "\uD800" literal arrives as an encodable reason and the child close succeeds (#1514, #1516).
                string loneSurrogate = new string((char)0xD800, 1);
                Assert.IsTrue(char.IsHighSurrogate(loneSurrogate[0]), "The reason lost its lone surrogate.");
                var error = await CaptureAsync(() =>
                    client.CloseAsync(WebSocketCloseCode.NormalClosure, loneSurrogate, CancellationToken.None))
                    .ConfigureAwait(false);
                Assert.IsInstanceOf<ArgumentException>(error);

                // The child was aborted, not orphaned: its transport is closed and its pump ended.
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(transport.Peer(0).ReaderCompleted, Guard,
                    "The child whose close failed is still connected without an owner.").ConfigureAwait(false);
                Assert.AreNotEqual(WebSocketState.Open, client.State);
                Assert.AreEqual(1, Volatile.Read(ref closed), "The failed close did not end the session once.");

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                    client.CloseAsync(WebSocketCloseCode.NormalClosure, null, CancellationToken.None), Guard,
                    "A second CloseAsync blocked on the pump of the child whose close failed.").ConfigureAwait(false);
                Assert.AreEqual(1, Volatile.Read(ref closed));
                Assert.AreEqual(1, transport.ConnectCount, "The failed close started a reconnect.");
            });
        }

        [Test]
        public void AbortDuringInitialConnect_ChildIsReleased_AndOnConnectedNeverFollowsOnClosed()
        {
            AssertAsync.Run(async () =>
            {
                var readStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseHandshake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var transport = new RaceTransport(inner =>
                    new HookedClientStream(inner, readStarted, releaseHandshake.Task, null));
                await using var client = new ResilientWebSocketClient(transport);
                var events = new ConcurrentQueue<string>();
                client.OnClosed += (_, __) => events.Enqueue("closed");
                client.OnConnected += () => events.Enqueue("connected");

                var connect = client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None);

                // The handshake request is on the wire and the child waits for the 101: Abort lands mid-connect.
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(readStarted.Task, Guard,
                    "The child never started reading the handshake response.").ConfigureAwait(false);
                client.Abort();
                releaseHandshake.SetResult(true);

                var error = await CaptureAsync(() => connect).ConfigureAwait(false);
                Assert.IsInstanceOf<OperationCanceledException>(error,
                    "ConnectAsync completed although Abort ended the session while it was connecting.");

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(transport.Peer(0).ReaderCompleted, Guard,
                    "The child that connected after Abort was published or leaked instead of released.")
                    .ConfigureAwait(false);
                CollectionAssert.AreEqual(new[] { "closed" }, events.ToArray());
                Assert.AreNotEqual(WebSocketState.Open, client.State);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AbortWhileConnectHandlerRuns_OnClosedFollowsTheHandler(bool reconnect)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new RaceTransport();
                await using var client = new ResilientWebSocketClient(transport);
                using var release = new ManualResetEventSlim(false);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var events = new ConcurrentQueue<string>();
                client.OnClosed += (_, __) =>
                {
                    events.Enqueue("closed");
                    closed.TrySetResult(true);
                };

                // The handler blocks its connect path until the test releases it: Abort runs entirely while it does.
                void BlockingHandler(string name)
                {
                    events.Enqueue(name);
                    entered.TrySetResult(true);
                    release.Wait(Guard);
                }

                try
                {
                    Task connected;
                    if (reconnect)
                    {
                        client.OnReconnected += () => BlockingHandler("reconnected");
                        await client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None)
                            .ConfigureAwait(false);
                        await transport.Peer(0).SendFrameAsync(WebSocketOpcode.Close, GoingAwayPayload, fin: true)
                            .ConfigureAwait(false);
                        connected = Task.CompletedTask;
                    }
                    else
                    {
                        client.OnConnected += () => BlockingHandler("connected");
                        connected = Task.Run(() =>
                            client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None));
                    }

                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(entered.Task, Guard,
                        "The connect event handler never ran.").ConfigureAwait(false);
                    client.Abort();

                    var name = reconnect ? "reconnected" : "connected";
                    CollectionAssert.AreEqual(new[] { name }, events.ToArray(),
                        "OnClosed ran while the connect event handler was still running.");

                    release.Set();
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(connected, Guard,
                        "ConnectAsync did not complete after the handler returned.").ConfigureAwait(false);
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(closed.Task, Guard,
                        "OnClosed was not raised after the handler returned.").ConfigureAwait(false);
                    CollectionAssert.AreEqual(new[] { name, "closed" }, events.ToArray());
                }
                finally
                {
                    release.Set();
                }
            });
        }

        [Test]
        public void DisposeAfterChildsFinalCancellationCheck_ChildIsReleased_AndNotPublished()
        {
            AssertAsync.Run(async () =>
            {
                ResilientWebSocketClient client = null;
                var syncField = typeof(ResilientWebSocketClient).GetField(
                    "_sync", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(syncField, "ResilientWebSocketClient._sync was renamed.");
                using var lockHeld = new ManualResetEventSlim(false);
                using var childPassedLastCheck = new ManualResetEventSlim(false);
                Task disposer = null;
                using var transport = new RaceTransport(inner =>
                {
                    // The client's lock is held from the child's transport connect on, so the finished child cannot
                    // be published. The child's receive loop issues its first read once the handshake passed its
                    // last cancellation check: dispose there, and only then let go of the lock.
                    disposer = Task.Run(() =>
                    {
                        lock (syncField.GetValue(client))
                        {
                            lockHeld.Set();
                            Assert.IsTrue(childPassedLastCheck.Wait(Guard), "The child's receive loop never read.");
                            client.Dispose();
                        }
                    });
                    Assert.IsTrue(lockHeld.Wait(Guard), "The client's lock was not taken.");
                    return new HookedClientStream(inner, null, null, childPassedLastCheck.Set);
                });
                client = new ResilientWebSocketClient(transport);
                try
                {
                    var events = new ConcurrentQueue<string>();
                    client.OnClosed += (_, __) => events.Enqueue("closed");
                    client.OnConnected += () => events.Enqueue("connected");

                    var error = await CaptureAsync(() =>
                        client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None))
                        .ConfigureAwait(false);

                    Assert.IsInstanceOf<OperationCanceledException>(error,
                        "ConnectAsync did not report that Dispose ended the connect.");
                    await disposer.ConfigureAwait(false);
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(transport.Peer(0).ReaderCompleted, Guard,
                        "The child that finished connecting after Dispose was never released.").ConfigureAwait(false);
                    CollectionAssert.AreEqual(new[] { "closed" }, events.ToArray());
                    Assert.AreEqual(WebSocketState.Closed, client.State);
                }
                finally
                {
                    client.Dispose();
                }
            });
        }

        [TestCase(-1)]
        [TestCase(5)]
        public void RedirectDuringReconnect_StopsLoop_AndReportsStatusAndLocation(int maxRetries)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new RaceTransport(redirectAfterFirstConnect: true);
                await using var client = new ResilientWebSocketClient(transport);

                int reconnecting = 0;
                client.OnReconnecting += (_, __) => Interlocked.Increment(ref reconnecting);
                var errors = new ConcurrentQueue<WebSocketException>();
                client.OnError += errors.Enqueue;
                var closed = new TaskCompletionSource<WebSocketCloseCode>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnClosed += (code, _) => closed.TrySetResult(code);

                await client.ConnectAsync(TestUri, CreateOptions(maxRetries), CancellationToken.None)
                    .ConfigureAwait(false);
                await transport.Peer(0).SendFrameAsync(WebSocketOpcode.Close, GoingAwayPayload, fin: true)
                    .ConfigureAwait(false);

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(closed.Task, Guard,
                    "The reconnect loop kept retrying a 301 instead of raising OnClosed.").ConfigureAwait(false);

                Assert.AreEqual(1, Volatile.Read(ref reconnecting), "The client retried after the 301.");
                Assert.AreEqual(2, transport.ConnectCount, "The client connected again after the 301.");
                var redirect = errors.SingleOrDefault(e => e.HandshakeStatusCode == 301);
                Assert.IsNotNull(redirect, "OnError did not report the 301 handshake answer.");
                Assert.AreEqual(WebSocketError.HandshakeFailed, redirect.Error);
                Assert.AreEqual(RedirectLocation, redirect.HandshakeLocation);
            });
        }

        [TestCase(300)]
        [TestCase(301)]
        [TestCase(302)]
        [TestCase(303)]
        [TestCase(307)]
        [TestCase(308)]
        public void IsPermanentConnectFailure_RedirectStatus_IsPermanent(int status)
        {
            var error = new WebSocketException(WebSocketError.HandshakeFailed, "redirect", null, status);

            Assert.IsTrue(ResilientWebSocketClient.IsPermanentConnectFailure(error));
            Assert.IsFalse(error.IsRetryable());
            Assert.IsNull(error.HandshakeLocation, "No handshake response, no Location.");
        }

        [TestCase(1001, true)]
        [TestCase(1006, true)]
        [TestCase(1011, true)]
        [TestCase(1012, true)]
        [TestCase(1013, true)]
        [TestCase(1000, false)]
        [TestCase(1002, false)]
        [TestCase(1003, false)]
        [TestCase(1007, false)]
        [TestCase(1008, false)]
        [TestCase(1009, false)]
        [TestCase(1010, false)]
        public void DefaultPolicy_ReconnectsOnTransientCloseCodes(int code, bool expected)
        {
            var closeCode = (WebSocketCloseCode)code;

            Assert.AreEqual(expected, WebSocketReconnectPolicy.Default.ShouldReconnect(1, closeCode));
            Assert.AreEqual(expected, new WebSocketReconnectPolicy(maxRetries: 2).ShouldReconnect(2, closeCode));

            // The normal retry budget applies: no attempt past MaxRetries for any code.
            Assert.IsFalse(new WebSocketReconnectPolicy(maxRetries: 2).ShouldReconnect(3, closeCode));
        }

        [TestCase(1012)]
        [TestCase(1013)]
        public void ResilientClient_ReconnectsAfterServiceRestartOrTryAgainLater(int code)
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new RaceTransport();
                await using var client = new ResilientWebSocketClient(transport);
                var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnReconnected += () => reconnected.TrySetResult(true);
                int closed = 0;
                client.OnClosed += (_, __) => Interlocked.Increment(ref closed);

                await client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None)
                    .ConfigureAwait(false);
                await transport.Peer(0).SendFrameAsync(
                    WebSocketOpcode.Close,
                    new[] { (byte)(code >> 8), (byte)(code & 0xFF) },
                    fin: true).ConfigureAwait(false);

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(reconnected.Task, Guard,
                    "The client did not reconnect after close code " + code + ".").ConfigureAwait(false);
                Assert.AreEqual(0, Volatile.Read(ref closed));
                Assert.AreEqual(2, transport.ConnectCount);
            });
        }

        [Test]
        public void StaleChildMetricsCallback_AfterConnectAsyncReset_LeavesMetricsAndHealthReset()
        {
            AssertAsync.Run(async () =>
            {
                // Every connect after the first answers 301: the second ConnectAsync resets the snapshot and
                // attaches no child, so Metrics and Health read the snapshot.
                using var transport = new RaceTransport(redirectAfterFirstConnect: true);
                await using var client = new ResilientWebSocketClient(transport);
                var forwarded = new ConcurrentQueue<long>();
                client.OnMetricsUpdated += metrics => forwarded.Enqueue(metrics.BytesSent);

                await client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None)
                    .ConfigureAwait(false);
                var stale = client.CurrentChild;
                Assert.IsNotNull(stale);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                    client.CloseAsync(WebSocketCloseCode.NormalClosure, null, CancellationToken.None), Guard,
                    "CloseAsync did not complete.").ConfigureAwait(false);

                var error = await CaptureAsync(() =>
                    client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None))
                    .ConfigureAwait(false);
                Assert.IsInstanceOf<WebSocketException>(error);
                Assert.IsNull(client.CurrentChild);
                AssertReset(client, "before the stale callbacks");

                // The released child's callbacks, already dispatched when it was unsubscribed, arrive late.
                client.HandleChildMetricsUpdated(stale, Uniform(StaleSentinel));
                client.HandleChildConnectionQualityChanged(stale, ConnectionQuality.Poor);

                AssertReset(client, "after the released child's late callbacks");
                CollectionAssert.Contains(forwarded.ToArray(), StaleSentinel,
                    "The late callback was not forwarded to OnMetricsUpdated.");
            });
        }

        [Test]
        public void StaleChildMetricsCallback_AfterReconnect_DoesNotOverwriteTheReplacementsSnapshot()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new RaceTransport();
                await using var client = new ResilientWebSocketClient(transport);
                var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnReconnected += () => reconnected.TrySetResult(true);

                await client.ConnectAsync(TestUri, CreateOptions(maxRetries: 3), CancellationToken.None)
                    .ConfigureAwait(false);
                var stale = client.CurrentChild;
                Assert.IsNotNull(stale);
                await transport.Peer(0).SendFrameAsync(WebSocketOpcode.Close, GoingAwayPayload, fin: true)
                    .ConfigureAwait(false);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(reconnected.Task, Guard,
                    "The client did not reconnect after 1001.").ConfigureAwait(false);
                var replacement = client.CurrentChild;
                Assert.IsNotNull(replacement);
                Assert.AreNotSame(stale, replacement);

                // The replaced child's late callback lands while the replacement is current; Abort then detaches
                // the replacement without publishing, so Metrics reads the snapshot the replacement left.
                client.HandleChildMetricsUpdated(stale, Uniform(StaleSentinel));
                client.Abort();

                Assert.IsNull(client.CurrentChild);
                Assert.AreNotEqual(StaleSentinel, client.Metrics.BytesSent,
                    "The replaced child's late callback overwrote the replacement's snapshot.");
            });
        }

        // A metrics value no real connection in these tests reaches.
        private const long StaleSentinel = 987654321;

        private static void AssertReset(ResilientWebSocketClient client, string when)
        {
            Assert.AreEqual(0, client.Metrics.BytesSent, "Metrics changed " + when + ".");
            Assert.AreEqual(TimeSpan.Zero, client.Metrics.LastActivityAge, "Metrics changed " + when + ".");
            Assert.AreEqual(ConnectionQuality.Unknown, client.Health.Quality, "Health changed " + when + ".");
            Assert.AreEqual(TimeSpan.Zero, client.Health.AverageRtt, "Health changed " + when + ".");
        }

        private static WebSocketMetrics Uniform(long value)
        {
            var ticks = TimeSpan.FromTicks(value);
            return new WebSocketMetrics(
                value, value, value, value, value, value, value, value, value, value, value, ticks, ticks);
        }

        private static async Task<Exception> CaptureAsync(Func<Task> action)
        {
            try
            {
                var task = action();
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(task, Guard, "The operation did not complete.")
                    .ConfigureAwait(false);
                await task.ConfigureAwait(false);
            }
            catch (AssertionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail("Expected the operation to throw.");
            return null;
        }

        private static WebSocketConnectionOptions CreateOptions(int maxRetries)
        {
            var delay = TimeSpan.FromMilliseconds(1);
            var options = new WebSocketConnectionOptions { PingInterval = TimeSpan.Zero }.AllowLoopbackCleartext();
            return options.WithReconnection(new WebSocketReconnectPolicy(
                maxRetries: maxRetries,
                initialDelay: delay,
                maxDelay: delay,
                backoffMultiplier: 1.0,
                jitterFactor: 0.0));
        }

        /// <summary>
        /// One in-memory peer per connect. With <c>redirectAfterFirstConnect</c> every connect after the first
        /// answers the handshake with a 301 and a Location instead.
        /// </summary>
        private sealed class RaceTransport : IWebSocketTransport
        {
            private readonly object _gate = new object();
            private readonly List<InMemoryWebSocketPeer> _peers = new List<InMemoryWebSocketPeer>();
            private readonly Func<Stream, Stream> _wrapFirstClientStream;
            private readonly bool _redirectAfterFirstConnect;
            private int _connects;

            public RaceTransport(Func<Stream, Stream> wrapFirstClientStream = null, bool redirectAfterFirstConnect = false)
            {
                _wrapFirstClientStream = wrapFirstClientStream;
                _redirectAfterFirstConnect = redirectAfterFirstConnect;
            }

            public int ConnectCount => Volatile.Read(ref _connects);

            public InMemoryWebSocketPeer Peer(int index)
            {
                lock (_gate)
                    return _peers[index];
            }

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                int index = Interlocked.Increment(ref _connects) - 1;
                if (index > 0 && _redirectAfterFirstConnect)
                {
                    var response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 301 Moved Permanently\r\n" +
                        "Location: " + RedirectLocation + "\r\n" +
                        "Content-Length: 0\r\n\r\n");
                    return Task.FromResult<Stream>(new ScriptedResponseStream(endWithEof: true, response));
                }

                var peer = new InMemoryWebSocketPeer(index == 0 ? _wrapFirstClientStream : null);
                lock (_gate)
                    _peers.Add(peer);
                return peer.ConnectAsync(uri, options, ct);
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    foreach (var peer in _peers)
                        peer.Dispose();
                    _peers.Clear();
                }
            }
        }

        /// <summary>
        /// Wraps the child's transport stream. The first read (the handshake response) can be held on a gate; the
        /// first read after the response head, the receive loop's, which the connection issues after the last
        /// cancellation check of its ConnectAsync, runs a hook synchronously (on the loop's pool thread, #1652).
        /// </summary>
        private sealed class HookedClientStream : Stream
        {
            private readonly Stream _inner;
            private readonly Task _firstReadGate;
            private readonly Action _afterHeadRead;
            private readonly TaskCompletionSource<bool> _firstReadStarted;
            private int _reads;
            private int _headMatch;
            private int _headSeen;
            private int _hookRan;

            public HookedClientStream(
                Stream inner,
                TaskCompletionSource<bool> firstReadStarted,
                Task firstReadGate,
                Action afterHeadRead)
            {
                _inner = inner;
                _firstReadStarted = firstReadStarted;
                _firstReadGate = firstReadGate;
                _afterHeadRead = afterHeadRead;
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

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await BeforeReadAsync().ConfigureAwait(false);
                int read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                Observe(new ReadOnlySpan<byte>(buffer, offset, read));
                return read;
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await BeforeReadAsync().ConfigureAwait(false);
                int read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                Observe(buffer.Span.Slice(0, read));
                return read;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.WriteAsync(buffer, offset, count, cancellationToken);

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                _inner.WriteAsync(buffer, cancellationToken);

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

            private async Task BeforeReadAsync()
            {
                if (Interlocked.Increment(ref _reads) == 1)
                {
                    _firstReadStarted?.TrySetResult(true);
                    if (_firstReadGate != null)
                        await _firstReadGate.ConfigureAwait(false);
                }

                if (_afterHeadRead != null && Volatile.Read(ref _headSeen) != 0 &&
                    Interlocked.Exchange(ref _hookRan, 1) == 0)
                {
                    _afterHeadRead();
                }
            }

            // Tracks the CRLFCRLF that ends the handshake response head.
            private void Observe(ReadOnlySpan<byte> bytes)
            {
                if (Volatile.Read(ref _headSeen) != 0)
                    return;

                for (int i = 0; i < bytes.Length; i++)
                {
                    byte expected = (_headMatch & 1) == 0 ? (byte)'\r' : (byte)'\n';
                    if (bytes[i] == expected)
                        _headMatch++;
                    else
                        _headMatch = bytes[i] == (byte)'\r' ? 1 : 0;

                    if (_headMatch == 4)
                    {
                        Volatile.Write(ref _headSeen, 1);
                        return;
                    }
                }
            }
        }
    }
}
