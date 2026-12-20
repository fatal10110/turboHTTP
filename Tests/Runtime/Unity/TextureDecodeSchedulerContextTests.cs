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
    /// A decode completed on a thread whose <see cref="SynchronizationContext"/> is not the default one
    /// (Unity's main thread) does not resume the scheduler inline: the runtime queues the
    /// <c>ConfigureAwait(false)</c> continuation to the thread pool. The backlog still drains there,
    /// outside the lock and within the concurrency limit (#1001, #1510).
    /// </summary>
    public class TextureDecodeSchedulerContextTests
    {
        private const int Backlog = 16;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        public void DrainBacklog_BlockerCompletedUnderNonDefaultContext_DrainsOnThePool()
        {
            var scheduler = TextureDecodeScheduler.Shared;
            var saved = scheduler.GetOptions();
            var before = scheduler.GetMetrics();
            Assert.AreEqual(0, before.ActiveWorkers, "no decode is running before the test");
            Assert.AreEqual(0, before.QueueDepth, "no decode is queued before the test");

            var previousContext = SynchronizationContext.Current;
            var blocker = new TaskCompletionSource<Texture2D>();
            var sync = new object();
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
                var all = new Task[Backlog + 1];
                all[0] = scheduler.ScheduleAsync(_ => blocker.Task, CancellationToken.None);
                for (var i = 1; i <= Backlog; i++)
                {
                    all[i] = scheduler.ScheduleAsync(
                        _ =>
                        {
                            lock (sync)
                            {
                                if (scheduler.IsGateHeldByCurrentThread)
                                    gateHeld++;

                                maxActive = Math.Max(maxActive, scheduler.GetMetrics().ActiveWorkers);
                                frameCounts.Add(new StackTrace().FrameCount);
                            }

                            return Task.FromResult<Texture2D>(null);
                        },
                        CancellationToken.None);
                }

                Assert.AreEqual(Backlog, scheduler.GetMetrics().QueueDepth, "the backlog waits behind the running decode");

                SynchronizationContext.SetSynchronizationContext(new NonDefaultSynchronizationContext());
                blocker.SetResult(null);
                SynchronizationContext.SetSynchronizationContext(previousContext);

                // The last decode's finally releases its slot after its result is set, so wait for the
                // counters too. Both waits are bounded by AssertAsync, not by a sleep.
                AssertAsync.Run(
                    async () =>
                    {
                        await Task.WhenAll(all).ConfigureAwait(false);
                        while (scheduler.GetMetrics().Completed - before.Completed < Backlog + 1)
                            await Task.Yield();
                    },
                    Bound);

                lock (sync)
                {
                    Assert.AreEqual(Backlog, frameCounts.Count, "the whole backlog drained");
                    Assert.AreEqual(0, gateHeld, "no decode delegate ran while the scheduler lock was held");
                    Assert.AreEqual(1, maxActive, "MaxConcurrentDecodes = 1 is honoured");
                    Assert.AreEqual(
                        frameCounts[0],
                        frameCounts[Backlog - 1],
                        "the stack does not grow per drained item: " + string.Join(",", frameCounts));
                }

                var after = scheduler.GetMetrics();
                Assert.AreEqual(0, after.ActiveWorkers);
                Assert.AreEqual(0, after.QueueDepth);
                Assert.AreEqual(Backlog + 1, after.Scheduled - before.Scheduled);
                Assert.AreEqual(Backlog + 1, after.Completed - before.Completed);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                blocker.TrySetResult(null);
                scheduler.Configure(saved);
            }
        }

        // Any SynchronizationContext subtype makes the runtime refuse to inline the continuation; this
        // one is never pumped, so nothing the scheduler does may depend on it.
        private sealed class NonDefaultSynchronizationContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state)
            {
            }
        }
    }

    /// <summary>
    /// Clears the calling thread's <see cref="SynchronizationContext"/> until disposed, then restores
    /// it. With no context, completing a <see cref="TaskCompletionSource{TResult}"/> runs a waiting
    /// <c>ConfigureAwait(false)</c> continuation inline; under Unity's main-thread context the runtime
    /// queues it to the thread pool (#1510).
    /// </summary>
    internal sealed class NoSynchronizationContextScope : IDisposable
    {
        private readonly SynchronizationContext _previous = SynchronizationContext.Current;

        public NoSynchronizationContextScope()
        {
            SynchronizationContext.SetSynchronizationContext(null);
        }

        public void Dispose()
        {
            SynchronizationContext.SetSynchronizationContext(_previous);
        }
    }
}
