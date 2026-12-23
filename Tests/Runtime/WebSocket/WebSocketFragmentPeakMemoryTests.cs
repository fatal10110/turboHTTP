#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1096: a fragmented message never holds more than twice its size, rented and allocated arrays together, for sizes
    /// on both sides of every power of two. The assembler is driven directly, so that nothing else allocates. Compiled
    /// for .NET only, where the per-thread allocation counter is exact and the shared pool reports its rents.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketFragmentPeakMemoryTests
    {
        private const int KiB = 1024;
        private const int MiB = 1024 * KiB;

        // An array's object header, length and alignment on a 64-bit runtime, which the heap counter includes.
        private const int ArrayOverhead = 24 + 7;

        // Heap arrays of one message: the message itself and the last bytes of the chunks, below the pool's smallest
        // array; a message that starts with fragments below that size has up to four chunks and one piece more.
        private const int MaxHeapArrays = 2;
        private const int MaxHeapArraysTinyStart = 7;

        private static IEnumerable<int> Exponents() => Enumerable.Range(0, 23);

        [TestCaseSource(nameof(Exponents))]
        public void PeakIsAtMostTwiceTheMessage_AroundPowerOfTwo(int exponent)
        {
            int power = 1 << exponent;
            using var meter = new HeldBytesMeter();
            var worst = (Ratio: 0.0, Text: "");
            foreach (int size in new[] { power - 1, power, power + 1, power + power / 2 }.Distinct().Where(s => s > 0))
            {
                foreach (var fragments in Splits(size))
                {
                    int overhead = ArrayOverhead * (fragments[0] < 16 ? MaxHeapArraysTinyStart : MaxHeapArrays);
                    long maxPeak = 2L * size + overhead;
                    int maxAllocated = size + 15 + overhead;
                    Measure(meter, fragments, maxPeak, maxAllocated);
                    string text =
                        $"{size} bytes in {fragments.Length} fragments of {fragments[0]}, last {fragments[^1]}: " +
                        $"peak {meter.Peak}, allocated {meter.Allocated}, {meter.Rents} rents";

                    Assert.GreaterOrEqual(meter.Peak, size, "test premise: the meter sees the arrays. " + text);
                    Assert.LessOrEqual(meter.Peak, maxPeak, text);
                    Assert.LessOrEqual(meter.Allocated, maxAllocated, "garbage of one message. " + text);
                    Assert.LessOrEqual(meter.Rents, 3 * (exponent + 1), "rents must not follow the fragment count. " + text);

                    double ratio = (double)meter.Peak / size;
                    if (ratio > worst.Ratio)
                        worst = (ratio, text);
                }
            }

            TestContext.WriteLine($"[#1096] worst {worst.Ratio:0.000}x: {worst.Text}");
        }

        // Object headers hide a few bytes too many in the measurement above when the message is small, so here every size up
        // to 1100 is checked in array lengths, without headers. The assembler's one step that holds more than its chunks
        // before the message array exists, the shrinking of the last chunk, is run on its own to see both sums.
        [Test]
        public void SmallMessages_ArrayLengthsHeldAreAtMostTwiceTheMessage()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var chunksField = typeof(MessageAssembler).GetField("_chunks", flags);
            var shrink = typeof(MessageAssembler).GetMethod("ShrinkLastChunk", flags);
            var lease = new WebSocketFrameReadLease();
            var assembler = new MessageAssembler();
            var chunks = (List<byte[]>)chunksField.GetValue(assembler);
            int shrunk = 0;

            for (int size = 1; size <= 1100; size++)
            {
                foreach (var fragments in Splits(size))
                {
                    string text = $"{size} bytes in {fragments.Length} fragments of {fragments[0]}, last {fragments[^1]}";
                    int staged = 0;
                    for (int i = 0; i < fragments.Length - 1; i++)
                    {
                        Stage(assembler, i, isFinal: false, fragments[i]);
                        staged += fragments[i];
                        Assert.LessOrEqual(chunks.Sum(c => c.Length), 2 * staged, "chunks. " + text);
                        Assert.IsFalse(assembler.TryAssemble(Lease(lease, i, isFinal: false), out _));
                    }

                    int held = chunks.Sum(c => c.Length);
                    if (chunks.Count > 1 && held > size)
                    {
                        int last = chunks[^1].Length;
                        shrink.Invoke(assembler, new object[] { size });
                        int shrunkTo = chunks.Sum(c => c.Length);
                        int pieces = shrunkTo - (held - last);
                        Assert.LessOrEqual(held + pieces, 2 * size, "while shrinking. " + text);
                        held = shrunkTo;
                        shrunk++;
                    }

                    var first = chunks.FirstOrDefault();
                    Stage(assembler, fragments.Length - 1, isFinal: true, fragments[^1]);
                    Assert.IsTrue(assembler.TryAssemble(
                        Lease(lease, fragments.Length - 1, isFinal: true), out var message));
                    var array = message.DetachPayloadBuffer(out int length, out bool pooled);
                    if (pooled)
                        ByteArrayPool.Return(array);

                    Assert.AreEqual(size, length);
                    long peak = ReferenceEquals(array, first) ? held : (long)held + array.Length;
                    Assert.LessOrEqual(peak, 2L * size, "with the message array. " + text);
                }
            }

            Assert.Greater(shrunk, 0, "test premise: some messages shrink their last chunk");
        }

        private static WebSocketFrameReadLease Lease(WebSocketFrameReadLease lease, int index, bool isFinal)
        {
            var opcode = index == 0 ? WebSocketOpcode.Binary : WebSocketOpcode.Continuation;
            lease.Assign(new WebSocketFrame(opcode, isFinal, false, 0, default, 0), null, 0);
            return lease;
        }

        private static void Stage(MessageAssembler assembler, int index, bool isFinal, int length)
        {
            assembler.StageFragment(
                index == 0 ? WebSocketOpcode.Binary : WebSocketOpcode.Continuation, 0, isFinal, length);
            for (int missing = length; missing > 0;)
                missing -= assembler.TakeSegment(missing).Count;
        }

        // What the exact size costs: the message array itself where chunks and a pooled array would exceed the bound.
        [TestCase(4 * MiB, 4 * KiB, false)]
        [TestCase(4 * MiB - 1, 4 * KiB, false)]
        [TestCase(4 * MiB - 8 * KiB, 4 * KiB, true)]
        [TestCase(3 * MiB, 4 * KiB, true)]
        [TestCase(2 * MiB + 1, 4 * KiB, true)]
        [TestCase(100 * KiB, 64 * KiB, false)]
        public void GarbagePerMessage(int size, int fragmentSize, bool allocatesTheMessage)
        {
            using var meter = new HeldBytesMeter();
            int expected = allocatesTheMessage ? size : 0;
            int maxAllocated = expected + 15 + ArrayOverhead * MaxHeapArrays;
            Measure(meter, Split(size, fragmentSize), long.MaxValue, maxAllocated);

            TestContext.WriteLine(
                $"[#1096] {size} bytes in {fragmentSize}-byte fragments: peak {(double)meter.Peak / size:0.000}x, " +
                $"garbage {meter.Allocated} bytes, {meter.Rents} rents");
            Assert.GreaterOrEqual(meter.Allocated, expected);
            Assert.LessOrEqual(meter.Allocated, maxAllocated);
        }

        /// <summary>Fragment sizes of a message: equal ones, and the same with an empty and a 1-byte last fragment.</summary>
        private static IEnumerable<int[]> Splits(int size)
        {
            var fragmentSizes = new[] { 1, 7, 16, 125, 1000, 4 * KiB, 5000, 65535, size / 3, size / 2 + 1, size - 1, size };
            foreach (int fragmentSize in fragmentSizes.Distinct())
            {
                if (fragmentSize < 1 || fragmentSize > size || size / fragmentSize >= WebSocketConstants.DefaultMaxFragmentCount - 1)
                    continue;

                var equal = Split(size, fragmentSize);
                if (equal.Length > 1)
                    yield return equal;

                yield return equal.Append(0).ToArray();
                if (size > 1)
                    yield return Split(size - 1, Math.Min(fragmentSize, size - 1)).Append(1).ToArray();
            }

            // A small start and one large fragment, in both places it can be.
            if (size > 2)
            {
                yield return new[] { 1, size - 1 };
                yield return new[] { 1, size - 2, 1 };
            }
        }

        private static int[] Split(int size, int fragmentSize)
        {
            var fragments = new int[(size + fragmentSize - 1) / fragmentSize];
            Array.Fill(fragments, fragmentSize);
            fragments[^1] = size - fragmentSize * (fragments.Length - 1);
            return fragments;
        }

        /// <summary>Assembles the message until a run is within the bounds, at most 20 times (see the meter).</summary>
        private static void Measure(HeldBytesMeter meter, int[] fragments, long maxPeak, long maxAllocated)
        {
            var assembler = new MessageAssembler(maxMessageSize: 8 * MiB);
            var lease = new WebSocketFrameReadLease();
            for (int attempt = 0; attempt < 20; attempt++)
            {
                meter.StartOnThisThread();
                using (var message = Assemble(assembler, lease, fragments, meter))
                {
                    meter.Stop();
                    AssertPattern(message.Payload.Span, fragments.Sum());
                }

                if (meter.Peak <= maxPeak && meter.Allocated <= maxAllocated)
                    return;
            }
        }

        /// <summary>The steps of the frame reader, without its receive buffer.</summary>
        private static WebSocketAssembledMessage Assemble(
            MessageAssembler assembler,
            WebSocketFrameReadLease lease,
            int[] fragments,
            HeldBytesMeter meter)
        {
            int position = 0;
            for (int i = 0; i < fragments.Length; i++)
            {
                var opcode = i == 0 ? WebSocketOpcode.Binary : WebSocketOpcode.Continuation;
                bool isFinal = i == fragments.Length - 1;
                assembler.StageFragment(opcode, 0, isFinal, fragments[i]);
                meter.Sample();
                for (int missing = fragments[i]; missing > 0;)
                {
                    var segment = assembler.TakeSegment(missing);
                    for (int j = 0; j < segment.Count; j++)
                        segment.Array[segment.Offset + j] = PatternAt(position++);

                    missing -= segment.Count;
                }

                if (assembler.TryAssemble(Lease(lease, i, isFinal), out var message))
                    return message;
            }

            throw new InvalidOperationException("The last fragment completes the message.");
        }

        private static byte PatternAt(int position) => (byte)(position * 31 + (position >> 8) + 7);

        private static void AssertPattern(ReadOnlySpan<byte> payload, int size)
        {
            Assert.AreEqual(size, payload.Length);
            for (int i = 0; i < payload.Length; i++)
            {
                if (payload[i] != PatternAt(i))
                    Assert.Fail($"byte {i} of {size} differs");
            }
        }
    }
}
#endif
