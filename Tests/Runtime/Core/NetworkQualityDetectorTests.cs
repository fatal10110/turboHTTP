using NUnit.Framework;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Core
{
    [TestFixture]
    public class NetworkQualityDetectorTests
    {
        [Test]
        public void LatencyEwma_IsChronological_AcrossRingWrap()
        {
            var detector = new NetworkQualityDetector(
                windowSize: 3,
                promoteAfterConsecutiveWindows: 1,
                ewmaAlpha: 0.5);

            detector.AddSample(new NetworkQualitySample(100, 100, false, false, 0, true));
            detector.AddSample(new NetworkQualitySample(200, 200, false, false, 0, true));
            detector.AddSample(new NetworkQualitySample(300, 300, false, false, 0, true));
            detector.AddSample(new NetworkQualitySample(1000, 1000, false, false, 0, true));

            // The latency EWMA is updated per sample in arrival order (#976); the window only
            // bounds the ratios. EWMA(alpha=0.5): 100 -> 150 -> 225 -> 612.5.
            var snapshot = detector.GetSnapshot();
            Assert.That(snapshot.EwmaLatencyMs, Is.EqualTo(612.5d).Within(0.001d));
            Assert.AreEqual(3, snapshot.SampleCount);
        }
    }
}
