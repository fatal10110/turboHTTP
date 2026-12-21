using System;
using NUnit.Framework;
using TurboHTTP.Retry;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// Computed retry delays keep sub-millisecond precision (#1557): Unity's Mono runtime rounds
    /// <c>TimeSpan.FromMilliseconds(double)</c> to whole milliseconds. .NET Core is tick precise either way, so
    /// only a host-editor run on Mono proves the fix.
    /// </summary>
    public class RetryPolicyPrecisionTests
    {
        [Test]
        public void ComputeDelay_SubMillisecondDelays_AreTickPrecise()
        {
            var policy = new RetryPolicy
            {
                InitialDelay = TimeSpan.FromTicks(2500),
                BackoffMultiplier = 2.0,
                UseJitter = false,
            };

            Assert.AreEqual(2500L, policy.ComputeDelay(1).Ticks);
            Assert.AreEqual(5000L, policy.ComputeDelay(2).Ticks);
        }

        [Test]
        public void ComputeDelay_AtCap_ReturnsMaxDelayExactly()
        {
            var policy = new RetryPolicy
            {
                InitialDelay = TimeSpan.FromTicks(12345),
                MaxDelay = TimeSpan.FromTicks(12345),
                UseJitter = false,
            };

            Assert.AreEqual(TimeSpan.FromTicks(12345), policy.ComputeDelay(3));
        }
    }
}
