using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// The maintenance and keep-alive timers run only while they have work (#690), on a virtual clock: an idle
    /// connection holds none, and stall detection, reset pruning and PING liveness work as before when it is busy.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(5);

        [Test]
        public void IdleTimers_NoTimerBeforeTheFirstStream_NorOnceTheConnectionIsIdle()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                Assert.AreEqual(0, clock.DelaysStarted, "no stream was opened yet");

                await ServeOneAndGoIdleAsync(conn, serverCodec, clock, cts.Token);

                int delays = clock.DelaysStarted;
                for (int i = 0; i < 100; i++)
                    clock.Advance(MaintenanceInterval);
                Assert.AreEqual(delays, clock.DelaysStarted, "an idle connection started a timer");

                // The next stream starts both again.
                var (request, streamId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                await WaitForBothTimersAsync(conn, clock, cts.Token);
                await EndCountedStreamAsync(serverCodec, streamId, request, cts.Token);
            });
        }

#if NETCOREAPP
        /// <summary>
        /// Ticks run inside <see cref="VirtualTimerClock.Advance"/>, so the calling thread's counter sees them.
        /// The unit harness (.NET) measures; Unity's profile has no such counter.
        /// </summary>
        [Test]
        public void IdleTimers_IdleConnection_AllocatesNothingPerMaintenanceInterval()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                await ServeOneAsync(conn, new Http2FrameCodec(serverStream), clock, cts.Token);

                // Past the last tick of both loops.
                clock.Advance(Http2Options.DefaultPingInterval);
                Assert.AreEqual(0, AllocatedByIntervals(clock, 100), "bytes in 100 maintenance intervals");
            });
        }

        private static long AllocatedByIntervals(VirtualTimerClock clock, int intervals)
        {
            clock.Advance(MaintenanceInterval);
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < intervals; i++)
                clock.Advance(MaintenanceInterval);
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }
#endif

        [Test]
        public void IdleTimers_BusyAgainBeforeTheNextTick_KeepsOneTimerOfEach()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                for (int i = 0; i < 5; i++)
                {
                    var (request, streamId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                    await WaitForBothTimersAsync(conn, clock, cts.Token);
                    await EndCountedStreamAsync(serverCodec, streamId, request, cts.Token);
                }

                Assert.AreEqual(2, clock.DelaysStarted, "sequential requests share the timers");

                var (open, openId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                clock.Advance(MaintenanceInterval);
                await WaitForBothTimersAsync(conn, clock, cts.Token);
                Assert.AreEqual(3, clock.DelaysStarted, "the maintenance tick found the new stream");
                await EndCountedStreamAsync(serverCodec, openId, open, cts.Token);
            });
        }

        /// <summary>Whatever tick a request meets, both loops run while its stream is open.</summary>
        [Test]
        public void IdleTimers_RequestsRacingTicks_NeverLeaveAnOpenStreamWithoutTimers()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(30000);
                var clock = new VirtualTimerClock();
                // The ticks here are unbounded, so stall timeouts stay on real time.
                var tuning = clock.Tune();
                tuning.TimerClock = null;
                // One interval for both, so every tick may stop both.
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, new Http2Options { PingInterval = MaintenanceInterval }, testTuning: tuning);
                var serverCodec = new Http2FrameCodec(serverStream);
                using var stopTicks = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var ticks = Task.Factory.StartNew(
                    () =>
                    {
                        while (!stopTicks.IsCancellationRequested)
                        {
                            clock.Advance(MaintenanceInterval);
                            Thread.Yield();
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);

                try
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        var (request, streamId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                        Assert.IsTrue(conn.IsMaintenanceRunning, "maintenance, request " + i);
                        Assert.IsTrue(conn.IsKeepAliveRunning, "keep-alive, request " + i);
                        await EndCountedStreamAsync(serverCodec, streamId, request, cts.Token);
                    }
                }
                finally
                {
                    stopTicks.Cancel();
                    await ticks;
                }
            });
        }

        [Test]
        public void IdleTimers_OpenStream_KeepAlivePingsEveryInterval()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var options = new Http2Options();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, options, testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                var (request, streamId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);

                byte[] previous = null;
                for (int i = 0; i < 3; i++)
                {
                    await WaitForBothTimersAsync(conn, clock, cts.Token);
                    clock.Advance(options.PingInterval);
                    var ping = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Ping, cts.Token);
                    Assert.IsFalse(ping.HasFlag(Http2FrameFlags.Ack));
                    var payload = ping.Payload.Take(8).ToArray();
                    CollectionAssert.AreNotEqual(previous, payload);
                    previous = payload;
                    await serverCodec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Ping,
                        Flags = Http2FrameFlags.Ack,
                        StreamId = 0,
                        Payload = payload,
                        Length = 8
                    }, cts.Token);
                }

                await EndCountedStreamAsync(serverCodec, streamId, request, cts.Token);
                Assert.IsTrue(conn.IsAlive);
            });
        }

        [Test]
        public void IdleTimers_StalledReader_IsResetByMaintenance() =>
            AssertStalledReaderIsReset(holdPingAck: false);

        /// <summary>The peer has the PING ACK while its writer is still inside the write (#1941).</summary>
        [Test]
        public void IdleTimers_StalledReader_WhileAPingAckIsStillBeingWritten_IsResetByMaintenance() =>
            AssertStalledReaderIsReset(holdPingAck: true);

        private void AssertStalledReaderIsReset(bool holdPingAck)
        {
            const int pingFrameBytes = Http2Constants.FrameHeaderSize + 8;
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                GatedWriteStream gate = null;
                Func<Stream, Stream> addGate = inner => gate = new GatedWriteStream(inner);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    new Http2Options { PingInterval = TimeSpan.Zero },
                    wrapClientStream: holdPingAck ? addGate : null,
                    testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                await ServeOneAndGoIdleAsync(conn, serverCodec, clock, cts.Token);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/stalled"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int streamId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "unread", endStream: false), cts.Token);
                await using var response = await responseTask;
                if (holdPingAck)
                    _ = gate.HoldAfterWrite(count => count == pingFrameBytes); // not a WINDOW_UPDATE for the DATA
                await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token);
                var ackWritten = WaitForNoWriteAsync(conn, cts.Token);
                if (holdPingAck)
                {
                    Assert.IsFalse(ackWritten.IsCompleted, "the PING ACK is still being written");
                    gate.Release();
                }

                await ackWritten;
                await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);
                Assert.IsFalse(conn.IsKeepAliveRunning, "TimeSpan.Zero disables PINGs");

                AdvancePastStallTimeout(conn, clock);
                var reset = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.RstStream, cts.Token);
                Assert.AreEqual(streamId, reset.StreamId);
                Assert.AreEqual((byte)Http2ErrorCode.Cancel, reset.Payload[3]);
            });
        }

        [Test]
        public void IdleTimers_RecentlyResetStream_KeepsMaintenanceUntilItIsPruned()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                await ServeOneAndGoIdleAsync(conn, serverCodec, clock, cts.Token);

                // An entry added with no stream open starts maintenance, and only that.
                conn.TrackRecentlyResetStream(99);
                Assert.IsTrue(conn.IsMaintenanceRunning);
                Assert.IsFalse(conn.IsKeepAliveRunning);
                await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);

                clock.Advance(MaintenanceInterval);
                Assert.IsTrue(conn.IsMaintenanceRunning, "the entry is younger than the stall timeout");
                Assert.IsTrue(conn.IsRecentlyResetStream(99));

                await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);
                AdvancePastStallTimeout(conn, clock);
                await WaitForConditionAsync(() => !conn.IsMaintenanceRunning, cts.Token);
                Assert.IsFalse(conn.IsRecentlyResetStream(99));
            });
        }

        /// <summary>
        /// The send-stall bound (#197) also covers a frame written with no stream open: the peer of an idle
        /// connection asks for a PING ACK and then stops reading.
        /// </summary>
        [Test]
        public void IdleTimers_ControlFrameStalledOnIdleConnection_FailsConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                GatedWriteStream gate = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, wrapClientStream: inner => gate = new GatedWriteStream(inner), testTuning: clock.Tune());
                var serverCodec = new Http2FrameCodec(serverStream);
                await ServeOneAndGoIdleAsync(conn, serverCodec, clock, cts.Token);

                var held = gate.BlockWrite(_ => true);
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = new byte[8],
                    Length = 8
                }, cts.Token);
                await WithWatchdog(held, cts.Token);
                await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);

                clock.Advance(MaintenanceInterval);
                Assert.IsTrue(conn.IsAlive, "within the stall timeout");
                await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);
                AdvancePastStallTimeout(conn, clock);
                await WaitForConditionAsync(() => !conn.IsAlive, cts.Token);
            });
        }

        [Test]
        public void IdleTimers_DisposedConnection_EndsItsTimersAndStartsNone()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                var (request, _) = await OpenCountedStreamAsync(conn, new Http2FrameCodec(serverStream), cts.Token);
                await WaitForBothTimersAsync(conn, clock, cts.Token);

                conn.Dispose();
                await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(() => request);
                Assert.AreEqual(0, clock.Pending(MaintenanceInterval));
                Assert.AreEqual(0, clock.Pending(Http2Options.DefaultPingInterval));

                int delays = clock.DelaysStarted;
                conn.TrackRecentlyResetStream(99);
                clock.Advance(Http2Options.DefaultPingInterval);
                Assert.AreEqual(delays, clock.DelaysStarted);
            });
        }

        private static async Task WaitForBothTimersAsync(
            Http2Connection conn, VirtualTimerClock clock, CancellationToken ct)
        {
            Assert.IsTrue(conn.IsMaintenanceRunning, "maintenance runs while a stream is open");
            Assert.IsTrue(conn.IsKeepAliveRunning, "keep-alive runs while a stream is open");
            await WaitForConditionAsync(
                () => clock.Pending(MaintenanceInterval) == 1 && clock.Pending(Http2Options.DefaultPingInterval) == 1, ct);
        }

        // One request and its response, then the ticks at which both loops find the connection idle.
        private async Task ServeOneAndGoIdleAsync(
            Http2Connection conn, Http2FrameCodec serverCodec, VirtualTimerClock clock, CancellationToken ct)
        {
            await ServeOneAsync(conn, serverCodec, clock, ct);

            clock.Advance(Http2Options.DefaultPingInterval);
            await WaitForConditionAsync(() => !conn.IsMaintenanceRunning && !conn.IsKeepAliveRunning, ct);
            Assert.AreEqual(0, clock.Pending(MaintenanceInterval));
            Assert.AreEqual(0, clock.Pending(Http2Options.DefaultPingInterval));
        }

        // One request and its response; the loops it started wait for their next tick.
        private async Task ServeOneAsync(
            Http2Connection conn, Http2FrameCodec serverCodec, VirtualTimerClock clock, CancellationToken ct)
        {
            var (request, streamId) = await OpenCountedStreamAsync(conn, serverCodec, ct);
            Assert.IsTrue(conn.IsMaintenanceRunning, "maintenance runs while a stream is open");
            await WaitForConditionAsync(
                () => clock.Pending(MaintenanceInterval) == 1 &&
                      (!conn.IsKeepAliveRunning || clock.Pending(Http2Options.DefaultPingInterval) == 1),
                ct);
            await EndCountedStreamAsync(serverCodec, streamId, request, ct);
        }

        /// <summary>
        /// Waits until the client writes nothing. The peer can read a frame before its writer returned, and a write
        /// in flight looks stalled once the clock is past the stall timeout (<see cref="VirtualTimerClock.Tune"/>).
        /// This waits for the write lock, not for the codec's in-flight mark, which is cleared first: a RST_STREAM
        /// sent in between waits for the lock and can still be in flight at the next tick.
        /// </summary>
        private static Task WaitForNoWriteAsync(Http2Connection conn, CancellationToken ct)
        {
            var writeLock = GetWriteLock(conn);
            return WaitForConditionAsync(() => writeLock.CurrentCount == 1, ct);
        }

        private static void AdvancePastStallTimeout(Http2Connection conn, VirtualTimerClock clock) =>
            clock.Advance(TimeSpan.FromMilliseconds(conn.StallTimeoutMilliseconds) + MaintenanceInterval);
    }
}
