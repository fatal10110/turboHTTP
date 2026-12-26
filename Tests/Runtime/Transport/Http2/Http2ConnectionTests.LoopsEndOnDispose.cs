using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    // #1719: after Dispose every background loop ends, whatever it waits for, and only then the pooled buffers go
    // back. Only the connection is disposed here, not the scope, so that nothing but the product ends the waits.
    public partial class Http2ConnectionTests
    {
        private static readonly TimeSpan LoopPingInterval = new Http2Options().PingInterval;

        [Test]
        public void LoopsEndOnDispose_ReadAndRealTimerDelaysPending(
            [Values(false, true)] bool withSynchronizationContext)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, duplex) = await CreateInitializedConnectionAsync(cts.Token);
                var request = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(new Http2FrameCodec(serverStream), cts.Token);
                await TestWait.UntilAsync(() => duplex.PendingClientReads == 1
                        && LoopWaits(conn, "maintenance", "waits for its delay")
                        && LoopWaits(conn, "keep-alive", "waits for its delay"),
                    "the three loops do not wait");

                DisposeOnOwnThread(conn, withSynchronizationContext ? new QueueingContext() : null);

                await AssertLoopsEndedAsync(conn);
                await AssertFailsWithHttpErrorAsync(request, cts.Token);
                await AllRentsReturnedAsync("after the loops ended");
            });
        }

        [Test]
        public void LoopsEndOnDispose_KeepAliveWaitsForAPingAck()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                var request = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(serverCodec, cts.Token);
                await TestWait.UntilAsync(() => clock.Pending(LoopPingInterval) == 1, "the keep-alive loop does not wait");

                clock.Advance(LoopPingInterval);
                var ping = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Ping, ping.Type);
                await TestWait.UntilAsync(() => LoopWaits(conn, "keep-alive", "waits for its PING cycle"),
                    "the keep-alive loop does not wait for the PING ACK");

                conn.Dispose();

                await AssertLoopsEndedAsync(conn);
                await AssertFailsWithHttpErrorAsync(request, cts.Token);
            });
        }

        [Test]
        public void LoopsEndOnDispose_KeepAlivePingWaitsForTheWriteLock()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                GatedWriteStream gate = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune(),
                    wrapClientStream: inner => gate = new GatedWriteStream(inner));
                var open = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(new Http2FrameCodec(serverStream), cts.Token);
                await TestWait.UntilAsync(() => clock.Pending(LoopPingInterval) == 1, "the keep-alive loop does not wait");

                // A frame write that ignores its token holds the lock past the Dispose (#197).
                var headersHeld = gate.BlockWrite(count => count > LargestControlFrameBytes, holdUntilReleased: true);
                var writing = SendGetAsync(conn, "/holds-the-lock", cts.Token);
                await WithWatchdog(headersHeld, cts.Token);
                clock.Advance(LoopPingInterval);
                await TestWait.UntilAsync(() => LoopWaits(conn, "keep-alive", "waits for its PING cycle"),
                    "the keep-alive loop does not wait for the PING");

                conn.Dispose();
                await AssertLoopsEndedAsync(conn);
                StringAssert.Contains("write lock free=False", conn.DescribeReleaseStateForTest());

                gate.Release();
                await AssertFailsWithHttpErrorAsync(open, cts.Token);
                await AssertFailsWithHttpErrorAsync(writing, cts.Token);
            });
        }

        // A callback that throws made Cancel throw out of Dispose: the streams were not failed, the transport stream
        // stayed open and the encoder's buffer was never returned.
        [Test]
        public void ThrowingTokenCallback_DisposeStillEndsTheConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                ThrowOnCancelStream stream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token,
                    wrapClientStream: inner => stream = new ThrowOnCancelStream(inner));
                var request = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(new Http2FrameCodec(serverStream), cts.Token);
                await TestWait.UntilAsync(() => stream.ReadsWaiting == 1, "the read loop does not wait");

                Assert.DoesNotThrow(() => conn.Dispose());

                Assert.IsTrue(stream.WasDisposed, "the transport stream must be closed");
                await AssertFailsWithHttpErrorAsync(request, cts.Token);
                await AssertLoopsEndedAsync(conn);
                await AllRentsReturnedAsync("after the dispose");
                StringAssert.Contains("a callback threw " + typeof(NotSupportedException).FullName, conn.DescribeReleaseStateForTest());
            });
        }

        // The same through a connection failure: the read loop faulted on its way out and the request never ended.
        [Test]
        public void ThrowingTokenCallback_ConnectionFailureStillFailsTheRequest()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                ThrowOnCancelStream stream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token,
                    wrapClientStream: inner => stream = new ThrowOnCancelStream(inner));
                var request = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(new Http2FrameCodec(serverStream), cts.Token);

                serverStream.Dispose(); // the end of the stream fails the connection

                await AssertFailsWithHttpErrorAsync(request, cts.Token);
                await TestWait.UntilAsync(() => stream.WasDisposed, "a failed connection must close its stream");
                await AssertLoopsEndedAsync(conn);
            });
        }

        [Test]
        public void ReleaseState_NamesTheWaitOfALoopWhoseDelayIgnoresTheToken()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var stuck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token,
                    testTuning: new Http2Connection.TestTuning
                    {
                        TimerDelay = (delay, ct) => delay == LoopPingInterval ? stuck.Task : Task.Delay(delay, ct)
                    });
                var request = SendGetAsync(conn, "/open", cts.Token);
                await ReadHeaderBlockAsync(new Http2FrameCodec(serverStream), cts.Token);
                await TestWait.UntilAsync(() => LoopWaits(conn, "keep-alive", "waits for its delay"), "the keep-alive loop does not wait");

                try
                {
                    conn.Dispose();
                    await AssertFailsWithHttpErrorAsync(request, cts.Token);
                    await TestWait.UntilAsync(() => conn.DescribeReleaseStateForTest().Contains("maintenance RanToCompletion"),
                        "the other loops must end");

                    string state = conn.DescribeReleaseStateForTest();
                    StringAssert.Contains("resources disposed=0", state);
                    StringAssert.Contains("keep-alive WaitingForActivation [waits for its delay: WaitingForActivation, for ", state);
                    StringAssert.Contains("cancel calls returned=2/2 (first: thread ", state);
                    StringAssert.Contains("token callbacks ran=True", state);
                }
                finally
                {
                    stuck.TrySetResult(true);
                }

                await AssertLoopsEndedAsync(conn);
            });
        }

        [Test]
        public void ReleaseState_TellsACancelCallThatACallbackBlocks()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var scope = await CreateInitializedConnectionAsync(cts.Token);
                var conn = scope.Connection;
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                using var registration = GetConnectionToken(conn).Register(() =>
                {
                    entered.Set();
                    release.Wait(10000);
                });

                var disposing = new Thread(() => conn.Dispose()) { IsBackground = true };
                disposing.Start();
                try
                {
                    Assert.IsTrue(entered.Wait(10000), "the callback did not run");
                    StringAssert.Contains("cancel calls returned=0/1", conn.DescribeReleaseStateForTest());
                }
                finally
                {
                    release.Set();
                }

                Assert.IsTrue(disposing.Join(10000));
                await AssertLoopsEndedAsync(conn);
            });
        }

        [Test]
        public void DescribeDisposed_AddsTheClientStreamAndTheThreadPool()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var scope = await CreateInitializedConnectionAsync(cts.Token);
                _connectionScopes.DisposeAll();
                await AssertLoopsEndedAsync(scope.Connection);

                string text = _connectionScopes.DescribeDisposed();
                StringAssert.Contains("client stream: reads waiting=0, entries free=1, end written=True", text);
                StringAssert.Contains("thread pool: busy workers=", text);
                GC.KeepAlive(scope);
            });
        }

        private static bool LoopWaits(Http2Connection conn, string loop, string at) =>
            conn.DescribeReleaseStateForTest().Contains(loop + " WaitingForActivation [" + at);

        private static Task AssertLoopsEndedAsync(Http2Connection conn) =>
            TestWait.UntilAsync(() => ReadIntField(conn, "_resourcesDisposed") == 1,
                "a background loop did not end: " + conn.DescribeReleaseStateForTest());

        // Unity's main thread has a synchronization context, so there the continuations of a cancelled wait are queued
        // to the thread pool; a thread without one runs them inside Cancel.
        private static void DisposeOnOwnThread(Http2Connection conn, SynchronizationContext context)
        {
            var thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(context);
                conn.Dispose();
            });
            thread.IsBackground = true;
            thread.Start();
            Assert.IsTrue(thread.Join(10000), "Dispose did not return");
        }

        // Never pumped: a loop that captured it would not end.
        private sealed class QueueingContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state) { }
        }

        /// <summary>A stream whose reads register a callback on their token that throws.</summary>
        private sealed class ThrowOnCancelStream : Stream
        {
            private readonly Stream _inner;
            private int _readsWaiting;
            private int _disposed;

            internal ThrowOnCancelStream(Stream inner) => _inner = inner;

            internal int ReadsWaiting => Volatile.Read(ref _readsWaiting);
            internal bool WasDisposed => Volatile.Read(ref _disposed) != 0;

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                // Never disposed: where the runtime ends the read first, the callback still has to run.
                cancellationToken.Register(() => throw new NotSupportedException("token callback"));
                Interlocked.Increment(ref _readsWaiting);
                try
                {
                    return await _inner.ReadAsync(buffer, offset, count, cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref _readsWaiting);
                }
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.WriteAsync(buffer, offset, count, cancellationToken);

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override void Flush() => _inner.Flush();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                Volatile.Write(ref _disposed, 1);
                _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
