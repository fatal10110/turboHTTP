using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// The counter that bounds the table of recently reset streams (#1932) agrees with the table after every
    /// addition and removal, so the hard limit holds without <c>ConcurrentDictionary.Count</c>.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private const int RecentlyResetSoftLimit = 512;
        private const int RecentlyResetHardLimit = 1024;

        [Test]
        public void RecentlyResetCount_RepeatedAdditionsAndPruningByAge_AgreesWithTable()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, _, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());
                AssertRecentlyReset(conn, 0);

                conn.TrackRecentlyResetStream(1);
                conn.TrackRecentlyResetStream(3);
                conn.TrackRecentlyResetStream(5);
                AssertRecentlyReset(conn, 3);
                conn.TrackRecentlyResetStream(3);
                AssertRecentlyReset(conn, 3);

                await WaitForConditionAsync(() => clock.Pending(MaintenanceInterval) == 1, cts.Token);
                clock.Advance(MaintenanceInterval);
                conn.TrackRecentlyResetStream(3);
                AssertRecentlyReset(conn, 3);

                // Streams 1 and 5 reach the stall timeout one interval before stream 3 does.
                await TickMaintenanceUntilAsync(conn, clock, () => conn.RecentlyResetStreamCount <= 1, cts.Token);
                AssertRecentlyReset(conn, 1);
                Assert.IsTrue(conn.IsRecentlyResetStream(3), "recorded again later than the others");

                await TickMaintenanceUntilAsync(conn, clock, () => !conn.IsMaintenanceRunning, cts.Token);
                AssertRecentlyReset(conn, 0);
            });
        }

        [Test]
        public void RecentlyResetCount_OverHardLimit_TrimsOldestToSoftLimit()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, _, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());

                TrackDistinctTimes(conn, clock, 1, RecentlyResetHardLimit);
                AssertRecentlyReset(conn, RecentlyResetHardLimit);
                TrackDistinctTimes(conn, clock, 1, 1);
                AssertRecentlyReset(conn, RecentlyResetHardLimit);

                // One more goes over the limit. Stream 1, recorded again, is not among the oldest any more.
                TrackDistinctTimes(conn, clock, RecentlyResetHardLimit + 1, 1);
                AssertRecentlyReset(conn, RecentlyResetSoftLimit);
                Assert.IsTrue(conn.IsRecentlyResetStream(1));
                Assert.IsTrue(conn.IsRecentlyResetStream(RecentlyResetHardLimit + 1));
                int removed = RecentlyResetHardLimit + 1 - RecentlyResetSoftLimit;
                Assert.IsFalse(conn.IsRecentlyResetStream(removed + 1), "the newest of the removed ones");
                Assert.IsTrue(conn.IsRecentlyResetStream(removed + 2), "the oldest of the kept ones");

                // The counter did not drift: the next trim comes exactly at the limit again.
                int room = RecentlyResetHardLimit - RecentlyResetSoftLimit;
                TrackDistinctTimes(conn, clock, RecentlyResetHardLimit + 2, room);
                AssertRecentlyReset(conn, RecentlyResetHardLimit);
                TrackDistinctTimes(conn, clock, RecentlyResetHardLimit + 2 + room, 1);
                AssertRecentlyReset(conn, RecentlyResetSoftLimit);
            });
        }

        /// <summary>A trim decides on an entry it read earlier: the id may have been recorded again since.</summary>
        [Test]
        public void RecentlyResetCount_IdRecordedAgainWhileTrimRemovesIt_StaysAndCountsOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var clock = new VirtualTimerClock();
                var (conn, _, _) = await CreateInitializedConnectionAsync(cts.Token, testTuning: clock.Tune());

                TrackDistinctTimes(conn, clock, 7, 1);
                var readByTrim = GetRecentlyResetStreams(conn).Single();
                TrackDistinctTimes(conn, clock, 7, 1);
                Assert.IsFalse(conn.RemoveRecentlyResetStream(readByTrim), "the entry is newer than the one read");
                Assert.IsTrue(conn.IsRecentlyResetStream(7));
                AssertRecentlyReset(conn, 1);

                var current = GetRecentlyResetStreams(conn).Single();
                Assert.IsTrue(conn.RemoveRecentlyResetStream(current));
                Assert.IsFalse(conn.RemoveRecentlyResetStream(current), "a second trim removes nothing");
                AssertRecentlyReset(conn, 0);

                // The other order: the trim was first, so the id is a new entry.
                TrackDistinctTimes(conn, clock, 7, 1);
                AssertRecentlyReset(conn, 1);
            });
        }

        [Test]
        public void RecentlyResetCount_ConcurrentResetsAndTrims_AgreesWithTable()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(30000);
                var (conn, _, _) = await CreateInitializedConnectionAsync(cts.Token);
                // Slightly more ids than the hard limit: every pass trims, and records ids just being trimmed.
                const int ids = RecentlyResetHardLimit + 100;
                const int threads = 4;
                const int passes = 50;
                using (var start = new Barrier(threads))
                {
                    await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Factory.StartNew(
                        () =>
                        {
                            start.SignalAndWait(cts.Token);
                            for (int i = 0; i < ids * passes; i++)
                                conn.TrackRecentlyResetStream((i + thread) % ids);
                        },
                        cts.Token,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default)));
                }

                int count = conn.RecentlyResetStreamCount;
                AssertRecentlyReset(conn, count);
                Assert.That(count, Is.InRange(1, RecentlyResetHardLimit));
            });
        }

        // Each entry is a millisecond newer than the one before, whatever the resolution of the clock.
        private static void TrackDistinctTimes(Http2Connection conn, VirtualTimerClock clock, int firstId, int count)
        {
            for (int id = firstId; id < firstId + count; id++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1));
                conn.TrackRecentlyResetStream(id);
            }
        }

        // One interval at a time, and only once the loop finished the tick before.
        private static Task TickMaintenanceUntilAsync(
            Http2Connection conn, VirtualTimerClock clock, Func<bool> condition, CancellationToken ct) =>
            WaitForConditionAsync(
                () =>
                {
                    if (condition())
                        return true;
                    if (clock.Pending(MaintenanceInterval) == 1)
                        clock.Advance(MaintenanceInterval);
                    return condition();
                },
                ct);

        private static void AssertRecentlyReset(Http2Connection conn, int expected)
        {
            Assert.AreEqual(expected, GetRecentlyResetStreams(conn).Count, "entries in the table");
            Assert.AreEqual(expected, conn.RecentlyResetStreamCount, "the counter");
        }

        private static ConcurrentDictionary<int, long> GetRecentlyResetStreams(Http2Connection conn)
        {
            var field = typeof(Http2Connection).GetField(
                "_recentlyResetStreams", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            return (ConcurrentDictionary<int, long>)field.GetValue(conn);
        }
    }
}
