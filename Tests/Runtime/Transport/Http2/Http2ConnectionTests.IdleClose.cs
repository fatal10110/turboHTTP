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
    /// <summary>
    /// #717 on a virtual clock: a connection without open streams closes itself with GOAWAY after its idle
    /// timeout (RFC 9113 Sections 6.8 and 9.1), on one timer for the whole wait.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private static readonly TimeSpan IdleCloseTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

        [Test]
        public void IdleClose_NoStreamForTheTimeout_SendsGoAwayAndCloses([Values] bool usedBefore)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverCodec, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                Http2Connection closed = null;
                conn.IdleClosedCallback = c => Volatile.Write(ref closed, c);
                if (usedBefore)
                    await ServeOneAsync(conn, serverCodec, clock, cts.Token);

                await WaitForIdleWaitAsync(conn, clock, cts.Token);
                clock.Advance(IdleCloseTimeout - MaintenanceInterval - OneSecond);
                Assert.IsTrue(conn.AcceptsNewStreams, "closed before the timeout");

                clock.Advance(OneSecond);
                var goAway = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.GoAway, goAway.Type);
                Assert.AreEqual(8, goAway.Length);
                CollectionAssert.AreEqual(new byte[8], goAway.Payload.AsSpan(0, 8).ToArray(), "last stream 0, NO_ERROR");
                await TestHelpers.AssertThrowsInstanceOfAsync<IOException>(
                    () => serverCodec.ReadFrameAsync(16384, cts.Token));
                await WaitForConditionAsync(() => Volatile.Read(ref closed) != null, cts.Token);
                Assert.AreSame(conn, closed);
                Assert.IsFalse(conn.IsAlive);
                Assert.AreEqual(0, clock.PendingDelays);
            });
        }

        [Test]
        public void IdleClose_OpenStream_KeepsTheConnection_AndTheWaitStartsAgainAtItsEnd()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverCodec, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                await WaitForIdleWaitAsync(conn, clock, cts.Token);

                // Opened during the wait and still open long after it.
                var (request, streamId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                for (int i = 0; i < 30; i++)
                {
                    await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);
                    clock.Advance(MaintenanceInterval);
                }

                Assert.IsTrue(conn.AcceptsNewStreams, "closed with an open stream");
                await EndCountedStreamAsync(serverCodec, streamId, request, cts.Token);

                await WaitForIdleWaitAsync(conn, clock, cts.Token);
                clock.Advance(IdleCloseTimeout - MaintenanceInterval - OneSecond);
                Assert.IsTrue(conn.AcceptsNewStreams, "the idle period starts when the last stream ends");
                clock.Advance(OneSecond);
                await WaitForConditionAsync(() => !conn.IsAlive, cts.Token);
            });
        }

        [Test]
        public void IdleClose_StreamsDuringTheWait_WaitsForTheRest()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverCodec, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                await WaitForIdleWaitAsync(conn, clock, cts.Token);
                clock.Advance(TimeSpan.FromSeconds(30)); // idle for 35 s

                await ServeOneAsync(conn, serverCodec, clock, cts.Token);
                await WaitForIdleWaitAsync(conn, clock, cts.Token);
                int delays = clock.DelaysStarted;
                clock.Advance(TimeSpan.FromSeconds(10)); // the first wait ends, 15 s after the stream
                await WaitForConditionAsync(() => clock.DelaysStarted == delays + 1, cts.Token);
                Assert.IsTrue(conn.AcceptsNewStreams, "closed 15 s after its last stream");

                clock.Advance(TimeSpan.FromSeconds(30) + OneSecond);
                await WaitForConditionAsync(() => !conn.IsAlive, cts.Token);
            });
        }

        /// <summary>The reset entry keeps the maintenance loop for the stall timeout, but not the connection.</summary>
        [Test]
        public void IdleClose_CancelledRequest_ClosesAtTheTimeout_WhileItsResetIsRemembered()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                using var requestCts = new CancellationTokenSource();
                var (conn, serverCodec, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                Assert.Greater(conn.StallTimeoutMilliseconds, IdleCloseTimeout.TotalMilliseconds);

                var request = SendForOrderTestAsync(conn, HttpMethod.GET, "/cancelled", requestCts.Token);
                int streamId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                requestCts.Cancel();
                var reset = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.RstStream, reset.Type);
                await TestHelpers.AssertThrowsInstanceOfAsync<Exception>(() => request);

                await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);
                clock.Advance(MaintenanceInterval);
                await WaitForConditionAsync(() => clock.PendingDelays == 2, cts.Token); // the next tick, the idle wait
                clock.Advance(IdleCloseTimeout - MaintenanceInterval - OneSecond);
                Assert.IsTrue(conn.AcceptsNewStreams, "closed before the timeout");
                Assert.IsTrue(conn.IsRecentlyResetStream(streamId));

                clock.Advance(OneSecond);
                var goAway = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.GoAway, goAway.Type);
                await WaitForConditionAsync(() => !conn.IsAlive, cts.Token);
                Assert.IsTrue(conn.IsRecentlyResetStream(streamId), "closed only after the entry was pruned");
            });
        }

        /// <summary>
        /// The peer has the SETTINGS ACK while its writer is still inside the write (#1948). A maintenance tick
        /// then keeps its loop until the next tick, so <see cref="WaitForIdleWaitAsync"/> must not tick yet.
        /// </summary>
        [Test]
        public void IdleClose_WhileASettingsAckIsStillBeingWritten_TheIdleWaitStartsAfterIt()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                GatedWriteStream gate = null;
                var (conn, serverCodec, clock) = await CreateIdleClosingConnectionAsync(
                    cts.Token, inner => gate = new GatedWriteStream(inner));
                _ = gate.HoldAfterWrite(count => count == Http2Constants.FrameHeaderSize);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 0, cts.Token);

                var idleWait = WaitForIdleWaitAsync(conn, clock, cts.Token);
                Assert.IsFalse(idleWait.IsCompleted, "the SETTINGS ACK is still being written");
                gate.Release();
                await idleWait;
            });
        }

        /// <summary>A peer limit of 0 leaves the connection without streams while a request waits on it.</summary>
        [Test]
        public void IdleClose_RequestWaitingForASlot_KeepsTheConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverCodec, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 0, cts.Token);
                await WaitForIdleWaitAsync(conn, clock, cts.Token);

                var request = SendForOrderTestAsync(conn, HttpMethod.GET, "/queued", cts.Token);
                await WaitForConditionAsync(() => conn.QueuedAdmissionCount == 1, cts.Token);
                int delays = clock.DelaysStarted;
                clock.Advance(IdleCloseTimeout);
                await WaitForConditionAsync(() => clock.DelaysStarted > delays, cts.Token);
                Assert.IsTrue(conn.AcceptsNewStreams, "closed under a waiting request");

                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                var headers = await ReadHeadersFrameAsync(serverCodec, cts.Token);
                await EndCountedStreamAsync(serverCodec, headers.StreamId, request, cts.Token);
            });
        }

        [Test]
        public void IdleClose_RequestAfterTheClose_IsRefusedUnsentWithItsBodyUnused()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, _, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                await WaitForIdleWaitAsync(conn, clock, cts.Token);
                clock.Advance(IdleCloseTimeout);
                await WaitForConditionAsync(() => !conn.AcceptsNewStreams, cts.Token);

                var refusal = await TestHelpers.AssertThrowsAsync<Http2RetryableRequestException>(
                    () => SendForOrderTestAsync(conn, HttpMethod.POST, "/late", cts.Token));
                Assert.IsTrue(refusal.RequestNotProcessed);
                Assert.IsTrue(refusal.RequestBodyUnused);
            });
        }

        [Test]
        public void IdleClose_LongestTimeout_IsWaitedForInSteps()
        {
            Assert.AreEqual(TimeSpan.FromMilliseconds(int.MaxValue), Http2MonotonicClock.ToDelay(long.MaxValue));
            Assert.AreEqual(TimeSpan.FromMilliseconds(1), Http2MonotonicClock.ToDelay(1));
            long longest = Http2MonotonicClock.ToTimestampTicks(TimeSpan.MaxValue);
            Assert.Greater(longest, 0);
            Assert.AreEqual(TimeSpan.FromMilliseconds(int.MaxValue), Http2MonotonicClock.ToDelay(longest));
        }

        /// <summary>
        /// The clock rate differs per runtime (#1938): 10 MHz in Unity, where the longest timeout stays just below
        /// long.MaxValue ticks, and 1 GHz on .NET on Linux, where it is clamped to it.
        /// </summary>
        [Test]
        public void IdleClose_LongestTimeout_IsWaitedForInSteps_AtAnyClockRate(
            [Values(1000000L, 10000000L, 24000000L, 1000000000L)] long ticksPerSecond)
        {
            double ticksPerMillisecond = ticksPerSecond / 1000d;
            long longest = Http2MonotonicClock.ToTimestampTicks(
                TimeSpan.MaxValue.TotalMilliseconds, ticksPerMillisecond);
            Assert.Greater(longest, 0);
            Assert.AreEqual(
                TimeSpan.FromMilliseconds(int.MaxValue), Http2MonotonicClock.ToDelay(longest, ticksPerMillisecond));
        }

