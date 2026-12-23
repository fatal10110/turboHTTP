using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1480: MetricsUpdated and ConnectionQualityChanged are raised by the diagnostics dispatcher, off the receive
    /// loop: a blocked handler delays no frame read, pending snapshots coalesce in order, and nothing is raised
    /// after the connection finalized. #1522: Stopwatch deltas convert at tick precision.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketDiagnosticsDispatchTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/diagnostics-dispatch");

        // Guard only: every awaited step finishes long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // A blocked handler's own safety bound: longer than Guard, so the guard fails the test first. Every test
        // releases its handler explicitly on every path.
        private static readonly TimeSpan HandlerBound = TimeSpan.FromSeconds(60);

        private static readonly MethodInfo HandleHealthQualityChangedMethod =
            typeof(WebSocketConnection).GetMethod("HandleHealthQualityChanged", BindingFlags.Instance | BindingFlags.NonPublic);

        [Test]
        public void BlockingMetricsHandler_PeerPingIsAnsweredWhileItBlocks()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var options = CreateOptions();
                var connection = new WebSocketConnection();
                using var release = new ManualResetEventSlim(false);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int blocked = 0;
                connection.MetricsUpdated += (_, __) =>
                {
                    if (Interlocked.Exchange(ref blocked, 1) != 0)
                        return;

                    entered.TrySetResult(true);
                    release.Wait(HandlerBound);
                };

                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None).ConfigureAwait(false);

                    // The delivered message reaches the interval: its snapshot's handler blocks.
                    await peer.SendTextAsync("first").ConfigureAwait(false);
                    await ReceiveTextAsync(connection, "first").ConfigureAwait(false);
                    await WithGuard(entered.Task, "MetricsUpdated was never raised.").ConfigureAwait(false);

                    // RFC 6455 section 5.5.2: the Ping is answered while the handler still blocks.
                    await ProbeAsync(peer, "ping-while-blocked").ConfigureAwait(false);
                    await peer.SendTextAsync("second").ConfigureAwait(false);
                    await ReceiveTextAsync(connection, "second").ConfigureAwait(false);
                    Assert.IsFalse(release.IsSet, "The handler was released before the Ping was answered.");
                }
                finally
                {
                    release.Set();
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void BlockedHandler_PendingSnapshotsCoalesceToTheNewest()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                using var release = new ManualResetEventSlim(false);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var raised = new List<long>();
                connection.MetricsUpdated += (_, metrics) =>
                {
                    bool first;
                    lock (raised)
                    {
                        raised.Add(metrics.MessagesReceived);
                        first = raised.Count == 1;
                    }

                    if (!first)
                        return;

                    entered.TrySetResult(true);
                    release.Wait(HandlerBound);
                };

                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(), CancellationToken.None)
                        .ConfigureAwait(false);
                    await SendFourBehindBlockedHandlerAsync(peer, connection, entered.Task).ConfigureAwait(false);

                    release.Set();
                    await WithGuard(connection.DiagnosticsWorkerTask, "The diagnostics worker did not drain.")
                        .ConfigureAwait(false);

                    // Snapshots 2..4 were replaced while the handler blocked; order is kept.
                    lock (raised)
                        CollectionAssert.AreEqual(new long[] { 1, 5 }, raised);
                }
                finally
                {
                    release.Set();
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void Finalize_DropsPendingDiagnostics_AndRaisesNothingAfter()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var options = CreateOptions();
                options.EnableHealthMonitoring = true;
                var connection = new WebSocketConnection();
                using var release = new ManualResetEventSlim(false);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int metricsRaised = 0;
                int qualityRaised = 0;
                connection.MetricsUpdated += (_, __) =>
                {
                    if (Interlocked.Increment(ref metricsRaised) != 1)
                        return;

                    entered.TrySetResult(true);
                    release.Wait(HandlerBound);
                };
                connection.ConnectionQualityChanged += (_, __) => Interlocked.Increment(ref qualityRaised);

                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None).ConfigureAwait(false);
                    await SendFourBehindBlockedHandlerAsync(peer, connection, entered.Task).ConfigureAwait(false);
                    HandleHealthQualityChangedMethod.Invoke(connection, new object[] { ConnectionQuality.Poor });

                    // Finalized while the first handler still runs: the pending snapshot and quality are dropped.
                    connection.Abort();
                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    HandleHealthQualityChangedMethod.Invoke(connection, new object[] { ConnectionQuality.Fair });

                    release.Set();
                    await WithGuard(connection.DiagnosticsWorkerTask, "The diagnostics worker did not end.")
                        .ConfigureAwait(false);

                    Assert.AreEqual(1, Volatile.Read(ref metricsRaised));
                    Assert.AreEqual(0, Volatile.Read(ref qualityRaised));
                }
                finally
                {
                    release.Set();
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void Dispatcher_RaisesQualityBeforeSnapshot_AndSkipsAnUnchangedQuality()
        {
            AssertAsync.Run(async () =>
            {
                // The handler blocks on snapshots 1 and 3, so the posts behind each are pending together.
                using var release1 = new ManualResetEventSlim(false);
                using var release3 = new ManualResetEventSlim(false);
                var entered1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var entered3 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var log = new List<string>();
                var dispatcher = new WebSocketDiagnosticsDispatcher(
                    metrics =>
                    {
                        lock (log)
                            log.Add("m" + metrics.MessagesSent);
                        if (metrics.MessagesSent == 1)
                        {
                            entered1.TrySetResult(true);
                            release1.Wait(HandlerBound);
                        }
                        else if (metrics.MessagesSent == 3)
                        {
                            entered3.TrySetResult(true);
                            release3.Wait(HandlerBound);
                        }
                    },
                    quality =>
                    {
                        lock (log)
                            log.Add("q" + quality);
                    });

                try
                {
                    dispatcher.PostMetrics(Snapshot(1));
                    await WithGuard(entered1.Task, "Snapshot 1 was never raised.").ConfigureAwait(false);

                    // Pending together: the quality change is raised before the snapshot.
                    dispatcher.PostMetrics(Snapshot(2));
                    dispatcher.PostQuality(ConnectionQuality.Poor);
                    release1.Set();
                    await WithGuard(dispatcher.WorkerTask, "The first worker did not drain.").ConfigureAwait(false);

                    // Idle again: a post starts a new worker.
                    dispatcher.PostMetrics(Snapshot(3));
                    await WithGuard(entered3.Task, "Snapshot 3 was never raised.").ConfigureAwait(false);

                    // Good is superseded by Poor, the quality last raised: nothing to report. Snapshot 4 replaces 3.
                    dispatcher.PostQuality(ConnectionQuality.Good);
                    dispatcher.PostQuality(ConnectionQuality.Poor);
                    dispatcher.PostMetrics(Snapshot(4));
                    release3.Set();
                    await WithGuard(dispatcher.WorkerTask, "The second worker did not drain.").ConfigureAwait(false);

                    lock (log)
                        CollectionAssert.AreEqual(new[] { "m1", "qPoor", "m2", "m3", "m4" }, log);
                }
                finally
                {
                    release1.Set();
                    release3.Set();
                    dispatcher.Stop();
                }
            });
        }

        [Test]
        public void MetricsCollector_SubMillisecondInterval_IsMeasuredAtTickPrecision()
        {
            // #1522: TimeSpan.FromSeconds rounds to whole milliseconds on the class library Unity's Mono and IL2CPP
            // use, so an elapsed time under 0.5 ms read as zero and a 1-tick MetricsUpdateInterval never fired.
            var collector = new WebSocketMetricsCollector();
            long minimumDelta = (long)Math.Ceiling(2d * Stopwatch.Frequency / TimeSpan.TicksPerSecond) + 1;
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() - start < minimumDelta)
            {
                // Waits for the clock to advance past two TimeSpan ticks; no other thread is involved.
            }

            Assert.IsTrue(
                collector.TryTakeDueSnapshot(messageInterval: 0, minInterval: TimeSpan.FromTicks(1), out _),
                "A sub-millisecond elapsed time was measured as zero.");

            Assert.AreEqual(TimeSpan.Zero, WebSocketMetricsCollector.StopwatchDeltaToTimeSpan(0));
            Assert.AreEqual(TimeSpan.Zero, WebSocketMetricsCollector.StopwatchDeltaToTimeSpan(-5));
            AssertTicksNear(
                TimeSpan.TicksPerSecond,
                WebSocketMetricsCollector.StopwatchDeltaToTimeSpan(Stopwatch.Frequency));
            AssertTicksNear(
                TimeSpan.TicksPerMillisecond / 10,
                WebSocketMetricsCollector.StopwatchDeltaToTimeSpan(Stopwatch.Frequency / 10000));
            Assert.Greater(WebSocketMetricsCollector.StopwatchDeltaToTimeSpan(long.MaxValue), TimeSpan.Zero);
        }

        private static void AssertTicksNear(long expectedTicks, TimeSpan actual)
        {
            Assert.LessOrEqual(Math.Abs(actual.Ticks - expectedTicks), 1, "Expected " + expectedTicks + " ticks, got " + actual.Ticks + ".");
        }

        /// <summary>
        /// Delivers one message (its snapshot's handler blocks), then four more behind the blocked handler, and
        /// probes the receive loop so all five snapshots were posted before it returns.
        /// </summary>
        private static async Task SendFourBehindBlockedHandlerAsync(
            InMemoryWebSocketPeer peer,
            WebSocketConnection connection,
            Task handlerEntered)
        {
            await peer.SendTextAsync("first").ConfigureAwait(false);
            await ReceiveTextAsync(connection, "first").ConfigureAwait(false);
            await WithGuard(handlerEntered, "MetricsUpdated was never raised.").ConfigureAwait(false);

            await peer.SendManyTextAsync(4).ConfigureAwait(false);
            for (int i = 0; i < 4; i++)
                await ReceiveTextAsync(connection, "m" + i).ConfigureAwait(false);

            await ProbeAsync(peer, "after-four").ConfigureAwait(false);
        }

        private static async Task ReceiveTextAsync(WebSocketConnection connection, string expected)
        {
            var receive = connection.ReceiveAsync(CancellationToken.None).AsTask();
            await WithGuard(receive, "Message '" + expected + "' was not delivered.").ConfigureAwait(false);
            using var message = await receive.ConfigureAwait(false);
            Assert.AreEqual(expected, message.Text);
        }

        /// <summary>Sends a Ping and reads its Pong: every frame sent before it was handled by the receive loop.</summary>
        private static async Task ProbeAsync(InMemoryWebSocketPeer peer, string probe)
        {
            byte[] payload = Encoding.ASCII.GetBytes(probe);
            await peer.SendFrameAsync(WebSocketOpcode.Ping, payload, fin: true).ConfigureAwait(false);
            var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
            Assert.AreEqual(WebSocketOpcode.Pong, frame.Opcode);
            CollectionAssert.AreEqual(payload, frame.Payload);
        }

        private static WebSocketMetrics Snapshot(long messagesSent)
        {
            return new WebSocketMetrics(
                bytesSent: 0,
                bytesReceived: 0,
                messagesSent: messagesSent,
                messagesReceived: 0,
                framesSent: 0,
                framesReceived: 0,
                pingsSent: 0,
                pongsReceived: 0,
                uncompressedBytesSent: 0,
                compressedBytesSent: 0,
                compressedBytesReceived: 0,
                connectionUptime: TimeSpan.FromTicks(1),
                lastActivityAge: TimeSpan.Zero);
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            // One snapshot per message and none by time, so each raise is caused by a known frame.
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                CloseHandshakeTimeout = TimeSpan.FromSeconds(2),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero,
                MetricsUpdateMessageInterval = 1,
                MetricsUpdateInterval = TimeSpan.Zero
            }.AllowLoopbackCleartext();
        }

        private static async Task WithGuard(Task task, string message)
        {
            var completed = await Task.WhenAny(task, Task.Delay(Guard)).ConfigureAwait(false);
            if (completed != task)
                Assert.Fail(message);
            await task.ConfigureAwait(false);
        }
    }
}
