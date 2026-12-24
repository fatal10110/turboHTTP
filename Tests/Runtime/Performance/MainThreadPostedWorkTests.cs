using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #969: a posted work item gets exactly one of its two callbacks and goes back to the pool exactly once,
    /// whatever ends it: the drain, a refusal, an eviction, shedding, a resize, a wait timeout or a shutdown.
    /// </summary>
    [TestFixture]
    public sealed class MainThreadPostedWorkTests
    {
        private const MainThreadDispatcherWorkKind User = MainThreadDispatcherWorkKind.User;

        // Only bounds a failing run.
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private static readonly PostedWork Run = (owner, callback, state) => ((Outcomes)owner).Ran((string)state);

        private static readonly PostedWorkFailed Fail =
            (owner, state, exception) => ((Outcomes)owner).Failed((string)state, exception);

        private Outcomes _outcomes;
        private ObjectPoolDiagnostics _before;

        [SetUp]
        public void SetUp()
        {
            _outcomes = new Outcomes();
            _before = PostedWorkItem.Pool.GetDiagnostics();
        }

        [Test]
        public void Post_RunsInQueueOrder_WithTaskAndLifecycleWork()
        {
            var queue = Queue(MainThreadBackpressurePolicy.Reject, capacity: 3);
            Post(queue, "m0");
            Assert.IsTrue(queue.EnqueueAsync(new Recording("task", _outcomes), User, default).IsCompletedSuccessfully);
            Post(queue, "m1");
            Assert.IsTrue(queue.EnqueueAsync(new Recording("closed", _outcomes), User, default, lifecycle: true)
                .IsCompletedSuccessfully);

            Drain(queue);

            CollectionAssert.AreEqual(new[] { "m0", "task", "m1", "closed" }, _outcomes.Order);
            AssertItemsReturned(2);
        }

        [Test]
        public void Post_ReusesTheItem_AlsoFromInsideItsOwnCallback()
        {
            var queue = Queue(MainThreadBackpressurePolicy.Reject, capacity: 4);
            Post(queue, "warm");
            Drain(queue);
            var misses = PostedWorkItem.Pool.GetDiagnostics().MissCount;

            var seen = new List<string>();
            PostedWork inner = (owner, callback, state) => seen.Add((string)state);
            PostedWork outer = (owner, callback, state) =>
            {
                queue.Post(PostedWorkItem.Rent(inner, Fail, _outcomes, null, "inner"));
                seen.Add((string)state);
            };
            queue.Post(PostedWorkItem.Rent(outer, Fail, _outcomes, null, "outer"));
            Drain(queue);

            CollectionAssert.AreEqual(new[] { "outer", "inner" }, seen);
            Assert.AreEqual(misses, PostedWorkItem.Pool.GetDiagnostics().MissCount, "one item served all three");
            AssertItemsReturned(3);
        }

        [Test]
        public void ThrowingCallback_ReachesTheDrain_AndTheItemIsReturned()
        {
            var queue = Queue(MainThreadBackpressurePolicy.Reject, capacity: 1);
            PostedWork throws = (owner, callback, state) => throw new InvalidOperationException("boom");
            queue.Post(PostedWorkItem.Rent(throws, Fail, _outcomes, null, "m0"));

            Assert.IsTrue(queue.TryDequeue(out var dequeued));
            Assert.Throws<InvalidOperationException>(() => dequeued.WorkItem.Execute());

            AssertItemsReturned(1);
        }

        [Test]
        public void SecondCompletion_DoesNothing()
        {
            var item = PostedWorkItem.Rent(Run, Fail, _outcomes, null, "m0");
            item.Execute();
            item.Execute();
            item.Refuse(new InvalidOperationException());
            item.Fail(new InvalidOperationException());

            CollectionAssert.AreEqual(new[] { "m0" }, _outcomes.Order);
            AssertItemsReturned(1);
        }

        [Test]
        public void Reject_RefusesBeforePostReturns()
        {
            var queue = Queue(MainThreadBackpressurePolicy.Reject, capacity: 1);
            Post(queue, "m0");
            Post(queue, "m1");

            Assert.AreEqual(1, _outcomes.FailureCount);
            Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, _outcomes.FailureThread("m1"));
            AssertRejected("m1", MainThreadDispatchRejectionReason.QueueFull);
            Drain(queue);
            CollectionAssert.AreEqual(new[] { "m0" }, _outcomes.Order);
            AssertItemsReturned(2);
        }

        [Test]
        public void ClosedQueue_RefusesBeforePostReturns()
        {
            var queue = Queue(MainThreadBackpressurePolicy.Reject, capacity: 1);
            queue.RejectNewWork("closed");
            Post(queue, "m0");

            Assert.IsInstanceOf<InvalidOperationException>(_outcomes.Failure("m0"));
            AssertItemsReturned(1);
        }

        [Test]
        public void DropOldest_FailsTheEvictedItem_OffThePostingThread()
        {
            var queue = Queue(MainThreadBackpressurePolicy.DropOldest, capacity: 1);
            Post(queue, "m0");
            Post(queue, "m1");

            _outcomes.WaitForFailures(1);
            Assert.AreNotEqual(Thread.CurrentThread.ManagedThreadId, _outcomes.FailureThread("m0"));
            AssertRejected("m0", MainThreadDispatchRejectionReason.DroppedOldest);
            Drain(queue);
            CollectionAssert.AreEqual(new[] { "m1" }, _outcomes.Order);
            AssertItemsReturned(2);
        }

        [Test]
        public void DropUserWork_AndResize_FailTheOldestItems()
        {
            var queue = Queue(MainThreadBackpressurePolicy.Reject, capacity: 4);
            for (var i = 0; i < 4; i++)
                Post(queue, "m" + i);

            Assert.AreEqual(1, queue.DropUserWork(
                new MainThreadDispatchRejectedException(MainThreadDispatchRejectionReason.LowMemory, "low"), maxDrop: 1));
            queue.Reconfigure(Settings(MainThreadBackpressurePolicy.Reject, capacity: 1));

            _outcomes.WaitForFailures(3);
            AssertRejected("m0", MainThreadDispatchRejectionReason.LowMemory);
            AssertRejected("m1", MainThreadDispatchRejectionReason.DroppedOldest);
            AssertRejected("m2", MainThreadDispatchRejectionReason.DroppedOldest);
            Drain(queue);
            CollectionAssert.AreEqual(new[] { "m3" }, _outcomes.Order);
            AssertItemsReturned(4);
        }

        [Test]
        public void Wait_QueuesTheItemOnceASlotIsFree()
        {
            var queue = Queue(MainThreadBackpressurePolicy.Wait, capacity: 1);
            Post(queue, "m0");
            Post(queue, "m1");
            Assert.AreEqual(1, queue.SnapshotMetrics().WaiterDepth);

            Assert.IsTrue(queue.TryDequeue(out var first));
            first.WorkItem.Execute();
            Assert.IsTrue(SpinWait.SpinUntil(() => queue.SnapshotMetrics().UserQueueDepth == 1, Bound));
            Drain(queue);

            CollectionAssert.AreEqual(new[] { "m0", "m1" }, _outcomes.Order);
            Assert.AreEqual(0, _outcomes.FailureCount);
            AssertItemsReturned(2);
        }

        [Test]
        public void Wait_TimedOutAndPastTheWaiterLimit_Refuses()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Wait, capacity: 1);
            settings.MaxPendingWaiters = 1;
            settings.WaitTimeout = TimeSpan.FromMilliseconds(1);
            var queue = new MainThreadWorkQueue(settings);
            Post(queue, "m0");
            Post(queue, "timeout");
            _outcomes.WaitForFailures(1);
            AssertRejected("timeout", MainThreadDispatchRejectionReason.WaitTimedOut);

            settings.WaitTimeout = TimeSpan.Zero;
            queue.Reconfigure(settings);
            Post(queue, "waits");
            Post(queue, "limit");
            AssertRejected("limit", MainThreadDispatchRejectionReason.WaiterLimitReached);

            queue.FailAll(new OperationCanceledException("shutdown"));
            _outcomes.WaitForFailures(4);
            Assert.IsInstanceOf<OperationCanceledException>(_outcomes.Failure("waits"));
            Assert.IsInstanceOf<OperationCanceledException>(_outcomes.Failure("m0"));
            Assert.AreEqual(0, _outcomes.Order.Count);
            AssertItemsReturned(4);
        }

        // The hostile interleaving: producers post into a small DropOldest queue while it is drained, shed and
        // finally shut down. Every item must end exactly once, and none twice in the pool.
        [Test]
        public void ConcurrentPostDrainShedAndShutdown_EndsEveryItemOnce()
        {
            const int producers = 4;
            const int postsPerProducer = 5_000;
            var queue = Queue(MainThreadBackpressurePolicy.DropOldest, capacity: 8);
            var ended = new int[producers * postsPerProducer];
            var total = 0;
            PostedWork run = (owner, callback, state) => End((int)state);
            PostedWorkFailed fail = (owner, state, exception) => End((int)state);

            void End(int index)
            {
                Interlocked.Increment(ref ended[index]);
                Interlocked.Increment(ref total);
            }

            var tasks = new Task[producers];
            for (var p = 0; p < producers; p++)
            {
                var first = p * postsPerProducer;
                tasks[p] = Task.Run(() =>
                {
                    for (var i = 0; i < postsPerProducer; i++)
                        queue.Post(PostedWorkItem.Rent(run, fail, null, null, first + i));
                });
            }

            var shed = new MainThreadDispatchRejectedException(MainThreadDispatchRejectionReason.LowMemory, "low");
            var all = Task.WhenAll(tasks);
            var closed = false;
            for (var pass = 0; !all.IsCompleted; pass++)
            {
                if (queue.TryDequeue(out var dequeued))
                    dequeued.WorkItem.Execute();
                if (pass % 16 == 0)
                    queue.DropUserWork(shed, maxDrop: 2);
                if (!closed && Volatile.Read(ref total) > ended.Length / 2)
                {
                    closed = true;
                    queue.FailAll(new OperationCanceledException("shutdown"));
                }
            }

            Assert.AreEqual(TaskStatus.RanToCompletion, all.Status);
            queue.FailAll(new OperationCanceledException("shutdown"));
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref total) >= ended.Length, Bound));

            Assert.That(ended, Is.All.EqualTo(1));
            AssertItemsReturned(ended.Length);
        }

        private void Post(MainThreadWorkQueue queue, string name)
        {
            queue.Post(PostedWorkItem.Rent(Run, Fail, _outcomes, null, name));
        }

        private static void Drain(MainThreadWorkQueue queue)
        {
            while (queue.TryDequeue(out var dequeued))
                dequeued.WorkItem.Execute();
        }

        private void AssertRejected(string name, MainThreadDispatchRejectionReason reason)
        {
            var rejection = _outcomes.Failure(name) as MainThreadDispatchRejectedException;
            Assert.IsNotNull(rejection, name);
            Assert.AreEqual(reason, rejection.Reason, name);
        }

        // An item is returned before its callback is called, so the counters are final once the callbacks are.
        private void AssertItemsReturned(int posted)
        {
            var after = PostedWorkItem.Pool.GetDiagnostics();
            Assert.AreEqual(posted, after.RentCount - _before.RentCount, "rented");
            Assert.AreEqual(_before.ActiveCount, after.ActiveCount, "still out");
            Assert.AreEqual(_before.DoubleReturnCount, after.DoubleReturnCount, "returned twice");
        }

        private static MainThreadWorkQueue Queue(MainThreadBackpressurePolicy policy, int capacity)
        {
            return new MainThreadWorkQueue(Settings(policy, capacity));
        }

        private static MainThreadDispatcherSettings Settings(MainThreadBackpressurePolicy policy, int capacity)
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = capacity,
                BackpressurePolicy = policy,
                MaxPendingWaiters = 8,
                WaitTimeout = TimeSpan.Zero
            };
        }

        /// <summary>What happened to each named item.</summary>
        private sealed class Outcomes
        {
            private readonly Dictionary<string, (Exception Exception, int Thread)> _failures =
                new Dictionary<string, (Exception, int)>();

            public List<string> Order { get; } = new List<string>();

            public int FailureCount
            {
                get
                {
                    lock (_failures)
                        return _failures.Count;
                }
            }

            public void Ran(string name) => Order.Add(name);

            public void Failed(string name, Exception exception)
            {
                lock (_failures)
                    _failures.Add(name, (exception, Thread.CurrentThread.ManagedThreadId));
            }

            public Exception Failure(string name)
            {
                lock (_failures)
                    return _failures.TryGetValue(name, out var failure) ? failure.Exception : null;
            }

            public int FailureThread(string name)
            {
                lock (_failures)
                    return _failures[name].Thread;
            }

            public void WaitForFailures(int count)
            {
                Assert.IsTrue(SpinWait.SpinUntil(() => FailureCount >= count, Bound), "failures: " + FailureCount);
            }
        }

        private sealed class Recording : IMainThreadDispatchWorkItem
        {
            private readonly string _name;
            private readonly Outcomes _outcomes;

            public Recording(string name, Outcomes outcomes)
            {
                _name = name;
                _outcomes = outcomes;
            }

            public void Execute() => _outcomes.Ran(_name);

            public void Fail(Exception exception) => _outcomes.Failed(_name, exception);
        }
    }
}
