#if NETCOREAPP
using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests
{
    /// <summary>#1854: the flow counter sees the measured work on every thread, and no other thread.</summary>
    [TestFixture]
    public class FlowAllocationsTests
    {
        private const int BlockBytes = 64 * 1024;
        private static byte[] s_block;

        [Test]
        public void OtherThreadsAllocations_AreNotCounted()
        {
            using var foreign = new AllocatingThread();
            AssertAsync.Run(() =>
            {
                var flow = FlowAllocations.Start();
                foreign.WaitForBurst(BlockBytes); // warm
                long processStart = GC.GetTotalAllocatedBytes(precise: true);
                long start = flow.Read();

                foreign.WaitForBurst(BlockBytes);

                // Read before the asserts: they box their arguments.
                long read = flow.Read() - start;
                long process = GC.GetTotalAllocatedBytes(precise: true) - processStart;
                Assert.AreEqual(0, read);
                Assert.GreaterOrEqual(process, BlockBytes);
                return Task.CompletedTask;
            });
        }

        [Test]
        public void AllocationOnTheCallingThread_IsCountedOnce()
        {
            AssertAsync.Run(() =>
            {
                var flow = FlowAllocations.Start();
                long start = flow.Read();

                Volatile.Write(ref s_block, new byte[BlockBytes]);

                long read = flow.Read() - start;
                Assert.GreaterOrEqual(read, BlockBytes);
                Assert.Less(read, 2 * BlockBytes);
                return Task.CompletedTask;
            });
        }

        // Many times: the reading must include a thread that signalled its result but has not left the flow yet.
        [Test]
        public void AllocationOnAPoolThread_IsInTheNextReading()
        {
            AssertAsync.Run(async () =>
            {
                var flow = FlowAllocations.Start();
                for (int i = 0; i < 500; i++)
                {
                    long start = flow.Read();
                    int done = 0;
                    var work = Task.Run(() =>
                    {
                        Volatile.Write(ref s_block, new byte[BlockBytes]);
                        Volatile.Write(ref done, 1);
                    });
                    var spin = new SpinWait();
                    while (Volatile.Read(ref done) == 0)
                        spin.SpinOnce();

                    long read = flow.Read() - start;
                    await work.ConfigureAwait(false);

                    Assert.GreaterOrEqual(read, BlockBytes);
                    Assert.Less(read, 2 * BlockBytes);
                }
            });
        }

        [Test]
        public void Read_OutsideTheFlow_Throws()
        {
            FlowAllocations flow = null;
            AssertAsync.Run(() =>
            {
                flow = FlowAllocations.Start();
                return Task.CompletedTask;
            });

            Assert.Throws<InvalidOperationException>(() => flow.Read());
        }
    }
}
#endif
