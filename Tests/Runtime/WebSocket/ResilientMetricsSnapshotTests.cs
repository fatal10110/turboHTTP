using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// <see cref="ResilientWebSocketClient.Metrics"/> and <see cref="ResilientWebSocketClient.Health"/> between
    /// connections read the last published snapshot; child callbacks publish it on their own threads, so a read
    /// must never see a half-written <see cref="WebSocketMetrics"/> (#1108).
    /// </summary>
    [TestFixture]
    public sealed class ResilientMetricsSnapshotTests
    {
        private const int WriterCount = 2;
        private const int ReaderCount = 3;
        private const int UpdatesPerWriter = 50000;

        // Writers keep publishing until every reader has read this often, so reads and writes always overlap.
        private const long MinReadsPerReader = 50000;

        // Guard only: the threads finish long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        [Test]
        public void MetricsAndHealth_BetweenConnections_WhileChildCallbacksPublish_AreNeverTorn()
        {
            // No connection is attached: the getters read the published snapshot, as during a reconnect.
            using var client = new ResilientWebSocketClient();
            using var start = new Barrier(WriterCount + ReaderCount);
            int writersDone = 0;
            int torn = 0;
            string firstTorn = null;
            long reads = 0;
            var readerProgress = new long[ReaderCount];

            var threads = new Thread[WriterCount + ReaderCount];
            for (int w = 0; w < WriterCount; w++)
            {
                // Writer w publishes values w+1, w+1+WriterCount, ...: every published snapshot is uniform.
                long first = w + 1;
                threads[w] = new Thread(() =>
                {
                    start.SignalAndWait();
                    for (long i = 0; i < UpdatesPerWriter || MinProgress(readerProgress) < MinReadsPerReader; i++)
                        client.HandleChildMetricsUpdated(Uniform(first + i * WriterCount));

                    Interlocked.Increment(ref writersDone);
                });
            }

            for (int r = 0; r < ReaderCount; r++)
            {
                int slot = r;
                threads[WriterCount + r] = new Thread(() =>
                {
                    start.SignalAndWait();
                    long local = 0;
                    while (Volatile.Read(ref writersDone) < WriterCount)
                    {
                        Volatile.Write(ref readerProgress[slot], ++local);
                        var metrics = client.Metrics;
                        var health = client.Health;
                        string problem = Describe(metrics, health);
                        if (problem != null && Interlocked.Increment(ref torn) == 1)
                            Volatile.Write(ref firstTorn, problem);
                    }

                    Interlocked.Add(ref reads, local);
                });
            }

            foreach (var thread in threads)
            {
                thread.IsBackground = true;
                thread.Start();
            }

            foreach (var thread in threads)
                Assert.IsTrue(thread.Join(Guard), "A writer or reader thread did not finish.");

            Assert.AreEqual(0, Volatile.Read(ref torn),
                "A Metrics or Health read saw a torn snapshot (" + Volatile.Read(ref torn) + " of "
                + Interlocked.Read(ref reads) + " reads); first: " + Volatile.Read(ref firstTorn));

            // The last publication is a whole snapshot one of the writers produced.
            var last = client.Metrics;
            Assert.IsNull(Describe(last, client.Health));
            Assert.That(last.BytesSent, Is.GreaterThan(0L));
        }

        [Test]
        public void HandleChildMetricsUpdated_BetweenConnections_PublishesMetrics_AndKeepsHealth()
        {
            using var client = new ResilientWebSocketClient();

            client.HandleChildMetricsUpdated(Uniform(7));

            Assert.AreEqual(7, client.Metrics.BytesSent);
            Assert.AreEqual(TimeSpan.FromTicks(7), client.Metrics.LastActivityAge);
            Assert.AreEqual(ConnectionQuality.Unknown, client.Health.Quality);
            Assert.AreEqual(TimeSpan.Zero, client.Health.AverageRtt);
        }

        private static long MinProgress(long[] progress)
        {
            long min = long.MaxValue;
            for (int i = 0; i < progress.Length; i++)
                min = Math.Min(min, Volatile.Read(ref progress[i]));

            return min;
        }

        private static WebSocketMetrics Uniform(long value)
        {
            var ticks = TimeSpan.FromTicks(value);
            return new WebSocketMetrics(
                value, value, value, value, value, value, value, value, value, value, value, ticks, ticks);
        }

        /// <summary>Null when the metrics are uniform and the health is the untouched Unknown snapshot.</summary>
        private static string Describe(WebSocketMetrics m, WebSocketHealthSnapshot h)
        {
            long v = m.BytesSent;
            bool uniform =
                m.BytesReceived == v && m.MessagesSent == v && m.MessagesReceived == v && m.FramesSent == v
                && m.FramesReceived == v && m.PingsSent == v && m.PongsReceived == v
                && m.UncompressedBytesSent == v && m.CompressedBytesSent == v && m.CompressedBytesReceived == v
                && m.ConnectionUptime.Ticks == v && m.LastActivityAge.Ticks == v;
            if (!uniform)
            {
                return "metrics BytesSent=" + v + " CompressedBytesReceived=" + m.CompressedBytesReceived
                    + " LastActivityAge=" + m.LastActivityAge.Ticks;
            }

            bool unknownHealth =
                h.CurrentRtt == TimeSpan.Zero && h.AverageRtt == TimeSpan.Zero && h.RttJitter == TimeSpan.Zero
                && h.RecentThroughput == 0d && h.Quality == ConnectionQuality.Unknown;
            return unknownHealth ? null : "health Quality=" + h.Quality + " AverageRtt=" + h.AverageRtt;
        }
    }
}
