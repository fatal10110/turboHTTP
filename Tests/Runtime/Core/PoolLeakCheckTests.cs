using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>#894: the pool-delta helper sees a deliberately leaked buffer, and a returned one is not a leak.</summary>
    [TestFixture]
    public sealed class PoolLeakCheckTests
    {
        [Test]
        public void LeakedByteArray_IsReportedAndReturnedOneIsNot()
        {
            AssertAsync.Run(async () =>
            {
                var begin = PoolLeakCheck.Begin();
                var leaked = ByteArrayPool.Rent(256);
                try
                {
                    // settleTimeoutMs 0: one check, the rented array cannot come back by itself.
                    string growth = await PoolLeakCheck.FindLeaksSinceAsync(begin, settleTimeoutMs: 0);
                    Assert.IsNotNull(growth, "a rented, unreturned array is a leak");
                    StringAssert.Contains("+1 ByteArrayPool arrays outstanding", growth);
                }
                finally
                {
                    ByteArrayPool.Return(leaked);
                }

                Assert.IsNull(await PoolLeakCheck.FindLeaksSinceAsync(begin, settleTimeoutMs: 0),
                    "the returned array is no longer outstanding");
            });
        }

        [Test]
        public void AbandonedByteArray_IsCountedAndReturnedOneIsNot()
        {
            var begin = PoolLeakCheck.Begin();
            ByteArrayPool.Return(ByteArrayPool.Rent(256));
            Assert.AreEqual(0, PoolCounters.Capture().ArraysAbandonedSince(begin));

            ByteArrayPool.Abandon(ByteArrayPool.Rent(256));
            Assert.AreEqual(1, PoolCounters.Capture().ArraysAbandonedSince(begin),
                "a dropped response's finalizer leaves this trace (#1655)");
        }

        [Test]
        public void ArrayOfAnEarlierTestAbandonedLater_IsNotCounted()
        {
            var earlierTestsArray = ByteArrayPool.Rent(256);
            var begin = PoolLeakCheck.Begin();
            ByteArrayPool.Abandon(earlierTestsArray);

            Assert.AreEqual(0, PoolCounters.Capture().ArraysAbandonedSince(begin));
        }

        [Test]
        public void ArrayReturnedByBackgroundWork_SettlesWithinTheBound()
        {
            AssertAsync.Run(async () =>
            {
                var begin = PoolLeakCheck.Begin();
                var rented = ByteArrayPool.Rent(64);
                var release = new System.Threading.Tasks.TaskCompletionSource<bool>(
                    System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                // Background work that gives the array back only once the check is already polling, as a
                // connection's read loop does after its test disposed it.
                var background = System.Threading.Tasks.Task.Run(async () =>
                {
                    await release.Task.ConfigureAwait(false);
                    ByteArrayPool.Return(rented);
                });

                var check = PoolLeakCheck.FindLeaksSinceAsync(begin);
                release.SetResult(true);
                Assert.IsNull(await check, "the array came back before the settle bound");
                await background;
            });
        }
    }
}
