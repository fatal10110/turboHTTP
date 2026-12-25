using System;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Platform
{
    /// <summary>
    /// #717: the HTTP/2 idle-reuse probe is on by default on mobile players only, below their idle timeout, and
    /// a configured value always wins. The Editor compiles the desktop branch; the mobile constant is asserted
    /// directly. Mobile behavior itself is needs-device-validation.
    /// </summary>
    [TestFixture]
    public class PlatformReuseProbeDefaultTests
    {
        [Test]
        public void MobileThreshold_IsPositive_AndBelowTheMobileIdleTimeout()
        {
            Assert.Greater(PlatformConfig.MobileReuseProbeIdleThresholdSeconds, 0);
            Assert.Less(
                PlatformConfig.MobileReuseProbeIdleThresholdSeconds,
                PlatformConfig.MobileConnectionIdleTimeoutSeconds);
        }

        [Test]
        public void RecommendedThreshold_MatchesTheBuildTarget_AndIsTheOptionDefault()
        {
#if (UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
            var expected = TimeSpan.FromSeconds(PlatformConfig.MobileReuseProbeIdleThresholdSeconds);
#else
            var expected = TimeSpan.Zero;
#endif
            Assert.AreEqual(expected, PlatformConfig.RecommendedReuseProbeIdleThreshold);
            var options = new Http2Options();
            Assert.AreEqual(expected, options.ReuseProbeIdleThreshold);
            Assert.IsTrue(options.IsDefault(), "a platform default is not a configured value");
        }

        [TestCase(0)]
        [TestCase(30)]
        public void ConfiguredThreshold_WinsOverThePlatformDefault_ZeroIncluded(int seconds)
        {
            var configured = TimeSpan.FromSeconds(seconds);
            var options = new Http2Options { ReuseProbeIdleThreshold = configured };
            Assert.AreEqual(configured, options.ReuseProbeIdleThreshold);
            Assert.AreEqual(configured, options.Clone().ReuseProbeIdleThreshold);
            Assert.IsFalse(options.IsDefault());
        }
    }
}
