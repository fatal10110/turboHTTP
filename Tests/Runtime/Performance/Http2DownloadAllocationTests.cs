#if NETCOREAPP
using System;
using System.Threading;
using NUnit.Framework;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// The steady-state DATA path of a download (#724, #725) over the connection's own read loop
    /// (<see cref="Http2DownloadRun"/>), measured with the exact per-thread counter of .NET (the Unity-free
    /// <c>unit</c> job). Compiled for .NET only.
    /// </summary>
    [TestFixture]
    public sealed class Http2DownloadAllocationTests
    {
        // Half the default 1 MiB stream window (#406), the credit batch (#725).
        private const int WindowUpdateThreshold = 512 * 1024;

        // Unoptimized code (the unit job's shadow build is a Debug build) allocates the state machine of each
        // body read (184 B), and 368 B of them for each WINDOW_UPDATE write: one stream update per 32 frames on the
        // reader, 188 B per frame together, and one connection update per 32 frames on the read loop, 11 B per
        // frame. The margins stay below the smallest managed object (24 B). Optimized code allocates neither.
        private const long UnoptimizedReaderBytesPerFrame = 204;
        private const long UnoptimizedReadLoopBytesPerFrame = 20;

        [Test]
        public void Http2Download_SteadyState_OneReadOneBufferAndNoGarbagePerDataFrame()
        {
            Http2DownloadRun run = null;
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                run = await Http2DownloadRun.RunAsync(cts.Token);
            });

            const int frames = Http2DownloadRun.MeasuredFrames;
            TestContext.WriteLine(
                "[Phase22a.6][Allocation] http2_download frames=" + frames +
                " streamReads=" + run.StreamReads +
                " poolRents=" + run.PoolRents +
                " streamWindowUpdates=" + run.StreamWindowUpdates +
                " readLoopBytes=" + run.ReadLoopBytes +
                " readerBytes=" + run.ReaderBytes);

            bool optimized = AllocationBudget.IsCodeUnderTestOptimized();
            const long halfWindows = (long)frames * Http2DownloadRun.FramePayloadBytes / WindowUpdateThreshold + 1;
            Assert.LessOrEqual(
                run.ReadLoopBytes,
                optimized ? 0 : UnoptimizedReadLoopBytesPerFrame * frames,
                "bytes the read loop allocated");
            // Per frame: the pool counters are global, so a connection of an earlier test may add a few.
            Assert.AreEqual(1, run.PoolRents / frames, "one pooled buffer per DATA frame, the frame's own (a copy rents another)");
            Assert.AreEqual(frames, run.StreamReads, "a payload and the next frame's header come from one stream read");
            Assert.LessOrEqual(run.StreamWindowUpdates, halfWindows, "at most one stream WINDOW_UPDATE per half window");
            Assert.LessOrEqual(
                run.ReaderBytes,
                optimized ? 0 : UnoptimizedReaderBytesPerFrame * frames,
                "bytes the body reader and its WINDOW_UPDATE writes allocated");
        }
    }
}
#endif
