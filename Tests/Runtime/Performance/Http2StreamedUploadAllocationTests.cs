using System;
using System.Reflection;
using System.Runtime.InteropServices;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #1263, engine-free half of the HTTP/2 streamed-upload allocation gate: on .NET (the Unity-free
    /// <c>unit</c> job) <c>GC.GetAllocatedBytesForCurrentThread</c> counts exactly the calling thread, so the
    /// upload must allocate nothing per DATA frame (the precise budget of the HTTP/1.1 upload gates; code
    /// compiled without optimization has the documented state-machine budget below). Unity
    /// runtimes skip it: the Unity gates in <c>StreamingAllocationGateTests.Http2Upload.cs</c> measure there
    /// with the meter that runtime supports.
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
            var counter = PreciseThreadCounter();

            using (var warmup = new Http2StreamedUploadRun(knownLength))
            {
                warmup.Send();
                warmup.AssertFraming();
            }

            var rounds = new AllocationRounds();
            for (var round = 0; round < Rounds; round++)
            {
                using var run = new Http2StreamedUploadRun(knownLength);
                long start = counter();
                run.Send();
                long allocated = counter() - start;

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

        /// <summary>
        /// The per-thread allocation counter of .NET, or a skip: Unity's Mono returns 0 there and IL2CPP before
        /// Unity 6 rounds it and counts other threads (#426, #438), and both are measured by the Unity gate.
        /// </summary>
        private static Func<long> PreciseThreadCounter()
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            TestRequirements.IgnoreEnvironment(
                "IL2CPP players are measured by the Unity gate StreamingAllocationGateTests.Http2StreamedUpload*.");
#endif
            if (Type.GetType("Mono.Runtime") != null ||
                !RuntimeInformation.FrameworkDescription.StartsWith(".NET ", StringComparison.Ordinal))
            {
                TestRequirements.IgnoreEnvironment(
                    "Only .NET has an exact per-thread allocation counter; the Unity gate " +
                    "StreamingAllocationGateTests.Http2StreamedUpload* measures this runtime.");
            }

            var method = typeof(GC).GetMethod(
                "GetAllocatedBytesForCurrentThread",
                BindingFlags.Public | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null);
            if (method == null)
                TestRequirements.IgnoreEnvironment("GC.GetAllocatedBytesForCurrentThread is not available.");

            var counter = (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), method);
            long before = counter();
            var probe = new byte[1024];
            GC.KeepAlive(probe);
            if (counter() - before < probe.Length)
                TestRequirements.IgnoreEnvironment("GC.GetAllocatedBytesForCurrentThread does not count here.");

            return counter;
        }
    }
}
