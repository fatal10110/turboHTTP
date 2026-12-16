using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #575: a dropped <see cref="OwnedMemoryRequestBody"/> or <see cref="StreamRequestBody"/> never
    /// disposes the caller's memory owner or stream from the finalizer thread; development builds only
    /// report it. The bodies are created in non-inlined methods and collected with a forced full GC.
    /// </summary>
    [TestFixture]
    public class UHttpRequestBodyFinalizerTests
    {
        private const int BodyCount = 64;

        private List<string> _messages;

        [SetUp]
        public void SetUp()
        {
            // Finalizes what earlier tests dropped, so their bodies are not counted here.
            CollectAndFinalize();
            _messages = new List<string>();
            // Keeps the deliberate leaks below out of the run log, where they would look like real ones.
            TurboDiagnostics.SetSink(message =>
            {
                lock (_messages)
                    _messages.Add(message);
            });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
        }

        [Test]
        public void DroppedOwnedMemoryBodies_NeverDisposeTheCallersOwner()
        {
            var counter = new DisposeCounter();
            int before = UHttpRequestBody.UndisposedFinalizedCountForTesting;

            var dropped = DropOwnedMemoryBodies(counter, BodyCount);
            CollectAndFinalize();

            int disposedByFinalizer = counter.Count;
            int collected = CountCollected(dropped);
            int reported = UHttpRequestBody.UndisposedFinalizedCountForTesting - before;
            DisposeSurvivors(dropped);

            // The Mono GC scans stacks conservatively and may keep a few instances alive; most go.
            Assert.Greater(collected, BodyCount / 2, "Most dropped bodies must be collected for the check to mean anything.");
            Assert.AreEqual(0, disposedByFinalizer, "A collected body must not dispose the caller's IMemoryOwner.");
            AssertReported(reported, collected, nameof(OwnedMemoryRequestBody));
        }

        [Test]
        public void DroppedStreamBodies_NeverDisposeTheCallersStream()
        {
            var counter = new DisposeCounter();
            int before = UHttpRequestBody.UndisposedFinalizedCountForTesting;

            var dropped = DropStreamBodies(counter, BodyCount);
            CollectAndFinalize();

            int disposedByFinalizer = counter.Count;
            int collected = CountCollected(dropped);
            int reported = UHttpRequestBody.UndisposedFinalizedCountForTesting - before;
            DisposeSurvivors(dropped);

            Assert.Greater(collected, BodyCount / 2, "Most dropped bodies must be collected for the check to mean anything.");
            Assert.AreEqual(0, disposedByFinalizer, "A collected body must not dispose the caller's Stream.");
            AssertReported(reported, collected, nameof(StreamRequestBody));
        }

        [Test]
        public void DisposedBodies_DisposeTheResourceOnceAndAreNotReported()
        {
            var counter = new DisposeCounter();
            int before = UHttpRequestBody.UndisposedFinalizedCountForTesting;

            CreateAndDisposeBodies(counter, BodyCount);
            CollectAndFinalize();

            Assert.AreEqual(2 * BodyCount, counter.Count, "Explicit Dispose still releases the owner and the stream.");
            Assert.AreEqual(0, UHttpRequestBody.UndisposedFinalizedCountForTesting - before);
            lock (_messages)
                Assert.That(_messages, Has.None.Contains("was not disposed"));
        }

        private void AssertReported(int reported, int collected, string typeName)
        {
#if DEBUG || UNITY_EDITOR
            Assert.GreaterOrEqual(reported, collected, "Every collected undisposed body is reported in development builds.");
            lock (_messages)
                Assert.That(_messages, Has.Some.Contains(typeName + " was not disposed"));
#else
            Assert.AreEqual(0, reported, "The report is compiled out of release builds.");
#endif
        }

        private static void CollectAndFinalize()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            // A body freed only by the second collect has a cleared weak reference but a queued
            // finalizer; wait for it so every collected body has reported before the asserts.
            GC.WaitForPendingFinalizers();
        }

        private static int CountCollected(WeakReference[] references)
        {
            int collected = 0;
            foreach (var reference in references)
            {
                if (!reference.IsAlive)
                    collected++;
            }

            return collected;
        }

        // Survivors a conservative stack scan kept alive are disposed here, so none of them is
        // finalized later, after the sink is restored, as a stray warning under another test.
        private static void DisposeSurvivors(WeakReference[] references)
        {
            foreach (var reference in references)
                (reference.Target as UHttpRequestBody)?.Dispose();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference[] DropOwnedMemoryBodies(DisposeCounter counter, int count)
        {
            var references = new WeakReference[count];
            for (int i = 0; i < count; i++)
                references[i] = new WeakReference(new OwnedMemoryRequestBody(new CountingMemoryOwner(counter, 8), 8));
            return references;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference[] DropStreamBodies(DisposeCounter counter, int count)
        {
            var references = new WeakReference[count];
            for (int i = 0; i < count; i++)
                references[i] = new WeakReference(new StreamRequestBody(new CountingStream(counter), 8));
            return references;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CreateAndDisposeBodies(DisposeCounter counter, int count)
        {
            for (int i = 0; i < count; i++)
            {
                new OwnedMemoryRequestBody(new CountingMemoryOwner(counter, 8), 8).Dispose();
                new StreamRequestBody(new CountingStream(counter), 8).Dispose();
            }
        }

        private sealed class DisposeCounter
        {
            private int _count;

            public int Count => Volatile.Read(ref _count);

            public void Increment()
            {
                Interlocked.Increment(ref _count);
            }
        }

        private sealed class CountingMemoryOwner : IMemoryOwner<byte>
        {
            private readonly DisposeCounter _counter;

            public CountingMemoryOwner(DisposeCounter counter, int length)
            {
                _counter = counter;
                Memory = new byte[length];
            }

            public Memory<byte> Memory { get; }

            public void Dispose()
            {
                _counter.Increment();
            }
        }

        private sealed class CountingStream : MemoryStream
        {
            private readonly DisposeCounter _counter;

            public CountingStream(DisposeCounter counter)
                : base(new byte[8])
            {
                _counter = counter;
            }

            protected override void Dispose(bool disposing)
            {
                _counter.Increment();
                base.Dispose(disposing);
            }
        }
    }
}
