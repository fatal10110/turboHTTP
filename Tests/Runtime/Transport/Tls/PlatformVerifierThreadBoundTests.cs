using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #922: <see cref="PlatformVerifierRunner"/> bounds the verifier threads by the calls that
    /// are running, not only by the calls that already timed out.
    /// </summary>
    [TestFixture]
    public class PlatformVerifierThreadBoundTests
    {
        private const string Host = "example.com";
        private static readonly DateTime Now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly byte[] Leaf = { 0x30, 0x03, 0x02, 0x01, 0x01 };

        private byte[][] _savedAnchors;
        private ManualResetEventSlim _release;

        [SetUp]
        public void SetUp()
        {
            _savedAnchors = ServerCertificateVerifier.SnapshotTestTrustAnchors();
            ServerCertificateVerifier.RestoreTestTrustAnchors(null);
            _release = new ManualResetEventSlim(false);
        }

        [TearDown]
        public void TearDown()
        {
            _release.Set();
            ServerCertificateVerifier.RestoreTestTrustAnchors(_savedAnchors);
        }

        [Test]
        public void ConcurrentCallers_AboveMaxRunning_AreRejectedWithoutStartingThreads()
        {
            const int maxRunning = 2;
            const int callers = 5;
            var release = _release;
            // Timed-out calls keep their slot until the bridge returns, so the callers above the
            // bound find no free slot whatever the interleaving; MaxAbandoned stays out of reach.
            var limits = new PlatformVerifierLimits(TimeSpan.FromMilliseconds(200), maxAbandoned: 4, maxRunning: maxRunning);

            int inBridge = 0, peak = 0, invocations = 0;
            PlatformCertificateVerifier blocking = (chain, host, time) =>
            {
                Interlocked.Increment(ref invocations);
                int now = Interlocked.Increment(ref inBridge);
                int seen;
                while (now > (seen = Volatile.Read(ref peak)) &&
                       Interlocked.CompareExchange(ref peak, now, seen) != seen)
                {
                    // Retry the compare-and-swap until peak holds the maximum seen so far.
                }

                release.Wait();
                Interlocked.Decrement(ref inBridge);
                return new CertificateVerificationResult(CertificateVerificationStatus.Trusted, null, new[] { Leaf });
            };

            var results = new CertificateVerificationResult[callers];
            var threads = new Thread[callers];
            for (int i = 0; i < callers; i++)
            {
                int index = i;
                threads[i] = new Thread(() => results[index] =
                    ServerCertificateVerifier.Verify(new[] { Leaf }, Host, Now, blocking, limits))
                { IsBackground = true };
                threads[i].Start();
            }

            foreach (var thread in threads)
                Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "A caller did not return.");

            int busy = 0, timedOut = 0;
            foreach (var result in results)
            {
                Assert.AreEqual(CertificateVerificationStatus.Invalid, result.Status, "Detail: " + result.Detail);
                if (result.Detail.Contains("busy"))
                    busy++;
                else if (result.Detail.Contains("timed out"))
                    timedOut++;
            }

            Assert.AreEqual(maxRunning, timedOut);
            Assert.AreEqual(callers - maxRunning, busy);
            Assert.AreEqual(maxRunning, limits.Running, "Abandoned calls keep their slot until they return.");

            release.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => limits.Running == 0 && limits.Abandoned == 0, 10000),
                "Returning bridges must give their slots back.");

            // Running == 0 means every started call ran its bridge and its finally, so the
            // counts no longer depend on when the worker threads were scheduled.
            Assert.AreEqual(maxRunning, Volatile.Read(ref invocations), "Only MaxRunning verifier threads may start.");
            Assert.LessOrEqual(Volatile.Read(ref peak), maxRunning);

            var after = ServerCertificateVerifier.Verify(new[] { Leaf }, Host, Now,
                (chain, host, time) => new CertificateVerificationResult(
                    CertificateVerificationStatus.Trusted, null, new[] { Leaf }),
                limits);
            Assert.AreEqual(CertificateVerificationStatus.Trusted, after.Status, "Detail: " + after.Detail);
        }

        [Test]
        public void CompletedCalls_ReturnTheirSlot()
        {
            var limits = new PlatformVerifierLimits(TimeSpan.FromSeconds(30), maxAbandoned: 4, maxRunning: 1);

            for (int i = 0; i < 3; i++)
            {
                var result = ServerCertificateVerifier.Verify(new[] { Leaf }, Host, Now,
                    (chain, host, time) => new CertificateVerificationResult(
                        CertificateVerificationStatus.Trusted, null, new[] { Leaf }),
                    limits);
                Assert.AreEqual(CertificateVerificationStatus.Trusted, result.Status, "Detail: " + result.Detail);
            }
        }
    }
}
