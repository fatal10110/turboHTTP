using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests
{
    /// <summary>When <see cref="PoolLeakCheck"/> asks what the holders of an outstanding array wait for (#1719).</summary>
    [TestFixture]
    public class PoolLeakCheckHolderTests
    {
        [Test]
        public void LostArray_HoldersAreDescribedAtTheVerdictAndAtTheEnd()
        {
            AssertAsync.Run(async () =>
            {
                var begin = PoolLeakCheck.Begin();
                var array = ByteArrayPool.Rent(64);
                try
                {
                    int looks = 0;
                    string leak = await PoolLeakCheck.DescribeLeakSinceAsync(
                        begin, settleTimeoutMs: 0, describeHolders: () => "look " + ++looks);

                    StringAssert.Contains("\nAt the verdict:\nlook 1\nAt the end:\nlook 2", leak);
                }
                finally
                {
                    ByteArrayPool.Return(array);
                }
            });
        }

        // An array that comes back just after the bound: at the verdict its holder may already be done, so only a look
        // during the wait can tell what it waited for. The look here gives the array back, which ends the wait.
        [Test]
        public void LongSettleWait_LooksAtTheHoldersOnceBeforeTheVerdict()
        {
            AssertAsync.Run(async () =>
            {
                var begin = PoolLeakCheck.Begin();
                var array = ByteArrayPool.Rent(64);
                int looks = 0;
                string leak = await PoolLeakCheck.DescribeLeakSinceAsync(begin, describeHolders: () =>
                {
                    if (++looks == 1)
                        ByteArrayPool.Return(array);
                    return "holder state";
                });

                Assert.IsNull(leak, "the look must not change the verdict");
                Assert.AreEqual(1, looks);
            });
        }
    }
}
