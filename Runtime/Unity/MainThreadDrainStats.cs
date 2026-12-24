using System;
using System.Diagnostics;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// High-water marks of the dispatcher's per-frame drain (#105): the most items one frame ran, the
    /// longest main-thread time one frame spent on queued work, and how far past the time cap
    /// (<see cref="MainThreadDispatcherSettings.MaxWorkTimeMs"/>) any item was started (at most the
    /// dequeue cost when the cap holds; the item that crosses the cap still runs to completion).
    /// </summary>
    internal readonly struct MainThreadDrainStats
    {
        public MainThreadDrainStats(int maxItemsPerFrame, long maxDrainTicks, long maxLateStartTicks)
        {
            MaxItemsPerFrame = maxItemsPerFrame;
            MaxDrainMs = maxDrainTicks * 1000d / Stopwatch.Frequency;
            MaxLateStartMs = Math.Max(0L, maxLateStartTicks) * 1000d / Stopwatch.Frequency;
        }

        public int MaxItemsPerFrame { get; }
        public double MaxDrainMs { get; }
        public double MaxLateStartMs { get; }
    }
}
