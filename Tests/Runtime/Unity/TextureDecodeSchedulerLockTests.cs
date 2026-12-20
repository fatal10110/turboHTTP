using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;
using UnityEngine;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="TextureDecodeScheduler"/> starts decode delegates outside its lock and drains a
    /// backlog of synchronously finishing decodes in a loop, not one stack level per item (#1001).
    /// Each test runs with no <see cref="SynchronizationContext"/>, so completing a test-owned decode
    /// runs the scheduler's continuation inline on the test thread; under Unity's main-thread context
    /// the runtime queues it to the thread pool instead (#1510, see
    /// <see cref="TextureDecodeSchedulerContextTests"/> for that path).
    /// </summary>
    public class TextureDecodeSchedulerLockTests
    {
        private const int Backlog = 32;

        [Test]
        public void DrainBacklog_SynchronousDecodes_RunOutsideTheLockWithoutRecursion()
        {
            var scheduler = TextureDecodeScheduler.Shared;
            var saved = scheduler.GetOptions();
            var before = scheduler.GetMetrics();
            Assert.AreEqual(0, before.ActiveWorkers, "no decode is running before the test");
            Assert.AreEqual(0, before.QueueDepth, "no decode is queued before the test");

            // Completed by the test thread; with no SynchronizationContext its continuation (the
            // running decode's finally, which starts the backlog) runs inline on this thread.
            using var inline = new NoSynchronizationContextScope();
            var blocker = new TaskCompletionSource<Texture2D>();
            var frameCounts = new List<int>(Backlog);
            var gateHeld = 0;
            var maxActive = 0;

            scheduler.Configure(new TextureDecodeSchedulerOptions
            {
                MaxConcurrentDecodes = 1,
                MaxQueuedDecodes = Backlog + 1
            });
            try
            {
                var running = scheduler.ScheduleAsync(_ => blocker.Task, CancellationToken.None);

                var queued = new Task<ScheduledTextureDecodeResult>[Backlog];
                for (var i = 0; i < Backlog; i++)
                {
                    queued[i] = scheduler.ScheduleAsync(
                        _ =>
                        {
                            if (scheduler.IsGateHeldByCurrentThread)
                                gateHeld++;

                            maxActive = Math.Max(maxActive, scheduler.GetMetrics().ActiveWorkers);
                            frameCounts.Add(new StackTrace().FrameCount);
                            return Task.FromResult<Texture2D>(null);
                        },
                        CancellationToken.None);
                }

                Assert.AreEqual(Backlog, scheduler.GetMetrics().QueueDepth, "the backlog waits behind the running decode");
                Assert.AreEqual(0, frameCounts.Count, "no queued decode started yet");

                blocker.SetResult(null);

                Assert.IsTrue(running.IsCompleted, "the running decode finished");
                Assert.AreEqual(Backlog, frameCounts.Count, "the whole backlog drained synchronously");
                for (var i = 0; i < Backlog; i++)
                    Assert.IsTrue(queued[i].IsCompleted, "queued decode " + i + " finished");

                Assert.AreEqual(0, gateHeld, "no decode delegate ran while the scheduler lock was held");
                Assert.AreEqual(1, maxActive, "MaxConcurrentDecodes = 1 is honoured");
                Assert.AreEqual(
                    frameCounts[0],
                    frameCounts[Backlog - 1],
                    "the stack does not grow per drained item: " + string.Join(",", frameCounts));

                var after = scheduler.GetMetrics();
                Assert.AreEqual(0, after.ActiveWorkers);
                Assert.AreEqual(0, after.QueueDepth);
                Assert.AreEqual(Backlog + 1, after.Scheduled - before.Scheduled);
                Assert.AreEqual(Backlog + 1, after.Completed - before.Completed);
            }
            finally
            {
                blocker.TrySetResult(null);
                scheduler.Configure(saved);
            }
        }

        [Test]
        public void Configure_RaisingTheLimit_StartsQueuedDecodesOutsideTheLock()
        {
            var scheduler = TextureDecodeScheduler.Shared;
            var saved = scheduler.GetOptions();
            Assert.AreEqual(0, scheduler.GetMetrics().ActiveWorkers, "no decode is running before the test");

            // The completions below run the scheduler's continuations inline on this thread.
            using var inline = new NoSynchronizationContextScope();
            var blocker = new TaskCompletionSource<Texture2D>();
            var second = new TaskCompletionSource<Texture2D>();
            var gateHeld = -1;

            scheduler.Configure(new TextureDecodeSchedulerOptions { MaxConcurrentDecodes = 1, MaxQueuedDecodes = 4 });
            try
            {
                var running = scheduler.ScheduleAsync(_ => blocker.Task, CancellationToken.None);
                var waiting = scheduler.ScheduleAsync(
                    _ =>
                    {
                        gateHeld = scheduler.IsGateHeldByCurrentThread ? 1 : 0;
                        return second.Task;
                    },
                    CancellationToken.None);
                Assert.AreEqual(-1, gateHeld, "the second decode waits for a slot");

                scheduler.Configure(new TextureDecodeSchedulerOptions { MaxConcurrentDecodes = 2, MaxQueuedDecodes = 4 });

                Assert.AreEqual(0, gateHeld, "Configure started the queued decode after releasing the lock");
                Assert.AreEqual(2, scheduler.GetMetrics().ActiveWorkers);

                blocker.SetResult(null);
                second.SetResult(null);
                Assert.IsTrue(running.IsCompleted);
                Assert.IsTrue(waiting.IsCompleted);
                Assert.AreEqual(0, scheduler.GetMetrics().ActiveWorkers);
            }
            finally
            {
                blocker.TrySetResult(null);
                second.TrySetResult(null);
                scheduler.Configure(saved);
            }
        }
    }
}
