using System.Collections;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Unity;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    public partial class UnityPerformanceBudgetTests
    {
        // One frame runs this many idle drains, so that a settings copy per drain (#971) is far larger than what
        // the rest of the frame allocates, and that rest divides down to 0 bytes per drain.
        private const int IdleDrainsPerRound = 10_000;
        private const int IdleDrainRounds = 5;

        /// <summary>An idle dispatcher frame allocates nothing (#971).</summary>
        [UnityTest]
        public IEnumerator DispatcherBudget_IdleDrain_AllocatesNothing()
        {
            var dispatcher = MainThreadDispatcher.Instance;
            using var meter = new AllocationMeter();
            yield return meter.Calibrate();

            RunIdleDrains(dispatcher);
            var queue = MainThreadDispatcher.GetMetrics().Queue;
            Assert.AreEqual(0, queue.UserQueueDepth + queue.ControlQueueDepth, "the queue is idle");

            var rounds = new AllocationRounds();
            if (!meter.IsPrecise)
            {
                yield return null;
                for (var i = 0; i < IdleDrainRounds; i++)
                {
                    yield return null;
                    rounds.AddIdleFrame(meter.Allocated);
                }
            }

            for (var round = 0; round < IdleDrainRounds; round++)
            {
                yield return null;
                meter.Begin();
                RunIdleDrains(dispatcher);
                meter.End();
                yield return null;
                rounds.AddRound(meter.Allocated, IdleDrainsPerRound);
            }

            TestContext.Out.WriteLine("counter=" + meter.Name + " " + rounds.Describe());
            if (rounds.Judge(0) == AllocationVerdict.Unresolved)
            {
                TestRequirements.IgnoreEnvironment(
                    "Other work in the measured frames hides what an idle drain allocates. " + rounds.Describe());
            }

            ReliabilityBudgets.Current.AssertWithin(
                "dispatcher.idle_drain_allocated", rounds.BytesPerUnit, 0, "bytes");
        }

        private static void RunIdleDrains(MainThreadDispatcher dispatcher)
        {
            for (var i = 0; i < IdleDrainsPerRound; i++)
                dispatcher.DrainQueueWithinFrameBudget();
        }
    }
}
