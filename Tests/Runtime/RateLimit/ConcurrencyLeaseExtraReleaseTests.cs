using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>
    /// #1492: a lease is tied to one acquire, so an extra release by its former holder cannot free the
    /// permit another caller holds for the same host, and the untied acquire points callers to the lease.
    /// </summary>
    [TestFixture]
    public class ConcurrencyLeaseExtraReleaseTests
    {
        [Test]
        public void ExtraRelease_AfterThePermitPassedToAnotherCaller_DoesNotFreeIt()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
                var former = await limiter.AcquireLeaseAsync("a.test");
                var secondAcquire = limiter.AcquireLeaseAsync("a.test");
                Assert.IsFalse(secondAcquire.IsCompleted);

                // The only permit moves from the first caller to the second one; a third caller waits for it.
                former.Dispose();
                var current = await secondAcquire;
                var thirdAcquire = limiter.AcquireLeaseAsync("a.test");
                Assert.IsFalse(thirdAcquire.IsCompleted, "the second caller holds the only permit");

                former.Dispose();
                former.Dispose();

                Assert.IsFalse(thirdAcquire.IsCompleted, "an extra release freed the second caller's permit");
                Assert.AreEqual(1, limiter.QueuedWaiters);
                Assert.AreEqual(0, limiter.AvailableGlobalPermits);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 2, available: 0);

                // The second caller's own release still works, and frees the permit exactly once.
                current.Dispose();
                (await thirdAcquire).Dispose();

                Assert.AreEqual(0, limiter.QueuedWaiters);
                Assert.AreEqual(1, limiter.AvailableGlobalPermits);
                ConcurrencyLeaseTests.AssertHost(limiter, "a.test", refCount: 0, available: 1);
            });
        }

        [Test]
        public void AcquireAsync_IsObsolete_AndPointsToTheLease()
        {
            var method = typeof(ConcurrencyLimiter).GetMethod(
                "AcquireAsync", new[] { typeof(string), typeof(CancellationToken) });
            Assert.IsNotNull(method, "AcquireAsync stays public until the breaking release");
            Assert.AreEqual(typeof(Task), method.ReturnType);

            var obsolete = method.GetCustomAttribute<ObsoleteAttribute>();
            Assert.IsNotNull(obsolete, "AcquireAsync must be obsolete");
            Assert.IsFalse(obsolete.IsError, "existing callers must keep compiling");
            StringAssert.Contains("AcquireLeaseAsync", obsolete.Message);
        }
    }
}
