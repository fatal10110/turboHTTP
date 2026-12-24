using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// What metrics cost per message: nothing when <see cref="WebSocketConnectionOptions.EnableMetrics"/> is off
    /// (#1136), one locked collector call when it is on (#1156), with the counters a message always produced.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketMetricsCostTests
    {
        private const int MessageCount = 5;

        private const string DeflateHeader =
            "permessage-deflate; client_no_context_takeover; server_no_context_takeover";

        private static readonly Uri TestUri = new Uri("ws://localhost/metrics-cost");
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        // "Hello" as a permessage-deflate payload (RFC 7692 section 7.2.3.1).
        private static readonly byte[] CompressedHello = { 0xf2, 0x48, 0xcd, 0xc9, 0xc9, 0x07, 0x00 };

        [Test]
        public void EnableMetrics_Off_CreatesNoCollectorAndRaisesNoEvent()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.EnableMetrics = false;
                options.MetricsUpdateMessageInterval = 1;

                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                int raised = 0;
                connection.MetricsUpdated += (_, __) => Interlocked.Increment(ref raised);
                try
                {
                    await ConnectAsync(connection, peer, options).ConfigureAwait(false);
                    Assert.IsNull(connection.MetricsCollector, "A collector was created although metrics are off.");

                    await peer.SendTextAsync("in").ConfigureAwait(false);
                    await ReceiveAsync(connection, 1).ConfigureAwait(false);
                    await connection.SendTextAsync("out", CancellationToken.None).ConfigureAwait(false);
                    Assert.AreEqual("out", Encoding.UTF8.GetString(
                        (await peer.ReadFrameAsync(WaitTimeout).ConfigureAwait(false)).Payload));

                    var metrics = connection.Metrics;
                    Assert.AreEqual(default(WebSocketMetrics), metrics);
                    Assert.AreEqual(0, metrics.MessagesReceived);
                    Assert.AreEqual(TimeSpan.Zero, metrics.ConnectionUptime);
                    Assert.AreNotEqual(default(DateTimeOffset), connection.LastActivityUtc);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }

                await connection.DiagnosticsWorkerTask.ConfigureAwait(false);
                Assert.AreEqual(0, Volatile.Read(ref raised), "MetricsUpdated was raised although metrics are off.");
            });
        }

        [Test]
        public void EnableMetrics_Off_HealthMonitorStillMeasuresRoundTrips()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.EnableMetrics = false;
                options.EnableHealthMonitoring = true;
                options.PingInterval = TimeSpan.FromMilliseconds(20);
                options.PongTimeout = WaitTimeout;

                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await ConnectAsync(connection, peer, options).ConfigureAwait(false);
                    await WaitUntilAsync(
                        () => connection.Health.CurrentRtt > TimeSpan.Zero,
                        "No round trip was measured with metrics off.").ConfigureAwait(false);
                    Assert.AreEqual(0d, connection.Health.RecentThroughput);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void Options_EnableMetrics_DefaultsOn_AndCloneKeepsBothSwitches()
        {
            var options = new WebSocketConnectionOptions();
            Assert.IsTrue(options.EnableMetrics);
            Assert.IsFalse(options.EnableHealthMonitoring);
            Assert.IsNull(options.CreateHealthMonitor());
            Assert.IsNull(options.Clone().CreateHealthMonitor());

            options.EnableMetrics = false;
            options.EnableHealthMonitoring = true;
            var clone = options.Clone();
            Assert.IsFalse(clone.EnableMetrics);
            Assert.IsTrue(clone.EnableHealthMonitoring);
            Assert.IsInstanceOf<WebSocketHealthMonitor>(clone.CreateHealthMonitor());

            clone.EnableHealthMonitoring = false;
            Assert.IsNull(clone.CreateHealthMonitor());
            Assert.IsTrue(options.EnableHealthMonitoring, "Clearing the clone's switch changed the original.");
        }

        [Test]
        public void ReceivedMessages_TakeOneLockedCallEach()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await ConnectAsync(connection, peer, CreateOptions()).ConfigureAwait(false);
                    long before = connection.MetricsCollector.LockedCalls;

                    await peer.SendManyTextAsync(MessageCount).ConfigureAwait(false);
                    await ReceiveAsync(connection, MessageCount).ConfigureAwait(false);

                    Assert.AreEqual(MessageCount, connection.MetricsCollector.LockedCalls - before);

                    var metrics = connection.Metrics;
                    Assert.AreEqual(MessageCount, metrics.MessagesReceived);
                    Assert.AreEqual(MessageCount, metrics.FramesReceived);
                    // "m0".."m4", unmasked: a 2-byte header and 2 payload bytes each.
                    Assert.AreEqual(MessageCount * 4, metrics.BytesReceived);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void SentMessages_TakeOneLockedCallEach_AlsoFragmented()
        {
            AssertAsync.Run(async () =>
            {
                var options = CreateOptions();
                options.FragmentationThreshold = 125;

                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await ConnectAsync(connection, peer, options).ConfigureAwait(false);
                    long before = connection.MetricsCollector.LockedCalls;

                    for (int i = 0; i < MessageCount; i++)
                        await connection.SendTextAsync(new string('x', 250), CancellationToken.None).ConfigureAwait(false);

                    Assert.AreEqual(MessageCount, connection.MetricsCollector.LockedCalls - before);

                    var metrics = connection.Metrics;
                    Assert.AreEqual(MessageCount, metrics.MessagesSent);
                    Assert.AreEqual(MessageCount * 2, metrics.FramesSent);
                    // Two masked frames of 125 payload bytes: a 6-byte header each.
                    Assert.AreEqual(MessageCount * 2 * 131, metrics.BytesSent);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void CompressedMessages_TakeOneLockedCallEach_AndCountCompression()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = DeflateHeader };
                var connection = new WebSocketConnection();
                try
                {
                    await ConnectAsync(connection, peer, CreateOptions().WithCompression()).ConfigureAwait(false);
                    long before = connection.MetricsCollector.LockedCalls;

                    await peer.SendRawAsync(CompressedTextFrame(CompressedHello)).ConfigureAwait(false);
                    var received = await ReceiveAsync(connection, 1).ConfigureAwait(false);
                    Assert.AreEqual("Hello", received[0]);
                    Assert.AreEqual(1, connection.MetricsCollector.LockedCalls - before);

                    await connection.SendTextAsync(new string('x', 2000), CancellationToken.None).ConfigureAwait(false);
                    Assert.AreEqual(2, connection.MetricsCollector.LockedCalls - before);

                    var metrics = connection.Metrics;
                    Assert.AreEqual(CompressedHello.Length, metrics.CompressedBytesReceived);
                    Assert.AreEqual(2000, metrics.UncompressedBytesSent);
                    Assert.Greater(metrics.CompressedBytesSent, 0);
                    Assert.Less(metrics.CompressedBytesSent, 2000);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void Messages_WithNoSnapshotDue_DoNotTakeTheDiagnosticsLock()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                using var held = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                Task holder = null;
                try
                {
                    await ConnectAsync(connection, peer, CreateOptions()).ConfigureAwait(false);

                    // A message path that took the publish lock would stop after its first message.
                    holder = Task.Factory.StartNew(
                        () =>
                        {
                            lock (connection.DiagnosticsSyncRoot)
                            {
                                held.Set();
                                release.Wait();
                            }
                        },
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default);
                    Assert.IsTrue(held.Wait(WaitTimeout));

                    await peer.SendManyTextAsync(MessageCount).ConfigureAwait(false);
                    await ReceiveAsync(connection, MessageCount).ConfigureAwait(false);
                }
                finally
                {
                    release.Set();
                    if (holder != null)
                        await holder.ConfigureAwait(false);
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void RejectedMessage_StillCountsItsFrame_BeforeTheErrorIsRaised()
        {
            // Not UTF-8: rejected after assembly. The frame counts, the message does not.
            AssertRejected(CreateOptions(), null, new byte[] { 0x81, 0x01, 0xff }, expectedCompressed: 0);
        }

        [Test]
        public void RejectedCompressedMessage_StillCountsItsCompressedBytes()
        {
            // 0x07: a deflate block of the reserved type 3, which cannot be inflated.
            AssertRejected(
                CreateOptions().WithCompression(),
                DeflateHeader,
                CompressedTextFrame(new byte[] { 0x07 }),
                expectedCompressed: 1);
        }

        [Test]
        public void TimeInterval_ElapsedWhileDeliveryIsParked_PublishesAfterTheDelivery()
        {
            AssertAsync.Run(async () =>
            {
                var interval = TimeSpan.FromMilliseconds(200);
                var options = CreateOptions();
                options.ReceiveQueueCapacity = 1;
                options.MetricsUpdateInterval = interval;

                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.MetricsUpdated += (_, snapshot) =>
                {
                    if (snapshot.MessagesReceived == 2)
                        published.TrySetResult(true);
                };
                try
                {
                    await ConnectAsync(connection, peer, options).ConfigureAwait(false);
                    await peer.SendManyTextAsync(2).ConfigureAwait(false);
                    await WaitUntilAsync(() => connection.IsReceiveLoopParked, "The receive loop did not park.")
                        .ConfigureAwait(false);

                    // The second message is counted; let the publish interval pass before it is delivered.
                    var parked = System.Diagnostics.Stopwatch.StartNew();
                    await WaitUntilAsync(() => parked.Elapsed > interval, "The clock did not advance.")
                        .ConfigureAwait(false);
                    await ReceiveAsync(connection, 2).ConfigureAwait(false);

                    var done = await Task.WhenAny(published.Task, Task.Delay(WaitTimeout)).ConfigureAwait(false);
                    Assert.AreSame(published.Task, done, "The interval elapsed during parking was not published.");
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void Collector_DueHint_ResetsNothing_AndOneSnapshotIsTakenPerInterval()
        {
            var collector = new WebSocketMetricsCollector();
            Assert.IsFalse(collector.RecordMessageReceived(10, 0, messageInterval: 2, minInterval: TimeSpan.Zero));
            Assert.IsTrue(collector.RecordMessageSent(1, 20, 0, 0, messageInterval: 2, minInterval: TimeSpan.Zero));
            Assert.IsTrue(collector.RecordMessageReceived(10, 0, messageInterval: 2, minInterval: TimeSpan.Zero));

            Assert.IsTrue(collector.TryTakeDueSnapshot(2, TimeSpan.Zero, out var snapshot));
            Assert.AreEqual(2, snapshot.MessagesReceived);
            Assert.AreEqual(1, snapshot.MessagesSent);
            Assert.AreEqual(20, snapshot.BytesReceived);
            Assert.AreEqual(20, snapshot.BytesSent);
            Assert.IsFalse(collector.TryTakeDueSnapshot(2, TimeSpan.Zero, out _), "One interval published twice.");
        }

        private static void AssertRejected(
            WebSocketConnectionOptions options,
            string extensionsHeader,
            byte[] frame,
            long expectedCompressed)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = extensionsHeader };
                var connection = new WebSocketConnection();
                var atError = new TaskCompletionSource<WebSocketMetrics>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                connection.Error += (source, _) => atError.TrySetResult(source.Metrics);
                try
                {
                    await ConnectAsync(connection, peer, options).ConfigureAwait(false);
                    await peer.SendRawAsync(frame).ConfigureAwait(false);

                    var done = await Task.WhenAny(atError.Task, Task.Delay(WaitTimeout)).ConfigureAwait(false);
                    Assert.AreSame(atError.Task, done, "The invalid message raised no error.");

                    var metrics = await atError.Task.ConfigureAwait(false);
                    Assert.AreEqual(1, metrics.FramesReceived);
                    Assert.AreEqual(frame.Length, metrics.BytesReceived);
                    Assert.AreEqual(0, metrics.MessagesReceived);
                    Assert.AreEqual(expectedCompressed, metrics.CompressedBytesReceived);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        private static byte[] CompressedTextFrame(byte[] payload)
        {
            using var frame = new MemoryStream();
            frame.WriteByte(0xc1); // FIN, RSV1, text
            frame.WriteByte((byte)payload.Length);
            frame.Write(payload, 0, payload.Length);
            return frame.ToArray();
        }

        /// <summary>No keep-alive and no publish interval, so only the messages of a test reach the collector.</summary>
        private static WebSocketConnectionOptions CreateOptions()
        {
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                CloseHandshakeTimeout = TimeSpan.FromSeconds(2),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero,
                MetricsUpdateMessageInterval = 1000,
                MetricsUpdateInterval = TimeSpan.Zero
            }.AllowLoopbackCleartext();
        }

        private static Task ConnectAsync(
            WebSocketConnection connection,
            InMemoryWebSocketPeer peer,
            WebSocketConnectionOptions options)
        {
            return connection.ConnectAsync(TestUri, peer, options, CancellationToken.None);
        }

        private static async Task<List<string>> ReceiveAsync(WebSocketConnection connection, int count)
        {
            var texts = new List<string>();
            using var timeout = new CancellationTokenSource(WaitTimeout);
            while (texts.Count < count)
            {
                using var message = await connection.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                texts.Add(message.Text);
            }

            return texts;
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
    }
}
