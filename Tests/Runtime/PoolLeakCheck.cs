using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// The process-wide ownership counters a test must leave where it found them (#894): arrays rented from
    /// <see cref="ByteArrayPool"/> and not returned or abandoned, pooled
    /// <c>Http2Stream</c> instances not handed back, and streaming responses
    /// finalized without Dispose (<see cref="StreamingResponseLeakCheck"/>).
    /// </summary>
    internal readonly struct PoolCounters
    {
        public readonly long ByteArrays;
        public readonly long Http2Streams;
        public readonly long UndisposedStreamingResponses;
        public readonly long AbandonedByteArrays;
        public readonly long ByteArrayRents;

        private PoolCounters(
            ByteArrayPoolDiagnostics byteArrays,
            long http2Streams,
            long undisposedStreamingResponses)
        {
            ByteArrays = byteArrays.ActiveCount;
            AbandonedByteArrays = byteArrays.AbandonCount;
            ByteArrayRents = byteArrays.RentCount;
            Http2Streams = http2Streams;
            UndisposedStreamingResponses = undisposedStreamingResponses;
        }

        public static PoolCounters Capture() => new PoolCounters(
            ByteArrayPool.GetDiagnostics(),
            Http2StreamPool.GetDiagnostics().ActiveCount,
            UHttpStreamingResponse.UndisposedFinalizedCountForTesting);

        /// <summary>The counters that grew since <paramref name="begin"/>, or null when none did.</summary>
        public string DescribeGrowthSince(PoolCounters begin)
        {
            StringBuilder growth = null;
            Append(ref growth, "ByteArrayPool arrays outstanding", ByteArrays - begin.ByteArrays);
            Append(ref growth, "Http2Stream instances outstanding", Http2Streams - begin.Http2Streams);
            Append(ref growth, "UHttpStreamingResponse instances finalized without Dispose", UndisposedStreamingResponses - begin.UndisposedStreamingResponses);
            return growth?.ToString();
        }

        /// <summary>
        /// How many of the arrays rented since <paramref name="begin"/> were abandoned to the GC. An array that was
        /// already outstanding at <paramref name="begin"/> and is gone now belongs to an earlier test's work that
        /// finished during this one, so it is not counted.
        /// </summary>
        public long ArraysAbandonedSince(PoolCounters begin)
        {
            long earlierTestsArrays = Math.Max(0, begin.ByteArrays - ByteArrays);
            return Math.Max(0, AbandonedByteArrays - begin.AbandonedByteArrays - earlierTestsArrays);
        }

        /// <summary>
        /// Who rented the arrays that were rented since <paramref name="begin"/> and are still outstanding (#1719):
        /// size, thread, the test whose execution flow made the rent, and its stack. The list is read after the counters:
        /// an array that came back in between is missing. Null when rents are not recorded.
        /// </summary>
        public static string DescribeOutstandingRentsSince(PoolCounters begin)
        {
            var outstanding = ByteArrayPool.GetOutstandingRentsAfter(begin.ByteArrayRents);
            if (outstanding == null)
                return null;

            var text = new StringBuilder();
            text.Append("Arrays rented since SetUp and still outstanding: ").Append(outstanding.Count);
            for (int i = 0; i < outstanding.Count && i < MaxDescribedRents; i++)
            {
                var rent = outstanding[i];
                text.Append("\n#").Append(rent.RentNumber - begin.ByteArrayRents).Append(" since SetUp, ")
                    .Append(rent.Length).Append(" bytes, thread ").Append(rent.ThreadId)
                    .Append(", started by ").Append(rent.Scope ?? "a flow without a test name").Append(", rented\n")
                    .Append(rent.Site.ToString().TrimEnd());
            }

            return text.ToString();
        }

        private const int MaxDescribedRents = 8;

        private static void Append(ref StringBuilder growth, string what, long delta)
        {
            // A negative delta is an earlier test's work finishing during this one; only growth is this test's.
            if (delta <= 0)
                return;
            growth = growth == null ? new StringBuilder() : growth.Append("; ");
            growth.Append('+').Append(delta).Append(' ').Append(what);
        }
    }

    /// <summary>
    /// SetUp/TearDown helper over <see cref="PoolCounters"/> (#894). <see cref="Begin"/> finalizes what is already
    /// unreachable, so earlier tests' drops are counted before this test starts; <see cref="AssertNoLeakSince"/>
    /// fails the test when a counter grew. Connections release their buffers when their read loops unwind, which
    /// may finish after the test disposed them, so the check polls (bounded, never deciding a pass by time) until
    /// the counters are back. The counters are process-wide: use it only in fixtures that dispose every client,
    /// transport, connection and response they create, and never with parallel tests.
    /// </summary>
    internal static class PoolLeakCheck
    {
        /// <summary>How long a counter may stay above its SetUp value while background work unwinds.</summary>
        public const int DefaultSettleTimeoutMs = 5000;

        /// <summary>
        /// NUnit property naming the open issue of a leak the check found and that is not fixed yet:
        /// <c>[Property(PoolLeakCheck.KnownLeakProperty, "#1556")]</c>. <see cref="PoolLeakCheckedFixture"/> skips
        /// the check for that test only; the issue removes the property with its fix.
        /// </summary>
        public const string KnownLeakProperty = "PoolLeakCheck.KnownLeak";

        /// <summary>
        /// NUnit property for a test in which the product abandons a pooled array on purpose, because a pending read
        /// or write may still use it; the value says which:
        /// <c>[Property(PoolLeakCheck.DeliberateAbandonProperty, "cancelled body read")]</c>.
        /// <see cref="PoolLeakCheckedFixture"/> then skips only <see cref="AssertNoArrayAbandonedSince"/>; the other
        /// counters are still compared. Never use it for a response the test did not dispose.
        /// </summary>
        public const string DeliberateAbandonProperty = "PoolLeakCheck.DeliberateAbandon";

        // CoreCLR (the Unity-free unit job) finalizes every unreachable object in one collection. Unity's Mono and
        // IL2CPP collector scans stacks conservatively, so there a dropped response may be finalized at any time.
        private static readonly bool s_preciseGc =
#if ENABLE_IL2CPP && !UNITY_EDITOR
            false;
#else
            Type.GetType("Mono.Runtime") == null &&
            RuntimeInformation.FrameworkDescription.StartsWith(".NET ", StringComparison.Ordinal);
#endif

        internal static PoolCounters Begin()
        {
            DrainFinalizers();
            return PoolCounters.Capture();
        }

        /// <summary>
        /// <see cref="Begin"/> for a [SetUp]: also records who rents each array from here on (#1719), so a failure
        /// names the holder. The fixture's [TearDown] ends it with <see cref="AssertNoLeakSince"/> or
        /// <see cref="EndRecording"/>.
        /// </summary>
        internal static PoolCounters BeginRecordingRents()
        {
            DrainFinalizers();
            // Before the snapshot, so every array rented after it is recorded.
            ByteArrayPool.StartRecordingRents();
            ByteArrayPool.RentScope = TestContext.CurrentContext.Test.FullName;
            return PoolCounters.Capture();
        }

        /// <summary>Ends <see cref="BeginRecordingRents"/>: the records keep their arrays reachable, and a recorded rent allocates.</summary>
        internal static void EndRecording()
        {
            ByteArrayPool.StopRecordingRents();
            ByteArrayPool.RentScope = null;
        }

        /// <summary>How a settle wait went: a long gap between two checks means the process hardly ran.</summary>
        private sealed class SettleTrace
        {
            internal int Checks;
            internal long ElapsedMs;
            internal long LongestGapMs;

            /// <summary>What the holders wait for, read once when the wait is already long; null after a short one.</summary>
            internal string HoldersWhileWaiting;
        }

        // A settle wait that takes longer than this part of its bound is about to fail or nearly did.
        private const int DescribeHoldersAfterPart = 5;

        /// <summary>
        /// Polls until no counter is above <paramref name="begin"/>; returns null then, or the growth still left
        /// after <paramref name="settleTimeoutMs"/> (0: check once).
        /// </summary>
        internal static Task<string> FindLeaksSinceAsync(PoolCounters begin, int settleTimeoutMs = DefaultSettleTimeoutMs) =>
            FindLeaksSinceAsync(begin, settleTimeoutMs, new SettleTrace(), null);

        private static async Task<string> FindLeaksSinceAsync(
            PoolCounters begin, int settleTimeoutMs, SettleTrace trace, Func<string> describeHolders)
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                DrainFinalizers();
                string growth = PoolCounters.Capture().DescribeGrowthSince(begin);
                long now = elapsed.ElapsedMilliseconds;
                trace.Checks++;
                trace.LongestGapMs = Math.Max(trace.LongestGapMs, now - trace.ElapsedMs);
                trace.ElapsedMs = now;
                if (growth == null || elapsed.ElapsedMilliseconds >= settleTimeoutMs)
                    return growth;
                if (describeHolders != null && trace.HoldersWhileWaiting == null && now >= settleTimeoutMs / DescribeHoldersAfterPart)
                    trace.HoldersWhileWaiting = $"After {now} ms of the settle wait:\n{describeHolders()}";
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Null when no counter is above <paramref name="begin"/> within the settle bound, else the failure message.
        /// The verdict is final at the bound. Only then does the message look on for up to the same time, to say
        /// whether the counters came back late or stay up (#1719), and add <paramref name="describeHolders"/>: as
        /// read during a long wait, at the verdict, and at the end when the counters are still up.
        /// </summary>
        internal static async Task<string> DescribeLeakSinceAsync(
            PoolCounters begin, int settleTimeoutMs = DefaultSettleTimeoutMs, Func<string> describeHolders = null)
        {
            var trace = new SettleTrace();
            string growth = await FindLeaksSinceAsync(begin, settleTimeoutMs, trace, describeHolders).ConfigureAwait(false);
            if (growth == null)
                return null;

            // Read first: whatever is held right now is the closest to what the verdict saw.
            string rents = PoolCounters.DescribeOutstandingRentsSince(begin);
            string holders = describeHolders?.Invoke();
            var late = new SettleTrace();
            string left = await FindLeaksSinceAsync(begin, settleTimeoutMs, late, null).ConfigureAwait(false);
            string holdersAtEnd = left == null ? null : describeHolders?.Invoke();

            var message = new StringBuilder("Pooled resources this test did not give back (#894): ").Append(growth)
                .Append(". Dispose every client, transport, connection and response on every path, and return every rented buffer once (testing.md).")
                .Append("\nSettle wait: ").Append(trace.Checks).Append(" checks in ").Append(trace.ElapsedMs)
                .Append(" ms, longest gap ").Append(trace.LongestGapMs).Append(" ms. ");
            if (left == null)
                message.Append("Late, not lost: the counters were back ").Append(late.ElapsedMs).Append(" ms after the verdict.");
            else
                message.Append("Still there ").Append(late.ElapsedMs).Append(" ms after the verdict: ").Append(left).Append('.');
            if (rents != null)
                message.Append('\n').Append(rents);
            if (trace.HoldersWhileWaiting != null)
                message.Append('\n').Append(trace.HoldersWhileWaiting);
            if (!string.IsNullOrEmpty(holders))
                message.Append("\nAt the verdict:\n").Append(holders);
            if (!string.IsNullOrEmpty(holdersAtEnd))
                message.Append("\nAt the end:\n").Append(holdersAtEnd);
            return message.ToString();
        }

        /// <summary>
        /// Fails the running test when a counter is still above <paramref name="begin"/> after the settle bound, and
        /// ends the recording of <see cref="BeginRecordingRents"/>.
        /// </summary>
        internal static void AssertNoLeakSince(
            PoolCounters begin, int settleTimeoutMs = DefaultSettleTimeoutMs, Func<string> describeHolders = null)
        {
            string leak = null;
            try
            {
                AssertAsync.Run(async () =>
                    leak = await DescribeLeakSinceAsync(begin, settleTimeoutMs, describeHolders).ConfigureAwait(false));
            }
            finally
            {
                EndRecording();
            }

            if (leak != null)
                Assert.Fail(leak);
        }

        /// <summary>
        /// Fails the running test when it abandoned a pooled array to the GC. A response dropped without Dispose
        /// passes <see cref="AssertNoLeakSince"/> once its finalizer abandoned the body array, and fails it where the
        /// collector still sees a stale reference (#1646, the Linux player); this reports the drop on every run
        /// (#1655). Call it after <see cref="AssertNoLeakSince"/>, which collects and waits until no array of this
        /// test is still to be abandoned. No-op without a precise collector.
        /// </summary>
        internal static void AssertNoArrayAbandonedSince(PoolCounters begin)
        {
            if (!s_preciseGc)
                return;

            long abandoned = PoolCounters.Capture().ArraysAbandonedSince(begin);
            if (abandoned != 0)
            {
                Assert.Fail("This test abandoned " + abandoned + " pooled array(s) to the GC (#1655). Either it dropped a "
                    + "response with a body without Dispose (dispose it), or the product abandoned a buffer that pending "
                    + "I/O may still write to (mark the test with PoolLeakCheck." + nameof(DeliberateAbandonProperty) + ").");
            }
        }

        /// <summary>
        /// Runs the finalizers of what is already unreachable. <see cref="ByteArrayPoolDiagnostics.ActiveCount"/> is
        /// process-wide and drops when a finalizer abandons an array an earlier test never disposed, so a collection
        /// between two reads fails a correct test (#1988). Call this in [SetUp], or in the test before its first read;
        /// <c>check_repo.py poolbaseline</c> finds a fixture that does not. A <see cref="PoolLeakCheckedFixture"/>
        /// already does it.
        /// </summary>
        internal static void DrainFinalizers()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>
    /// Base class for fixtures whose every test must leave the pool and streaming-response counters where it found
    /// them (#894, <see cref="PoolLeakCheck"/>). NUnit runs this [SetUp] before the fixture's own and this
    /// [TearDown] after the fixture's own, so the fixture's cleanup has run when the counters are compared.
    /// </summary>
    public abstract class PoolLeakCheckedFixture
    {
        private PoolCounters _poolCountersAtSetUp;

        [SetUp]
        public void CapturePoolCounters()
        {
            _poolCountersAtSetUp = PoolLeakCheck.BeginRecordingRents();
        }

        [TearDown]
        public void AssertNoPoolLeak()
        {
            var properties = TestContext.CurrentContext.Test.Properties;
            if (properties.ContainsKey(PoolLeakCheck.KnownLeakProperty))
            {
                PoolLeakCheck.EndRecording();
                return;
            }

            PoolLeakCheck.AssertNoLeakSince(_poolCountersAtSetUp);
            if (!properties.ContainsKey(PoolLeakCheck.DeliberateAbandonProperty))
                PoolLeakCheck.AssertNoArrayAbandonedSince(_poolCountersAtSetUp);
        }
    }
}