#if NETCOREAPP
        [Test]
        public void IdleClose_WaitingConnection_HoldsOneTimerAndAllocatesNothing()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverCodec, clock) = await CreateIdleClosingConnectionAsync(cts.Token);
                await ServeOneAsync(conn, serverCodec, clock, cts.Token);
                await WaitForIdleWaitAsync(conn, clock, cts.Token);

                int delays = clock.DelaysStarted;
                Assert.AreEqual(0, AllocatedByIntervals(clock, 6), "bytes while the connection waits");
                Assert.AreEqual(delays, clock.DelaysStarted);
                Assert.AreEqual(1, clock.PendingDelays);
            });
        }
#endif

        private async Task<(Http2Connection Connection, Http2FrameCodec ServerCodec, VirtualTimerClock Clock)>
            CreateIdleClosingConnectionAsync(CancellationToken ct, Func<Stream, Stream> wrapClientStream = null)
        {
            var clock = new VirtualTimerClock();
            var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                ct,
                new Http2Options { PingInterval = TimeSpan.Zero },
                wrapClientStream: wrapClientStream,
                testTuning: clock.Tune(),
                connectionIdleTimeout: IdleCloseTimeout);
            await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, ct);
            return (conn, new Http2FrameCodec(serverStream), clock);
        }

        // The maintenance tick that finds the connection idle; the idle wait is then its only timer. A frame write
        // still in flight at that tick keeps the maintenance loop, and nothing here would advance to the next one.
        private static async Task WaitForIdleWaitAsync(
            Http2Connection conn, VirtualTimerClock clock, CancellationToken ct)
        {
            await WaitForNoWriteAsync(conn, ct);
            await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, ct);
            clock.Advance(MaintenanceInterval);
            await WaitForConditionAsync(() => !conn.IsMaintenanceRunning && clock.PendingDelays == 1, ct);
        }
    }
}
