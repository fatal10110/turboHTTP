using System;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Computed WebSocket timings keep sub-millisecond precision (#1557). Unity's Mono runtime rounds
    /// <c>TimeSpan.FromMilliseconds(double)</c> to whole milliseconds, so these values read zero there without
    /// tick-precise conversions; .NET Core is tick precise either way, so only a host-editor run on Mono proves
    /// the fix. Every expected value is exactly representable in double milliseconds on both runtimes.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketHealthMonitorPrecisionTests
    {
        [Test]
        public void GetSnapshot_SubMillisecondSamples_KeepTickPreciseAverageAndJitter()
        {
            var monitor = new WebSocketHealthMonitor();

            // 0.1 ms and 0.3 ms: mean 0.2 ms, population standard deviation 0.1 ms.
            monitor.RecordRttSample(TimeSpan.FromTicks(1000), default(WebSocketMetrics));
            monitor.RecordRttSample(TimeSpan.FromTicks(3000), default(WebSocketMetrics));

            var snapshot = monitor.GetSnapshot();
            Assert.AreEqual(3000L, snapshot.CurrentRtt.Ticks);
            Assert.AreEqual(2000L, snapshot.AverageRtt.Ticks);
            Assert.AreEqual(1000L, snapshot.RttJitter.Ticks);
        }

        [Test]
        public void TicksToTimeSpan_ClampsOutOfRangeAndNaN()
        {
            Assert.AreEqual(TimeSpan.Zero, WebSocketHealthMonitor.TicksToTimeSpan(double.NaN));
            Assert.AreEqual(TimeSpan.Zero, WebSocketHealthMonitor.TicksToTimeSpan(-1d));
            Assert.AreEqual(TimeSpan.Zero, WebSocketHealthMonitor.TicksToTimeSpan(0d));
            Assert.AreEqual(TimeSpan.MaxValue, WebSocketHealthMonitor.TicksToTimeSpan(1e30));
            Assert.AreEqual(TimeSpan.MaxValue, WebSocketHealthMonitor.TicksToTimeSpan((double)long.MaxValue));
            Assert.AreEqual(2500L, WebSocketHealthMonitor.TicksToTimeSpan(2500.7d).Ticks);
        }

        [Test]
        public void GetSnapshot_MaxValueSamples_DoNotOverflow()
        {
            var monitor = new WebSocketHealthMonitor();

            monitor.RecordRttSample(TimeSpan.MaxValue, default(WebSocketMetrics));
            monitor.RecordRttSample(TimeSpan.MaxValue, default(WebSocketMetrics));

            var snapshot = monitor.GetSnapshot();
            Assert.AreEqual(TimeSpan.MaxValue, snapshot.AverageRtt);
            Assert.AreEqual(TimeSpan.Zero, snapshot.RttJitter);
        }

        [Test]
        public void ReconnectComputeDelay_SubMillisecondDelays_AreTickPrecise()
        {
            var policy = new WebSocketReconnectPolicy(
                maxRetries: 5,
                initialDelay: TimeSpan.FromTicks(2500),
                maxDelay: TimeSpan.FromSeconds(1),
                backoffMultiplier: 2.0,
                jitterFactor: 0.0);

            Assert.AreEqual(2500L, policy.ComputeDelay(1).Ticks);
            Assert.AreEqual(5000L, policy.ComputeDelay(2).Ticks);
        }

        [Test]
        public void ReconnectComputeDelay_AtCap_ReturnsMaxDelayExactly()
        {
            var maxDelay = TimeSpan.FromTicks(12345);
            var policy = new WebSocketReconnectPolicy(
                maxRetries: 5,
                initialDelay: maxDelay,
                maxDelay: maxDelay,
                backoffMultiplier: 2.0,
                jitterFactor: 0.0);

            Assert.AreEqual(maxDelay, policy.ComputeDelay(1));
            Assert.AreEqual(maxDelay, policy.ComputeDelay(3));

            var limit = WebSocketConnectionOptions.MaxTimerDelay;
            var limitPolicy = new WebSocketReconnectPolicy(
                maxRetries: -1,
                initialDelay: TimeSpan.FromSeconds(1),
                maxDelay: limit,
                backoffMultiplier: 10.0,
                jitterFactor: 0.0);
            Assert.AreEqual(limit, limitPolicy.ComputeDelay(40));
        }

        [Test]
        public void ReconnectPolicy_NaNBackoffMultiplier_IsRejected()
        {
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new WebSocketReconnectPolicy(backoffMultiplier: double.NaN));
        }
    }
}
