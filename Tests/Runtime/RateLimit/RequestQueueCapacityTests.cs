using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.RateLimit;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>
    /// #510: <see cref="RequestQueue{T}"/> takes an optional capacity, and <see cref="RequestQueue{T}.DequeueAsync"/>
    /// gives back a consumed signal it found no item for, as <see cref="RequestQueue{T}.TryDequeue"/> does.
    /// </summary>
    [TestFixture]
    public class RequestQueueCapacityTests
    {
        [Test]
        public void DefaultQueue_IsUnbounded()
        {
            using var queue = new RequestQueue<string>();

            Assert.AreEqual(int.MaxValue, queue.Capacity);
            for (int i = 0; i < 1000; i++)
                Assert.IsTrue(queue.TryEnqueue("item" + i));

            Assert.AreEqual(1000, queue.Count);
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void Capacity_BelowOne_IsRejected(int capacity)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new RequestQueue<string>(capacity));
        }

        [Test]
        public void BoundedQueue_RefusesItemsBeyondCapacity_AcrossPriorities()
        {
            using var queue = new RequestQueue<string>(2);
            Assert.AreEqual(2, queue.Capacity);

            queue.Enqueue("high", RequestPriority.High);
            Assert.IsTrue(queue.TryEnqueue("low", RequestPriority.Low));

            Assert.IsFalse(queue.TryEnqueue("normal", RequestPriority.Normal));
            Assert.Throws<InvalidOperationException>(() => queue.Enqueue("normal"));
            Assert.AreEqual(2, queue.Count, "a refused item is not counted");

            Assert.IsTrue(queue.TryDequeue(out var first));
            Assert.AreEqual("high", first);

            Assert.IsTrue(queue.TryEnqueue("normal"), "a dequeue frees a slot");
            Assert.AreEqual(2, queue.Count);

            Assert.IsTrue(queue.TryDequeue(out var second));
            Assert.AreEqual("normal", second);
            Assert.IsTrue(queue.TryDequeue(out var third));
            Assert.AreEqual("low", third);
            Assert.IsFalse(queue.TryDequeue(out _));
        }

        [Test]
        public void BoundedQueue_AfterShutdown_StillThrows()
        {
            using var queue = new RequestQueue<string>(1);
            queue.Enqueue("item");
            queue.Shutdown();

            Assert.Throws<InvalidOperationException>(() => queue.TryEnqueue("late"));
        }

        [Test]
        public void TryEnqueue_AfterDispose_Throws()
        {
            var queue = new RequestQueue<string>(1);
            queue.Dispose();

            Assert.Throws<ObjectDisposedException>(() => queue.TryEnqueue("late"));
        }

        [Test]
        public void DequeueAsync_WhenSignalledScanFindsNoItem_RestoresTheSignal()
        {
            var queue = new RequestQueue<string>();
            try
            {
                queue.Enqueue("item");

                var queues = (ConcurrentQueue<string>[])typeof(RequestQueue<string>)
                    .GetField("_queues", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(queue);
                var semaphore = (SemaphoreSlim)typeof(RequestQueue<string>)
                    .GetField("_itemAvailable", BindingFlags.NonPublic | BindingFlags.Instance)
                    .GetValue(queue);

                // Scan 1 (DequeueAsync's TryDequeue attempt) and scan 2 (after its WaitAsync) find the
                // item gone, as when another consumer takes it in the window; scan 3 finds it again.
                // Every scan runs synchronously here: the semaphore always has a count when waited on.
                int scans = 0;
                string stolen = null;
                queue.BeforeTakeSignalledItemForTest = () =>
                {
                    scans++;
                    if (scans == 1)
                        Assert.IsTrue(queues[(int)RequestPriority.Normal].TryDequeue(out stolen));
                    else if (scans == 3)
                        queues[(int)RequestPriority.Normal].Enqueue(stolen);
                };

                var task = queue.DequeueAsync();

                // Before #510 the second miss dropped the signal: the next loop's wait blocked with the
                // item queued and no signal left for it.
                Assert.IsTrue(task.IsCompleted, "the signal for the queued item was dropped");
                AssertAsync.Run(async () => Assert.AreEqual("item", await task));
                Assert.AreEqual(3, scans);
                Assert.AreEqual(0, queue.Count);
                Assert.AreEqual(0, semaphore.CurrentCount);
            }
            finally
            {
                queue.BeforeTakeSignalledItemForTest = null;
                queue.Dispose();
            }
        }
    }
}
