using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>The configurable quality bands (#1154): defaults, validation, and the path from options to monitor.</summary>
    [TestFixture]
    public sealed class ConnectionQualityBandsTests
    {
        [Test]
        public void Default_HasTheDocumentedLimits()
        {
            var bands = ConnectionQualityBands.Default;

            Assert.AreEqual(Ms(100), bands.ExcellentMaxRtt);
            Assert.AreEqual(Ms(250), bands.GoodMaxRtt);
            Assert.AreEqual(Ms(500), bands.FairMaxRtt);
            Assert.AreEqual(Ms(1000), bands.PoorMaxRtt);
            Assert.AreEqual(Ms(50), bands.ExcellentMaxJitter);
            Assert.AreEqual(Ms(125), bands.GoodMaxJitter);
            Assert.AreEqual(Ms(250), bands.FairMaxJitter);
            Assert.AreEqual(Ms(500), bands.PoorMaxJitter);
        }

        [Test]
        public void Constructor_NonPositiveOrDecreasingLimits_Throw()
        {
            AssertRejected("excellentMaxRtt", () => new ConnectionQualityBands(excellentMaxRtt: TimeSpan.Zero));
            AssertRejected("goodMaxRtt", () => new ConnectionQualityBands(goodMaxRtt: Ms(99)));
            AssertRejected("fairMaxRtt", () => new ConnectionQualityBands(fairMaxRtt: Ms(249)));
            AssertRejected("poorMaxRtt", () => new ConnectionQualityBands(poorMaxRtt: Ms(499)));
            AssertRejected("excellentMaxJitter", () => new ConnectionQualityBands(excellentMaxJitter: Ms(-1)));
            AssertRejected("goodMaxJitter", () => new ConnectionQualityBands(goodMaxJitter: Ms(49)));
            AssertRejected("fairMaxJitter", () => new ConnectionQualityBands(fairMaxJitter: Ms(124)));
            AssertRejected("poorMaxJitter", () => new ConnectionQualityBands(poorMaxJitter: Ms(249)));

            // Equal limits leave the worse band empty.
            Assert.DoesNotThrow(() => new ConnectionQualityBands(goodMaxRtt: Ms(100)));
        }

        [Test]
        public void Rate_JitterLimitsAreInclusive()
        {
            var bands = ConnectionQualityBands.Default;

            Assert.AreEqual(ConnectionQuality.Excellent, bands.RateJitter(Ms(50)));
            Assert.AreEqual(ConnectionQuality.Good, bands.RateJitter(Ms(51)));
            Assert.AreEqual(ConnectionQuality.Good, bands.RateJitter(Ms(125)));
            Assert.AreEqual(ConnectionQuality.Fair, bands.RateJitter(Ms(250)));
            Assert.AreEqual(ConnectionQuality.Poor, bands.RateJitter(Ms(500)));
            Assert.AreEqual(ConnectionQuality.Critical, bands.RateJitter(Ms(501)));
        }

        [Test]
        public void Monitor_WithCustomBands_RatesAgainstThem()
        {
            var monitor = new WebSocketHealthMonitor(new ConnectionQualityBands(
                excellentMaxRtt: Ms(2000), goodMaxRtt: Ms(3000), fairMaxRtt: Ms(4000), poorMaxRtt: Ms(5000)));

            for (int i = 0; i < 3; i++)
                monitor.RecordRttSample(Ms(2000));

            Assert.AreEqual(ConnectionQuality.Excellent, monitor.GetSnapshot().Quality);
        }

        [Test]
        public void Options_QualityBands_DefaultValidationAndClone()
        {
            var options = new WebSocketConnectionOptions();
            Assert.AreSame(ConnectionQualityBands.Default, options.QualityBands);

            var bands = new ConnectionQualityBands(excellentMaxRtt: Ms(20));
            options.QualityBands = bands;
            Assert.DoesNotThrow(options.Validate);
            Assert.AreSame(bands, options.Clone().QualityBands);

            options.QualityBands = null;
            Assert.Throws<ArgumentNullException>(options.Validate);
        }

        [Test]
        public void Connection_UsesTheBandsOfItsOptions()
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                using var transport = new TestTcpWebSocketTransport();
                await using var client = new WebSocketClient(transport);

                var changed = new TaskCompletionSource<ConnectionQuality>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnConnectionQualityChanged += quality => changed.TrySetResult(quality);

                // Every measurable round trip is above one tick, so the loopback link rates Critical.
                var tick = TimeSpan.FromTicks(1);
                var options = new WebSocketConnectionOptions
                {
                    PingInterval = Ms(20),
                    EnableHealthMonitoring = true,
                    QualityBands = new ConnectionQualityBands(tick, tick, tick, tick)
                }.AllowLoopbackCleartext();

                await client.ConnectAsync(server.CreateUri("/quality-bands"), options, CancellationToken.None)
                    .ConfigureAwait(false);

                var finished = await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
                Assert.AreSame(changed.Task, finished, "No quality verdict within 10 s.");
                Assert.AreEqual(ConnectionQuality.Critical, await changed.Task.ConfigureAwait(false));
            });
        }

        private static void AssertRejected(string parameter, TestDelegate create)
        {
            Assert.AreEqual(parameter, Assert.Throws<ArgumentOutOfRangeException>(create).ParamName);
        }

        private static TimeSpan Ms(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
    }
}
