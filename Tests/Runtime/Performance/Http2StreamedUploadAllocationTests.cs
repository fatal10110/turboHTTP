#if NETCOREAPP
using System;
using NUnit.Framework;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #1263, engine-free half of the HTTP/2 streamed-upload allocation gate: on .NET (the Unity-free
    /// <c>unit</c> job) <c>GC.GetAllocatedBytesForCurrentThread</c> counts exactly the calling thread, so the
    /// upload must allocate nothing per DATA frame (the precise budget of the HTTP/1.1 upload gates; code
    /// compiled without optimization has the documented state-machine budget below). Compiled for .NET only,
    /// so it is not a counted skip on Unity runtimes: the Unity gates in
    /// <c>StreamingAllocationGateTests.Http2Upload.cs</c> measure there with the meter that runtime supports.
    /// </summary>
    [TestFixture]
    public sealed class Http2StreamedUploadAllocationTests
    {
        private const int Rounds = 5;

        // Code compiled without optimization (the shadow build the unit job runs is a Debug build) allocates the
        // state machine of every async method on the path even when it completes synchronously:
        // SendBufferedDataAsync, WriteFrameLockedAsync and Http2FrameCodec.WriteFrameAsync, 360-361 B per DATA
        // frame measured on .NET 8. The margin stays below the smallest managed object (24 B), so any new
        // per-frame allocation still fails. Optimized code allocates nothing per frame (budget 0).
        private const long UnoptimizedBytesPerDataFrame = 376;

        [TestCase(true)]
        [TestCase(false)]
        public void Http2StreamedUpload_DotNet_AllocatesNothingPerDataFrame(bool knownLength)
        {
            using (var warmup = new Http2StreamedUploadRun(knownLength))
            {
                warmup.Send();
                warmup.AssertFraming();
            }

            var rounds = new AllocationRounds();
            for (var round = 0; round < Rounds; round++)
            {
                using var run = new Http2StreamedUploadRun(knownLength);
                long start = GC.GetAllocatedBytesForCurrentThread();
                run.Send();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

                run.AssertFraming();
                rounds.AddRound(allocated, run.DataFrames);
            }

            TestContext.WriteLine(
                "[Phase22a.6][Allocation] http2_streamed_upload knownLength=" + knownLength +
                " frames=" + rounds.Units + " totalBytes=" + rounds.TotalBytes +
                " bytes/frame=" + rounds.BytesPerUnit + " " + rounds.Describe());
            long budget = AllocationBudget.IsCodeUnderTestOptimized() ? 0 : UnoptimizedBytesPerDataFrame;
            Assert.AreEqual(
                AllocationVerdict.Within,
                rounds.Judge(budget),
                "Allocation regression in the HTTP/2 streamed upload: " + rounds.BytesPerUnit +
                " bytes per DATA frame (smallest of " + Rounds + " rounds, budget " + budget + "), " +
                rounds.Describe());
        }
    }
}
#endif
