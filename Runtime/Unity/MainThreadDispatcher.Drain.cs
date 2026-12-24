#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Diagnostics;
using System.Threading;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace TurboHTTP.Unity
{
    public sealed partial class MainThreadDispatcher
    {
        private static void DispatchQueuedWorkOncePerFrame()
        {
            if (State != MainThreadDispatcherLifecycleState.Ready)
                return;

            if (_instance == null || !IsMainThread())
                return;

            var frame = Time.frameCount;
            if (frame == Volatile.Read(ref _lastDispatchFrame))
                return;

            Volatile.Write(ref _lastDispatchFrame, frame);
            _instance.DrainQueueWithinFrameBudget();
        }

        // An idle frame allocates nothing and takes only the queue's own lock (#971). Internal for tests.
        internal void DrainQueueWithinFrameBudget()
        {
            if (!ReferenceEquals(_instance, this))
                return;

            var settings = SettingsSnapshot;
            var maxItems = settings.MaxItemsPerFrame;
            var budgetTicks = (long)Math.Max(1d, settings.MaxWorkTimeMs * Stopwatch.Frequency / 1000d);

            var processed = 0;
            var startTicks = Stopwatch.GetTimestamp();
            var lastItemStartTicks = startTicks;

            while (processed < maxItems)
            {
                if (Stopwatch.GetTimestamp() - startTicks >= budgetTicks)
                    break;

                if (!WorkQueue.TryDequeue(out var dequeued))
                    break;

                var now = Stopwatch.GetTimestamp();
                lastItemStartTicks = now;
                var latencyTicks = now - dequeued.EnqueueTimestamp;
                if (latencyTicks > 0)
                {
                    Interlocked.Add(ref _queueLatencyTicksTotal, latencyTicks);
                    Interlocked.Increment(ref _queueLatencySamples);
                }

                try
                {
                    dequeued.WorkItem.Execute();
                    if (dequeued.Kind == MainThreadDispatcherWorkKind.Control)
                        Interlocked.Increment(ref _executedControlItems);
                    else
                        Interlocked.Increment(ref _executedUserItems);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _dispatchExceptions);
                    Debug.LogException(ex);
                }

                processed++;
            }

            if (processed > 0)
                RecordDrain(processed, Stopwatch.GetTimestamp() - startTicks, lastItemStartTicks - startTicks - budgetTicks);
        }

        private static void RecordDrain(int processed, long drainTicks, long lateStartTicks)
        {
            // Main thread only (the drain loop), so plain compare-then-write cannot race another writer.
            if (processed > Volatile.Read(ref _maxDrainItems))
                Volatile.Write(ref _maxDrainItems, processed);
            if (drainTicks > Interlocked.Read(ref _maxDrainTicks))
                Interlocked.Exchange(ref _maxDrainTicks, drainTicks);
            if (lateStartTicks > Interlocked.Read(ref _maxDrainLateStartTicks))
                Interlocked.Exchange(ref _maxDrainLateStartTicks, lateStartTicks);
        }

        /// <summary>
        /// The <c>Application.lowMemory</c> handler: sheds up to
        /// <see cref="MainThreadDispatcherSettings.LowMemoryDropCount"/> queued user items. They fault with
        /// <see cref="MainThreadDispatchRejectedException"/> (<see cref="MainThreadDispatchRejectionReason.LowMemory"/>),
        /// not a cancellation, so callers such as the WebSocket bridge can tell the shed apart from their own
        /// cancellation and move lifecycle callbacks to the control lane (#972). Internal for tests.
        /// </summary>
        internal static void HandleLowMemory()
        {
            if (State != MainThreadDispatcherLifecycleState.Ready)
                return;

            var dropped = WorkQueue.DropUserWork(
                new MainThreadDispatchRejectedException(
                    MainThreadDispatchRejectionReason.LowMemory,
                    "MainThreadDispatcher dropped queued user work due to low-memory pressure."),
                SettingsSnapshot.LowMemoryDropCount);

            if (dropped > 0)
            {
                Debug.LogWarning(
                    "[TurboHTTP] MainThreadDispatcher low-memory shedding dropped " +
                    dropped +
                    " queued user work items.");
            }
        }
    }
}
