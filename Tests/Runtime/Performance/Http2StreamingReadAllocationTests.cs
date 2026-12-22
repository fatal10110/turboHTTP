#if NETCOREAPP
using System;
using NUnit.Framework;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #1518, engine-free half of the HTTP/2 streaming read gates: on .NET (the Unity-free <c>unit</c> job)
    /// the per-thread counter is exact, so a change that grows an async state machine on the read path fails
    /// on the PR that makes it, not in the next player run. Compiled for .NET only: the Unity gates in
    /// <c>StreamingAllocationGateTests</c> measure the same reads on every Unity runtime.
    /// </summary>
    [TestFixture]
    public sealed class Http2StreamingReadAllocationTests
    {
        private const int Rounds = 5;

        // Code compiled without optimization (the unit job's shadow build is a Debug build, as Test Runner
        // players are) allocates the state machine of every async method a read calls: ReadAsync 168 B,
        // OnStreamChunkConsumedAsync 80 B and CompleteDetachedChunkAsync 72 B, 320 B per read measured on
        // .NET 8. The margin stays below the smallest managed object (24 B) and the smallest step that failed
        // the player gates (24 B, #1575). Optimized code allocates nothing per read (budget 0).
        private const long UnoptimizedBytesPerRead = 336;

        [TestCase(false)]
        [TestCase(true)]
        public void Http2StreamingRead_DotNet_AllocatesOnlyTheKnownStateMachines(bool withTrailers)
        {
            var buffer = new byte[Http2StreamingReadRun.ChunkBytes];
            using (var warmup = new Http2StreamingReadRun(withTrailers))
                ReadQueuedChunks(warmup, buffer);

            var rounds = new AllocationRounds();
            for (var round = 0; round < Rounds; round++)
            {
                using var run = new Http2StreamingReadRun(withTrailers);
                long start = GC.GetAllocatedBytesForCurrentThread();
                int bytes = ReadQueuedChunks(run, buffer);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

                Assert.AreEqual(Http2StreamingReadRun.ChunkBytes * Http2StreamingReadRun.ChunkCount, bytes, "body bytes read");
                Assert.AreEqual(0, run.Read(buffer), "end of body");
                rounds.AddRound(allocated, Http2StreamingReadRun.ChunkCount);
            }

            long budget = AllocationBudget.IsCodeUnderTestOptimized() ? 0 : UnoptimizedBytesPerRead;
            string reading = rounds.BytesPerUnit + " bytes per read (smallest of " + Rounds + " rounds, budget " +
                budget + "), " + rounds.Describe();
            TestContext.WriteLine("[Phase22a.6][Allocation] http2_streaming_read trailers=" + withTrailers + " " + reading);
            Assert.AreEqual(
                AllocationVerdict.Within,
                rounds.Judge(budget),
                "Allocation regression in the HTTP/2 streaming read: " + reading);
        }

        // One read per queued chunk. The end-of-body read stays out of the measured section: it throws and
        // catches the channel's completion exception once per body.
        private static int ReadQueuedChunks(Http2StreamingReadRun run, byte[] buffer)
        {
            var bytes = 0;
            for (var i = 0; i < Http2StreamingReadRun.ChunkCount; i++)
                bytes += run.Read(buffer);
            return bytes;
        }
    }
}
#endif
