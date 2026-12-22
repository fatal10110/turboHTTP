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
    /// <see cref="ByteArrayPool"/> and not returned or abandoned, pooled <c>ParsedResponse</c>,
    /// <c>HeaderParseScratch</c> and <c>Http2Stream</c> instances not handed back, and streaming responses
    /// finalized without Dispose (<see cref="StreamingResponseLeakCheck"/>).
    /// </summary>
    internal readonly struct PoolCounters
    {
        public readonly long ByteArrays;
        public readonly long ParsedResponses;
        public readonly long HeaderParseScratch;
        public readonly long Http2Streams;
        public readonly long UndisposedStreamingResponses;
        public readonly long AbandonedByteArrays;

        private PoolCounters(
            ByteArrayPoolDiagnostics byteArrays,
            long parsedResponses,
            long headerParseScratch,
            long http2Streams,
            long undisposedStreamingResponses)
        {
            ByteArrays = byteArrays.ActiveCount;
            AbandonedByteArrays = byteArrays.AbandonCount;
            ParsedResponses = parsedResponses;
            HeaderParseScratch = headerParseScratch;
            Http2Streams = http2Streams;
            UndisposedStreamingResponses = undisposedStreamingResponses;
        }

        public static PoolCounters Capture() => new PoolCounters(
            ByteArrayPool.GetDiagnostics(),
            ParsedResponsePool.GetDiagnostics().ActiveCount,
            HeaderParseScratchPool.GetDiagnostics().ActiveCount,
            Http2StreamPool.GetDiagnostics().ActiveCount,
            UHttpStreamingResponse.UndisposedFinalizedCountForTesting);

        /// <summary>The counters that grew since <paramref name="begin"/>, or null when none did.</summary>
        public string DescribeGrowthSince(PoolCounters begin)
        {
            StringBuilder growth = null;
            Append(ref growth, "ByteArrayPool arrays outstanding", ByteArrays - begin.ByteArrays);
            Append(ref growth, "ParsedResponse instances outstanding", ParsedResponses - begin.ParsedResponses);
            Append(ref growth, "HeaderParseScratch instances outstanding", HeaderParseScratch - begin.HeaderParseScratch);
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
            CollectAndFinalize();
            return PoolCounters.Capture();
        }

        /// <summary>
        /// Polls until no counter is above <paramref name="begin"/>; returns null then, or the growth still left
        /// after <paramref name="settleTimeoutMs"/> (0: check once).
        /// </summary>
        internal static async Task<string> FindLeaksSinceAsync(PoolCounters begin, int settleTimeoutMs = DefaultSettleTimeoutMs)
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                CollectAndFinalize();
                string growth = PoolCounters.Capture().DescribeGrowthSince(begin);
                if (growth == null || elapsed.ElapsedMilliseconds >= settleTimeoutMs)
                    return growth;
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        /// <summary>Fails the running test when a counter is still above <paramref name="begin"/> after the settle bound.</summary>
        internal static void AssertNoLeakSince(PoolCounters begin, int settleTimeoutMs = DefaultSettleTimeoutMs)
        {
            string growth = null;
            AssertAsync.Run(async () => growth = await FindLeaksSinceAsync(begin, settleTimeoutMs).ConfigureAwait(false));
            if (growth != null)
            {
                Assert.Fail("Pooled resources this test did not give back (#894): " + growth
                    + ". Dispose every client, transport, connection and response on every path, and return every rented buffer once (testing.md).");
            }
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

        private static void CollectAndFinalize()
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
            _poolCountersAtSetUp = PoolLeakCheck.Begin();
        }

        [TearDown]
        public void AssertNoPoolLeak()
        {
            var properties = TestContext.CurrentContext.Test.Properties;
            if (properties.ContainsKey(PoolLeakCheck.KnownLeakProperty))
                return;

            PoolLeakCheck.AssertNoLeakSince(_poolCountersAtSetUp);
            if (!properties.ContainsKey(PoolLeakCheck.DeliberateAbandonProperty))
                PoolLeakCheck.AssertNoArrayAbandonedSince(_poolCountersAtSetUp);
        }
    }
}
