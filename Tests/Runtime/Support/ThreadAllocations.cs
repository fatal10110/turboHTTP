#if NETCOREAPP
using System;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// Exact managed allocations of a synchronous section, for the engine-free gates: on .NET
    /// <c>GC.GetAllocatedBytesForCurrentThread</c> counts only the calling thread.
    /// </summary>
    internal static class ThreadAllocations
    {
        private const int WarmupRuns = 50;
        private const int Rounds = 5;
        private const int RunsPerRound = 100;

        /// <summary>Bytes one run of <paramref name="section"/> allocates once warm (smallest of several rounds).</summary>
        internal static long PerRun(Action section)
        {
            for (int i = 0; i < WarmupRuns; i++)
                section();

            var rounds = new AllocationRounds();
            for (int round = 0; round < Rounds; round++)
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < RunsPerRound; i++)
                    section();
                rounds.AddRound(GC.GetAllocatedBytesForCurrentThread() - start, RunsPerRound);
            }

            return rounds.BytesPerUnit;
        }
    }
}
#endif
