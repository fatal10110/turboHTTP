using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>#1719: a leak-check failure names who rented the array, and the counters are read as one group.</summary>
    [TestFixture]
    public sealed class ByteArrayPoolRentRecordTests
    {
        [TearDown]
        public void StopRecording()
        {
            ByteArrayPool.TestHookCountersPartlyRead = null;
            PoolLeakCheck.EndRecording();
        }

        [Test]
        public void LostArray_FailureNamesItsRentSiteAndSaysItStaysOut()
        {
            AssertAsync.Run(async () =>
            {
                var begin = PoolLeakCheck.BeginRecordingRents();
                ByteArrayPool.Return(ByteArrayPool.Rent(64));
                ByteArrayPool.RentScope = "the test under check";
                var lost = ByteArrayPool.Rent(300);
                try
                {
                    string leak = await PoolLeakCheck.DescribeLeakSinceAsync(
                        begin, settleTimeoutMs: 0, describeHolders: () => "holder state");

                    StringAssert.Contains("+1 ByteArrayPool arrays outstanding", leak);
                    StringAssert.Contains("Settle wait: 1 checks", leak);
                    StringAssert.Contains("Still there", leak);
                    StringAssert.Contains("still outstanding: 1\n#2 since SetUp, " + lost.Length + " bytes", leak,
                        "the returned array is not listed");
                    StringAssert.Contains("started by the test under check", leak);
                    StringAssert.Contains(nameof(ByteArrayPoolRentRecordTests), leak, "the stack of the rent");
                    StringAssert.Contains("holder state", leak);
                }
                finally
                {
                    ByteArrayPool.Return(lost);
                }
            });
        }

        [Test]
        public void ArrayReturnedAfterTheVerdict_StillFailsAndIsReportedLate()
        {
            AssertAsync.Run(async () =>
            {
                var begin = PoolLeakCheck.BeginRecordingRents();
                var late = ByteArrayPool.Rent(64);

                // describeHolders runs after the verdict: the array comes back too late to change it.
                string leak = await PoolLeakCheck.DescribeLeakSinceAsync(begin, settleTimeoutMs: 0, describeHolders: () =>
                {
                    ByteArrayPool.Return(late);
                    return null;
                });

                Assert.IsNotNull(leak, "a late return is still a failure");
                StringAssert.Contains("Late, not lost", leak);
            });
        }

        [Test]
        public void AbandonedArray_IsNotListedAsOutstanding()
        {
            var begin = PoolLeakCheck.BeginRecordingRents();
            ByteArrayPool.Abandon(ByteArrayPool.Rent(64));
            Assert.AreEqual(0, ByteArrayPool.GetOutstandingRentsAfter(begin.ByteArrayRents).Count);
        }

        [Test]
        public void GetDiagnostics_RentAndReturnBetweenTwoCounterReads_DoesNotLowerTheActiveCount()
        {
            PoolLeakCheck.DrainFinalizers(); // the pool counters are process-wide (#1988)
            long active = ByteArrayPool.GetDiagnostics().ActiveCount;

            // What another thread does between the reads; the hook runs once.
            ByteArrayPool.TestHookCountersPartlyRead = () => ByteArrayPool.Return(ByteArrayPool.Rent(64));

            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount,
                "a baseline that is one too low makes the next check report an array nobody holds");
        }
    }
}
