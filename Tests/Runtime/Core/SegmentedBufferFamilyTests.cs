using System;
using System.Buffers;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// Unit fixtures for the pooled-buffer primitives (#899): <see cref="SegmentedBuffer"/>,
    /// <see cref="PooledSegment"/>, <see cref="SegmentedReadStream"/>, <see cref="ReadOnlySequenceStream"/>
    /// and <see cref="PooledArrayBufferWriter"/>. Every test asserts a zero <see cref="ByteArrayPool"/>
    /// outstanding-count delta, so a leaked rent (positive) and a double return (negative) both fail.
    /// </summary>
    public class SegmentedBufferFamilyTests
    {
        private const int SegmentSize = 16;

        private long _baseline;

        private static long Active() => ByteArrayPool.GetDiagnostics().ActiveCount;

        [SetUp]
        public void SetUp()
        {
            // Undisposed responses from earlier tests abandon their pooled segments from a finalizer;
            // drain them before the baseline so a late finalizer cannot shift the delta (as in
            // ByteArrayPoolLeakDetectionTests).
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            _baseline = Active();
        }

        private void AssertNoPoolDelta(string because = null)
        {
            Assert.That(Active() - _baseline, Is.EqualTo(0),
                because ?? "every rented segment must be returned exactly once");
        }

        // ── SegmentedBuffer: writes and advances ───────────────────────────────

        [TestCase(1, 1)]
        [TestCase(15, 4)]
        [TestCase(16, 16)]
        [TestCase(17, 16)]
        [TestCase(33, 7)]
        [TestCase(64, 17)]
        [TestCase(100, 1)]
        [TestCase(100, 100)]
        public void SegmentedBuffer_Write_AcrossSegmentEdges_PreservesBytes(int total, int chunk)
        {
            var expected = Pattern(total);
            var buffer = new SegmentedBuffer(SegmentSize);
            for (var offset = 0; offset < total; offset += chunk)
                buffer.Write(expected.AsSpan(offset, Math.Min(chunk, total - offset)));

            Assert.That(buffer.Length, Is.EqualTo(total));
            Assert.That(buffer.ToArray(), Is.EqualTo(expected));
            var sequence = buffer.AsSequence();
            Assert.That(sequence.Length, Is.EqualTo(total));
            Assert.That(sequence.ToArray(), Is.EqualTo(expected));

            buffer.Dispose();
            AssertNoPoolDelta();
        }

        [TestCase(0, 3)]
        [TestCase(1, 50)]
        [TestCase(8, 41)]
        [TestCase(40, 90)]
        public void SegmentedBuffer_GetWriteSpanAndAdvance_AcrossSegmentEdges_PreservesBytes(int sizeHint, int total)
        {
            var expected = Pattern(total);
            var buffer = new SegmentedBuffer(SegmentSize);
            var written = 0;
            while (written < total)
            {
                var span = buffer.GetWriteSpan(sizeHint);
                Assert.That(span.Length, Is.GreaterThanOrEqualTo(Math.Max(1, sizeHint)));
                // Fill a little less than offered so the next call starts mid-segment.
                var count = Math.Min(Math.Max(1, span.Length - 3), total - written);
                expected.AsSpan(written, count).CopyTo(span);
                buffer.Advance(count);
                written += count;
            }

            Assert.That(buffer.ToArray(), Is.EqualTo(expected));
            buffer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_GetWriteMemoryAndAdvance_FillsSegmentExactly()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            var memory = buffer.GetWriteMemory();
            var capacity = memory.Length;
            Pattern(capacity).CopyTo(memory);
            buffer.Advance(capacity);
            Assert.That(buffer.WritableCapacity, Is.EqualTo(0));

            var next = buffer.GetWriteMemory();
            Assert.That(next.Length, Is.GreaterThanOrEqualTo(SegmentSize), "a full tail must start a new segment");
            next.Span[0] = 0xAB;
            buffer.Advance(1);

            var bytes = buffer.ToArray();
            Assert.That(bytes.Length, Is.EqualTo(capacity + 1));
            Assert.That(bytes[capacity], Is.EqualTo(0xAB));
            buffer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_AdvanceBeyondSegment_Throws()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            var capacity = buffer.GetWriteSpan().Length;

            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Advance(capacity + 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Advance(-1));
            Assert.That(buffer.Length, Is.EqualTo(0), "a rejected advance must not count bytes");

            buffer.Advance(capacity);
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Advance(1));
            Assert.That(buffer.Length, Is.EqualTo(capacity));

            buffer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_AdvanceBeforeGetWriteSpan_Throws()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            Assert.Throws<InvalidOperationException>(() => buffer.Advance(1));
            buffer.Advance(0);
            buffer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_ToArray_WhenEmpty_ReturnsEmptyWithoutRenting()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            Assert.That(buffer.ToArray(), Is.Empty);
            Assert.That(buffer.AsSequence().IsEmpty, Is.True);
            AssertNoPoolDelta("an empty buffer rents nothing");
            buffer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_TrimEmptyTail_ReturnsUnusedSegment()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            var capacity = buffer.GetWriteSpan().Length;
            buffer.Advance(capacity);
            buffer.GetWriteSpan();
            Assert.That(Active() - _baseline, Is.EqualTo(2));

            buffer.TrimEmptyTail();
            Assert.That(Active() - _baseline, Is.EqualTo(1), "the empty tail segment goes back to the pool");
            Assert.That(buffer.AsSequence().IsSingleSegment, Is.True);
            Assert.That(buffer.Length, Is.EqualTo(capacity));

            buffer.Dispose();
            AssertNoPoolDelta();
        }

        // ── SegmentedBuffer: lifecycle ─────────────────────────────────────────

        [Test]
        public void SegmentedBuffer_Reset_ReturnsSegmentsAndAllowsReuse()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            buffer.Write(Pattern(50));
            Assert.That(Active() - _baseline, Is.GreaterThan(1));

            buffer.Reset();
            Assert.That(buffer.Length, Is.EqualTo(0));
            Assert.That(buffer.IsEmpty, Is.True);
            AssertNoPoolDelta("Reset returns every segment");

            var second = Pattern(20);
            buffer.Write(second);
            Assert.That(buffer.ToArray(), Is.EqualTo(second));

            buffer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_DoubleDispose_ReturnsSegmentsOnce()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            buffer.Write(Pattern(40));

            buffer.Dispose();
            buffer.Dispose();
            AssertNoPoolDelta("a second Dispose must not return the segments again");

            Assert.Throws<ObjectDisposedException>(() => buffer.Write(new byte[1]));
            Assert.Throws<ObjectDisposedException>(() => buffer.GetWriteSpan());
            Assert.Throws<ObjectDisposedException>(() => buffer.Advance(1));
            Assert.Throws<ObjectDisposedException>(() => buffer.ToArray());
            Assert.Throws<ObjectDisposedException>(() => buffer.AsSequence());
            Assert.Throws<ObjectDisposedException>(() => buffer.Reset());
            buffer.AbandonToGc();
            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_AbandonToGc_ThenDispose_SettlesEachSegmentOnce()
        {
            var buffer = new SegmentedBuffer(SegmentSize);
            buffer.Write(Pattern(40));

            buffer.AbandonToGc();
            buffer.Dispose();
            AssertNoPoolDelta("abandoned segments are settled once and not returned afterwards");
        }

        // ── PooledSegment ──────────────────────────────────────────────────────

        [Test]
        public void PooledSegment_Advance_IsBoundedByCapacity()
        {
            var segment = new PooledSegment(SegmentSize, runningIndex: 0);
            Assert.That(segment.Capacity, Is.GreaterThanOrEqualTo(SegmentSize));

            Assert.Throws<ArgumentOutOfRangeException>(() => segment.Advance(segment.Capacity + 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => segment.Advance(-1));
            Assert.That(segment.Written, Is.EqualTo(0));

            segment.Advance(segment.Capacity - 1);
            Assert.That(segment.AvailableCapacity, Is.EqualTo(1));
            Assert.Throws<ArgumentOutOfRangeException>(() => segment.Advance(2));
            segment.Advance(1);
            Assert.That(segment.Memory.Length, Is.EqualTo(segment.Capacity));

            segment.ReturnToPool();
            segment.ReturnToPool();
            segment.AbandonToGc();
            AssertNoPoolDelta("ReturnToPool returns its array once");
        }

        // ── SegmentedReadStream ────────────────────────────────────────────────

        [Test]
        public void SegmentedReadStream_ReadsWithEveryChunkSize_AcrossSegmentBoundaries()
        {
            using (var fixture = new MultiSegmentFixture())
            {
                for (var chunk = 1; chunk <= fixture.SegmentCapacity + 2; chunk++)
                {
                    using (var stream = new SegmentedReadStream(fixture.Sequence))
                        Assert.That(ReadAll(stream, chunk), Is.EqualTo(fixture.Expected), "chunk size " + chunk);
                }
            }

            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedReadStream_SeekToEveryPosition_ReadsTheTail()
        {
            using (var fixture = new MultiSegmentFixture())
            using (var stream = new SegmentedReadStream(fixture.Sequence))
            {
                var length = fixture.Expected.Length;
                Assert.That(stream.Length, Is.EqualTo(length));
                for (var position = 0; position <= length; position++)
                {
                    // Forward seek (relative to the current position), then backward seek (from the end):
                    // both paths land on every byte, segment boundaries included.
                    stream.Seek(0, SeekOrigin.Begin);
                    Assert.That(stream.Seek(position, SeekOrigin.Begin), Is.EqualTo(position));
                    Assert.That(ReadAll(stream, 5), Is.EqualTo(Slice(fixture.Expected, position)), "forward to " + position);
                    Assert.That(stream.Read(new byte[1], 0, 1), Is.EqualTo(0), "end of stream");

                    Assert.That(stream.Seek(position, SeekOrigin.Begin), Is.EqualTo(position));
                    Assert.That(ReadAll(stream, 3), Is.EqualTo(Slice(fixture.Expected, position)), "backward to " + position);
                }

                Assert.That(stream.Seek(length + 10, SeekOrigin.Begin), Is.EqualTo(length), "seek past end clamps");
                Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
            }

            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedReadStream_InvalidArgumentsAndDispose_AreRejected()
        {
            using (var fixture = new MultiSegmentFixture())
            {
                var stream = new SegmentedReadStream(fixture.Sequence);
                Assert.Throws<ArgumentNullException>(() => stream.Read(null, 0, 1));
                Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(new byte[4], 2, 3));
                Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(new byte[4], -1, 1));
                Assert.Throws<NotSupportedException>(() => stream.Write(new byte[1], 0, 1));

                stream.Dispose();
                stream.Dispose();
                Assert.That(stream.CanRead, Is.False);
                Assert.Throws<ObjectDisposedException>(() => stream.Read(new byte[1], 0, 1));
                Assert.Throws<ObjectDisposedException>(() => stream.Seek(0, SeekOrigin.Begin));
            }

            AssertNoPoolDelta();
        }

        // ── ReadOnlySequenceStream ─────────────────────────────────────────────

        [Test]
        public void ReadOnlySequenceStream_ReadsWithEveryChunkSize_AcrossSegmentBoundaries()
        {
            using (var fixture = new MultiSegmentFixture())
            {
                for (var chunk = 1; chunk <= fixture.SegmentCapacity + 2; chunk++)
                {
                    using (var stream = new ReadOnlySequenceStream(fixture.Sequence))
                        Assert.That(ReadAll(stream, chunk), Is.EqualTo(fixture.Expected), "chunk size " + chunk);
                }
            }

            AssertNoPoolDelta();
        }

        [Test]
        public void ReadOnlySequenceStream_SeekToEveryPosition_ReadsTheTail()
        {
            using (var fixture = new MultiSegmentFixture())
            using (var stream = new ReadOnlySequenceStream(fixture.Sequence))
            {
                var length = fixture.Expected.Length;
                for (var pass = 0; pass < 2; pass++)
                {
                    for (var i = 0; i <= length; i++)
                    {
                        var position = pass == 0 ? i : length - i;
                        stream.Position = position;
                        Assert.That(stream.Position, Is.EqualTo(position));
                        Assert.That(ReadAll(stream, 5), Is.EqualTo(Slice(fixture.Expected, position)), "position " + position);
                        Assert.That(stream.Read(new byte[1], 0, 1), Is.EqualTo(0), "end of stream");
                    }
                }

                Assert.That(stream.Seek(-3, SeekOrigin.End), Is.EqualTo(length - 3));
                Assert.Throws<IOException>(() => stream.Seek(length + 1, SeekOrigin.Begin));
                Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
                Assert.Throws<ArgumentNullException>(() => stream.Read(null, 0, 1));
                Assert.Throws<ArgumentOutOfRangeException>(() => stream.Read(new byte[4], 2, 3));
                Assert.Throws<NotSupportedException>(() => stream.Write(new byte[1], 0, 1));
            }

            AssertNoPoolDelta();
        }

        // ── PooledArrayBufferWriter ────────────────────────────────────────────

        [Test]
        public void PooledArrayBufferWriter_GrowthAcrossBufferEdges_PreservesBytes()
        {
            var expected = Pattern(1000);
            var writer = new PooledArrayBufferWriter(SegmentSize);
            var written = 0;
            var step = 1;
            while (written < expected.Length)
            {
                var count = Math.Min(step, expected.Length - written);
                var span = writer.GetSpan(count);
                Assert.That(span.Length, Is.GreaterThanOrEqualTo(count));
                expected.AsSpan(written, count).CopyTo(span);
                writer.Advance(count);
                written += count;
                step = step * 2 + 1;
            }

            Assert.That(writer.WrittenCount, Is.EqualTo(expected.Length));
            Assert.That(writer.WrittenSpan.ToArray(), Is.EqualTo(expected));
            Assert.That(Active() - _baseline, Is.EqualTo(1), "growth returns each outgrown buffer");

            writer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void PooledArrayBufferWriter_AdvanceBeyondBuffer_Throws()
        {
            var writer = new PooledArrayBufferWriter(SegmentSize);
            var capacity = writer.GetSpan().Length;

            Assert.Throws<InvalidOperationException>(() => writer.Advance(capacity + 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.Advance(-1));
            Assert.That(writer.WrittenCount, Is.EqualTo(0));

            writer.Advance(capacity);
            Assert.Throws<InvalidOperationException>(() => writer.Advance(1));

            writer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void PooledArrayBufferWriter_GrowthPastMaximum_ThrowsWithoutRenting()
        {
            var writer = new PooledArrayBufferWriter(SegmentSize);
            var rentsBefore = ByteArrayPool.GetDiagnostics().RentCount;

            Assert.Throws<InvalidOperationException>(() => writer.GetSpan(64 * 1024 * 1024 + 1));
            writer.Advance(1);
            Assert.Throws<OverflowException>(() => writer.GetSpan(int.MaxValue), "written + sizeHint is computed checked");
            Assert.That(ByteArrayPool.GetDiagnostics().RentCount, Is.EqualTo(rentsBefore));

            writer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void PooledArrayBufferWriter_DoubleDisposeAndReset_ReturnBufferOnce()
        {
            var writer = new PooledArrayBufferWriter(SegmentSize);
            writer.GetSpan(4);
            writer.Advance(4);

            writer.Reset();
            Assert.That(writer.WrittenCount, Is.EqualTo(0));
            Assert.That(Active() - _baseline, Is.EqualTo(1), "Reset keeps the live buffer");

            writer.Dispose();
            writer.Dispose();
            AssertNoPoolDelta("a second Dispose must not return the buffer again");
            Assert.Throws<InvalidOperationException>(() => writer.GetSpan());

            writer.Reset();
            Assert.That(Active() - _baseline, Is.EqualTo(1), "Reset after Dispose rents a fresh buffer");
            writer.GetSpan(3);
            writer.Advance(3);
            Assert.That(writer.WrittenCount, Is.EqualTo(3));

            writer.Dispose();
            AssertNoPoolDelta();
        }

        [Test]
        public void PooledArrayBufferWriter_DetachAsOwner_TransfersBufferOnce()
        {
            var expected = Pattern(40);
            var writer = new PooledArrayBufferWriter(SegmentSize);
            expected.CopyTo(writer.GetSpan(expected.Length));
            writer.Advance(expected.Length);

            var owner = writer.DetachAsOwner();
            writer.Dispose();
            Assert.That(Active() - _baseline, Is.EqualTo(1), "the detached buffer belongs to the owner");
            Assert.That(owner.Memory.ToArray(), Is.EqualTo(expected));

            owner.Dispose();
            owner.Dispose();
            AssertNoPoolDelta();

            var empty = new PooledArrayBufferWriter(SegmentSize);
            using (var emptyOwner = empty.DetachAsOwner())
                Assert.That(emptyOwner.Memory.Length, Is.EqualTo(0));
            empty.Dispose();
            AssertNoPoolDelta("detaching an empty writer returns its buffer immediately");
        }

        // ── Helpers ────────────────────────────────────────────────────────────

        /// <summary>A three-and-a-bit segment buffer (segment edges inside the data) and its bytes.</summary>
        private sealed class MultiSegmentFixture : IDisposable
        {
            private readonly SegmentedBuffer _buffer = new SegmentedBuffer(SegmentSize);

            public MultiSegmentFixture()
            {
                SegmentCapacity = _buffer.GetWriteSpan().Length;
                Expected = Pattern(SegmentCapacity * 3 + 5);
                _buffer.Write(Expected);
                Sequence = _buffer.AsSequence();
                Assert.That(Sequence.IsSingleSegment, Is.False);
            }

            public int SegmentCapacity { get; }
            public byte[] Expected { get; }
            public ReadOnlySequence<byte> Sequence { get; }

            public void Dispose() => _buffer.Dispose();
        }

        private static byte[] ReadAll(Stream stream, int chunk)
        {
            using (var output = new MemoryStream())
            {
                var scratch = new byte[chunk];
                int read;
                while ((read = stream.Read(scratch, 0, chunk)) > 0)
                {
                    Assert.That(read, Is.LessThanOrEqualTo(chunk));
                    output.Write(scratch, 0, read);
                }

                return output.ToArray();
            }
        }

        private static byte[] Slice(byte[] source, int start)
        {
            var result = new byte[source.Length - start];
            Array.Copy(source, start, result, 0, result.Length);
            return result;
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (var i = 0; i < length; i++)
                bytes[i] = (byte)(i * 31 + 7);
            return bytes;
        }
    }
}
