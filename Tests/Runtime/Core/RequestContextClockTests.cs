using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #554: RequestContext keeps no shared Stopwatch; its clock is read and stopped from any thread without a torn,
    /// decreasing or overshooting value, and it stops growing once stopped.
    /// </summary>
    [TestFixture]
    public sealed class RequestContextClockTests
    {
        private static RequestContext Create()
        {
            return new RequestContext(new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/clock")));
        }

        [Test]
        public void Context_HasNoStopwatchField()
        {
            foreach (var field in typeof(RequestContext).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                Assert.AreNotEqual(typeof(Stopwatch), field.FieldType, field.Name);
        }

        [Test]
        public void Stop_FreezesElapsed_AndRecordedEvents()
        {
            var context = Create();
            var before = context.Elapsed;

            var stopped = context.Stop();

            Assert.GreaterOrEqual(stopped, before);
            Assert.AreEqual(stopped, context.Elapsed);
            Assert.AreEqual(stopped, context.Stop());
            context.RecordEvent("after-stop");
            Assert.AreEqual(stopped, context.Timeline[0].Timestamp);
        }

        [Test]
        public void ConcurrentStopAndReads_AreMonotonicAndBounded()
        {
            const int Rounds = 300;
            const int ReadsPerRound = 400;
            const int Readers = 2;

            var contexts = new RequestContext[Rounds];
            var outer = new Stopwatch[Rounds];
            var finals = new TimeSpan[Rounds];
            var bounds = new TimeSpan[Rounds];
            var maxSeen = new TimeSpan[Readers, Rounds];
            var failures = new ConcurrentQueue<string>();
            for (var r = 0; r < Rounds; r++)
            {
                // The outer stopwatch starts before the context and is read after Stop returns: an upper bound.
                outer[r] = Stopwatch.StartNew();
                contexts[r] = Create();
            }

            using var barrier = new Barrier(Readers + 1);
            var threads = new Thread[Readers + 1];
            for (var t = 0; t < Readers; t++)
            {
                var reader = t;
                threads[t] = new Thread(() => Run(barrier, failures, () =>
                {
                    for (var r = 0; r < Rounds; r++)
                    {
                        barrier.SignalAndWait();
                        var context = contexts[r];
                        var previous = TimeSpan.Zero;
                        for (var i = 0; i < ReadsPerRound; i++)
                        {
                            if (i % 100 == 0)
                                context.RecordEvent("read");
                            var value = context.Elapsed;
                            if (value < previous)
                                failures.Enqueue($"round {r}: Elapsed went from {previous.Ticks} to {value.Ticks} ticks");
                            previous = value;
                        }

                        maxSeen[reader, r] = previous;
                        barrier.SignalAndWait();
                    }
                }));
            }

            threads[Readers] = new Thread(() => Run(barrier, failures, () =>
            {
                for (var r = 0; r < Rounds; r++)
                {
                    barrier.SignalAndWait();
                    // Vary where the stop lands among the readers' reads.
                    for (var i = 0; i < r % 64; i++)
                        _ = contexts[r].Elapsed;
                    finals[r] = contexts[r].Stop();
                    bounds[r] = outer[r].Elapsed;
                    barrier.SignalAndWait();
                }
            }));

            foreach (var thread in threads)
                thread.Start();
            foreach (var thread in threads)
                Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(60)), "a worker did not finish");

            Assert.IsTrue(failures.IsEmpty, string.Join(Environment.NewLine, failures.ToArray()));
            for (var r = 0; r < Rounds; r++)
            {
                var final = finals[r];
                Assert.GreaterOrEqual(final, TimeSpan.Zero);
                // One tick of slack for the two clocks rounding timestamps to TimeSpan ticks separately.
                Assert.LessOrEqual(final.Ticks, bounds[r].Ticks + 1, "round " + r);
                Assert.AreEqual(final, contexts[r].Elapsed, "round " + r);
                for (var t = 0; t < Readers; t++)
                    Assert.LessOrEqual(maxSeen[t, r], final, "round " + r);

                foreach (var evt in contexts[r].Timeline)
                {
                    Assert.LessOrEqual(evt.Timestamp, final, "round " + r);
                    Assert.GreaterOrEqual(evt.Timestamp, TimeSpan.Zero, "round " + r);
                }
            }
        }

        private static void Run(Barrier barrier, ConcurrentQueue<string> failures, Action body)
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex.GetType().Name + ": " + ex.Message);
                // Let the other workers finish their rounds instead of waiting for this one.
                barrier.RemoveParticipant();
            }
        }
    }
}
