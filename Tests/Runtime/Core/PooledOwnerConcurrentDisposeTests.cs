using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #532: <see cref="ArrayPoolMemoryOwner{T}"/>, <see cref="PooledArrayBufferWriter"/> and
    /// <see cref="SegmentedBuffer"/> claim their pooled arrays atomically, so two threads disposing (or
    /// detaching) the same owner at once return each array exactly once. Two worker threads meet at a
    /// <see cref="Barrier"/> before every owner and then race on it; the <see cref="ByteArrayPool"/>
    /// outstanding count must return to the baseline (a double return drives it below).
    /// </summary>
    public class PooledOwnerConcurrentDisposeTests
    {
        private const int Iterations = 4000;
        private const int SegmentSize = 16;

        private long _baseline;

        private static long Active() => ByteArrayPool.GetDiagnostics().ActiveCount;

        [SetUp]
        public void SetUp()
        {
            // Drain finalizers of earlier tests' undisposed responses before the baseline
            // (as SegmentedBufferFamilyTests does).
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            _baseline = Active();
        }

        [Test]
        public void ArrayPoolMemoryOwner_ConcurrentDispose_ReturnsArrayOnce()
        {
            var owners = new ArrayPoolMemoryOwner<byte>[Iterations];
            for (var i = 0; i < owners.Length; i++)
                owners[i] = ArrayPoolMemoryOwner<byte>.Rent(64);

            Race(i => owners[i].Dispose(), i => owners[i].Dispose());

            AssertNoPoolDelta();
        }

        [Test]
        public void ArrayPoolMemoryOwner_ConcurrentDisposeAndTryDetach_ReturnsArrayOnce()
        {
            var owners = new ArrayPoolMemoryOwner<byte>[Iterations];
            for (var i = 0; i < owners.Length; i++)
                owners[i] = ArrayPoolMemoryOwner<byte>.Rent(64);

            Race(
                i => owners[i].Dispose(),
                i =>
                {
                    // A detached array belongs to the caller, which returns it.
                    if (owners[i].TryDetach(out var array, out _))
                        ByteArrayPool.Return(array);
                });

            AssertNoPoolDelta();
        }

        [Test]
        public void PooledArrayBufferWriter_ConcurrentDispose_ReturnsBufferOnce()
        {
            var writers = new PooledArrayBufferWriter[Iterations];
            for (var i = 0; i < writers.Length; i++)
            {
                writers[i] = new PooledArrayBufferWriter(64);
                writers[i].Advance(3);
            }

            Race(i => writers[i].Dispose(), i => writers[i].Dispose());

            AssertNoPoolDelta();
        }

        [Test]
        public void PooledArrayBufferWriter_ConcurrentDisposeAndAbandon_CountsBufferOnce()
        {
            var writers = new PooledArrayBufferWriter[Iterations];
            for (var i = 0; i < writers.Length; i++)
                writers[i] = new PooledArrayBufferWriter(64);

            Race(i => writers[i].Dispose(), i => writers[i].AbandonToGc());

            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_ConcurrentDispose_ReturnsEachSegmentOnce()
        {
            var buffers = new SegmentedBuffer[Iterations];
            var payload = new byte[SegmentSize * 3 + 1];
            for (var i = 0; i < buffers.Length; i++)
            {
                buffers[i] = new SegmentedBuffer(SegmentSize);
                buffers[i].Write(payload);
            }

            Race(i => buffers[i].Dispose(), i => buffers[i].Dispose());

            AssertNoPoolDelta();
        }

        [Test]
        public void SegmentedBuffer_ConcurrentDisposeAndAbandon_CountsEachSegmentOnce()
        {
            var buffers = new SegmentedBuffer[Iterations];
            var payload = new byte[SegmentSize * 3 + 1];
            for (var i = 0; i < buffers.Length; i++)
            {
                buffers[i] = new SegmentedBuffer(SegmentSize);
                buffers[i].Write(payload);
            }

            Race(i => buffers[i].Dispose(), i => buffers[i].AbandonToGc());

            AssertNoPoolDelta();
        }

        private void AssertNoPoolDelta()
        {
            Assert.That(Active() - _baseline, Is.EqualTo(0),
                "each pooled array must be returned (or abandoned) exactly once under concurrent disposal");
        }

        /// <summary>
        /// Runs <paramref name="first"/> and <paramref name="second"/> on two threads for every index; both
        /// threads pass a barrier before each index, so they act on the same owner at the same moment.
        /// </summary>
        private static void Race(Action<int> first, Action<int> second)
        {
            using var barrier = new Barrier(2);
            Exception failure = null;

            void Worker(Action<int> action)
            {
                try
                {
                    for (var i = 0; i < Iterations; i++)
                    {
                        barrier.SignalAndWait();
                        action(i);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                    // Let the other worker leave its SignalAndWait instead of blocking forever.
                    barrier.RemoveParticipant();
                }
            }

            var a = new Thread(() => Worker(first)) { IsBackground = true };
            var b = new Thread(() => Worker(second)) { IsBackground = true };
            a.Start();
            b.Start();
            Assert.IsTrue(a.Join(TimeSpan.FromSeconds(60)), "first worker did not finish");
            Assert.IsTrue(b.Join(TimeSpan.FromSeconds(60)), "second worker did not finish");
            if (failure != null)
                Assert.Fail("worker threw: " + failure);
        }
    }
}
