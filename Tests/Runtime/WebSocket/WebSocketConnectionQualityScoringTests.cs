using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Connection quality describes the link (#1154): absolute RTT and jitter bands first, the change against the
    /// connection's own baseline second. Samples are fed directly, so no test depends on a clock.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketConnectionQualityScoringTests
    {
        private const int WindowSize = 10;

        [Test]
        public void Quality_FewerThanThreeSamples_IsUnknown()
        {
            var monitor = new WebSocketHealthMonitor();

            Record(monitor, 2000, count: 2);
            Assert.AreEqual(ConnectionQuality.Unknown, monitor.GetSnapshot().Quality);

            Record(monitor, 2000, count: 1);
            Assert.AreNotEqual(ConnectionQuality.Unknown, monitor.GetSnapshot().Quality);
        }

        [TestCase(1, ConnectionQuality.Excellent)]
        [TestCase(100, ConnectionQuality.Excellent)]
        [TestCase(101, ConnectionQuality.Good)]
        [TestCase(250, ConnectionQuality.Good)]
        [TestCase(251, ConnectionQuality.Fair)]
        [TestCase(500, ConnectionQuality.Fair)]
        [TestCase(501, ConnectionQuality.Poor)]
        [TestCase(1000, ConnectionQuality.Poor)]
        [TestCase(1001, ConnectionQuality.Critical)]
        [TestCase(2000, ConnectionQuality.Critical)]
        public void Quality_SteadyRtt_IsTheAbsoluteBandForTheWholeConnection(int rttMs, ConnectionQuality expected)
        {
            var monitor = new WebSocketHealthMonitor();
            var changes = new List<ConnectionQuality>();
            monitor.OnQualityChanged += changes.Add;

            Record(monitor, rttMs, count: 3 * WindowSize);

            Assert.AreEqual(expected, monitor.GetSnapshot().Quality);
            CollectionAssert.AreEqual(new[] { expected }, changes);
        }

        [Test]
        public void Quality_SmallRiseOnAFastLink_StaysExcellent()
        {
            var monitor = new WebSocketHealthMonitor();

            Record(monitor, 5, count: WindowSize);
            Record(monitor, 15, count: 2 * WindowSize);

            Assert.AreEqual(ConnectionQuality.Excellent, monitor.GetSnapshot().Quality);
        }

        [TestCase(600)]
        [TestCase(1500)]
        public void Quality_SustainedRttIncrease_ReachesCriticalAndRecovers(int degradedMs)
        {
            var monitor = new WebSocketHealthMonitor();
            var changes = new List<ConnectionQuality>();

            Record(monitor, 50, count: WindowSize);
            Assert.AreEqual(ConnectionQuality.Excellent, monitor.GetSnapshot().Quality);

            monitor.OnQualityChanged += changes.Add;
            Record(monitor, degradedMs, count: WindowSize);
            Assert.AreEqual(ConnectionQuality.Critical, monitor.GetSnapshot().Quality);
            Assert.AreEqual(ConnectionQuality.Critical, changes[changes.Count - 1]);

            Record(monitor, 50, count: WindowSize);
            Assert.AreEqual(ConnectionQuality.Excellent, monitor.GetSnapshot().Quality);
            Assert.AreEqual(ConnectionQuality.Excellent, changes[changes.Count - 1]);
        }

        [Test]
        public void Quality_RttAtLeastTwiceTheBaseline_IsOneBandLowerThanTheSameSteadyRtt()
        {
            var steady = new WebSocketHealthMonitor();
            Record(steady, 240, count: WindowSize);
            Assert.AreEqual(ConnectionQuality.Good, steady.GetSnapshot().Quality);

            var belowRatio = new WebSocketHealthMonitor();
            Record(belowRatio, 120, count: 3);
            Record(belowRatio, 239, count: WindowSize);
            Assert.AreEqual(ConnectionQuality.Good, belowRatio.GetSnapshot().Quality);

            var doubled = new WebSocketHealthMonitor();
            Record(doubled, 120, count: 3);
            Record(doubled, 240, count: WindowSize);
            Assert.AreEqual(ConnectionQuality.Fair, doubled.GetSnapshot().Quality);
        }

        [Test]
        public void Quality_RttBelowTheBaseline_IsNotRaisedAboveItsAbsoluteBand()
        {
            var monitor = new WebSocketHealthMonitor();

            Record(monitor, 2000, count: 3);
            Record(monitor, 400, count: WindowSize);

            Assert.AreEqual(ConnectionQuality.Fair, monitor.GetSnapshot().Quality);
        }

        // Alternating 100 ms +/- d has mean 100 ms (Excellent) and standard deviation d.
        [TestCase(50, ConnectionQuality.Excellent)]
        [TestCase(51, ConnectionQuality.Good)]
        [TestCase(100, ConnectionQuality.Good)]
        public void Quality_LowRttWithJitter_IsTheJitterBand(int deviationMs, ConnectionQuality expected)
        {
            var monitor = new WebSocketHealthMonitor();
            for (int i = 0; i < WindowSize; i++)
                Record(monitor, i % 2 == 0 ? 100 - deviationMs : 100 + deviationMs, count: 1);

            // The first three samples average below 100 ms, too little for the trend (rise under 50 ms).
            var snapshot = monitor.GetSnapshot();
            Assert.AreEqual(TimeSpan.FromMilliseconds(100), snapshot.AverageRtt);
            Assert.AreEqual(TimeSpan.FromMilliseconds(deviationMs), snapshot.RttJitter);
            Assert.AreEqual(expected, snapshot.Quality);
        }

        // One late pong raises both the average (past the trend limit) and the jitter. 900 ms: average 135 ms is Good,
        // Fair with the trend, jitter 255 ms is Poor. 700 ms: average 115 ms likewise, jitter 195 ms is Fair.
        [TestCase(900, ConnectionQuality.Poor)]
        [TestCase(700, ConnectionQuality.Fair)]
        public void Quality_SingleLatePong_IsNotCountedTwice(int latePongMs, ConnectionQuality expected)
        {
            var monitor = new WebSocketHealthMonitor();
            Record(monitor, 50, count: WindowSize);

            Record(monitor, latePongMs, count: 1);
            Assert.AreEqual(expected, monitor.GetSnapshot().Quality);

            Record(monitor, 50, count: WindowSize - 1);
            Assert.AreEqual(expected, monitor.GetSnapshot().Quality);

            Record(monitor, 50, count: 1);
            Assert.AreEqual(ConnectionQuality.Excellent, monitor.GetSnapshot().Quality);
        }

        [Test]
        public void Quality_MaxValueSamples_IsCritical()
        {
            var monitor = new WebSocketHealthMonitor();

            Record(monitor, TimeSpan.MaxValue, count: 3);

            Assert.AreEqual(ConnectionQuality.Critical, monitor.GetSnapshot().Quality);
        }

        private static void Record(WebSocketHealthMonitor monitor, int rttMs, int count)
        {
            Record(monitor, TimeSpan.FromMilliseconds(rttMs), count);
        }

        private static void Record(WebSocketHealthMonitor monitor, TimeSpan rtt, int count)
        {
            for (int i = 0; i < count; i++)
                monitor.RecordRttSample(rtt);
        }
    }
}
