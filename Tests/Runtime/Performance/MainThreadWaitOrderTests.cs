using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #1802: under Wait a freed slot belongs to the oldest waiter, so user work is delivered in the order it was
    /// offered, a wait that ends early passes its turn on, and every item ends exactly once.
    /// </summary>
    [TestFixture]
    public sealed class MainThreadWaitOrderTests
    {
        private const MainThreadDispatcherWorkKind User = MainThreadDispatcherWorkKind.User;

        // Only bounds a failing run.
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private static readonly PostedWork Run = (owner, callback, state) => ((Outcomes)owner).Ran((string)state);

        private static readonly PostedWorkFailed Fail =
            (owner, state, exception) => ((Outcomes)owner).Failed((string)state, exception);

        private Outcomes _outcomes;

        [SetUp]
        public void SetUp()
        {
            _outcomes = new Outcomes();
        }

        // The test thread holds the queue's lock from the dequeue that frees the slot until newer work is offered.
        // A woken waiter that has to come back for its slot cannot, so the overtaking happens on every run.
        [TestCase(false)]
        [TestCase(true)]
        public void NewWorkOfferedBeforeTheWaiterContinues_RunsAfterIt(bool post)
        {
            var queue = Queue(capacity: 1);
            Offer(queue, "m0", post);
            Offer(queue, "m1", post);
            Assert.AreEqual(1, queue.SnapshotMetrics().WaiterDepth, "m1 waits");

            lock (Gate(queue))
            {
                RunNext(queue);
                Offer(queue, "m2", post);
            }

            RunUntilEnded(queue, 3);

            CollectionAssert.AreEqual(new[] { "m0", "m1", "m2" }, _outcomes.Order);
            Assert.AreEqual(0, _outcomes.FailureCount);
        }

        [Test]
        public void MixedPostTaskAndLifecycleWork_RunsInTheOrderOffered_WithinCapacity()
        {
            var queue = Queue(capacity: 2);
            var expected = new List<string>();
            for (var i = 0; i < 8; i++)
            {
                expected.Add("w" + i);
                if (i == 5)
                    Assert.IsFalse(Enqueue(queue, "w5", lifecycle: true).IsCompleted);
                else
                    Offer(queue, "w" + i, post: i % 2 == 0);
            }

            for (var left = expected.Count; left > 0; left--)
            {
                var metrics = queue.SnapshotMetrics();
                Assert.AreEqual(Math.Min(2, left), metrics.UserQueueDepth);
                Assert.AreEqual(Math.Max(0, left - 2), metrics.WaiterDepth);
                RunNext(queue);
            }

            CollectionAssert.AreEqual(expected, _outcomes.Order);
            Assert.IsFalse(queue.TryDequeue(out _));
        }

        [Test]
        public void CanceledWaiter_PassesItsTurnToTheNextOne()
        {
            var queue = Queue(capacity: 1);
            using (var cts = new CancellationTokenSource())
            {
                Offer(queue, "m0", post: true);
                var canceled = Enqueue(queue, "canceled", cancellationToken: cts.Token);
                Offer(queue, "m1", post: true);
                Offer(queue, "m2", post: false);

                cts.Cancel();
                Assert.AreEqual(2, queue.SnapshotMetrics().WaiterDepth, "it left before Cancel returned");
                Drain(queue);

                WaitFor(canceled);
                Assert.IsTrue(canceled.IsCanceled, canceled.Status.ToString());
                CollectionAssert.AreEqual(new[] { "m0", "m1", "m2" }, _outcomes.Order);
            }
        }

        // A slot was granted first: the cancellation comes too late, and the item runs once.
        [Test]
        public void CancelAfterTheSlotWasGranted_StillRunsTheItemOnce()
        {
            var queue = Queue(capacity: 1);
            using (var cts = new CancellationTokenSource())
            {
                Offer(queue, "m0", post: true);
                var granted = Enqueue(queue, "m1", cancellationToken: cts.Token);
                RunNext(queue);
                cts.Cancel();
                Drain(queue);

                WaitFor(granted);
                Assert.AreEqual(TaskStatus.RanToCompletion, granted.Status);
                CollectionAssert.AreEqual(new[] { "m0", "m1" }, _outcomes.Order);
            }
        }

        [Test]
        public void TimedOutWaiter_DoesNotBlockTheWorkBehindIt()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Wait, capacity: 1);
            settings.WaitTimeout = TimeSpan.FromMilliseconds(1);
            var queue = new MainThreadWorkQueue(settings);
            Offer(queue, "m0", post: true);
            Offer(queue, "timeout", post: true);

            // Waits without a timer from here on.
            settings.WaitTimeout = TimeSpan.Zero;
            queue.Reconfigure(settings);
            Offer(queue, "m1", post: true);
            _outcomes.WaitForFailures(1);
            Drain(queue);

            var rejection = _outcomes.Failure("timeout") as MainThreadDispatchRejectedException;
            Assert.AreEqual(MainThreadDispatchRejectionReason.WaitTimedOut, rejection?.Reason);
            CollectionAssert.AreEqual(new[] { "m0", "m1" }, _outcomes.Order);
        }

        [Test]
        public void TimedOutLifecycleWork_IsKept_AndRunsBeforeWorkAdmittedLater()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Wait, capacity: 1);
            settings.WaitTimeout = TimeSpan.FromMilliseconds(1);
            var queue = new MainThreadWorkQueue(settings);
            Offer(queue, "m0", post: true);
            var closed = Enqueue(queue, "closed", lifecycle: true);

            settings.WaitTimeout = TimeSpan.Zero;
            queue.Reconfigure(settings);
            Offer(queue, "m1", post: true);
            WaitFor(closed);
            Assert.AreEqual(TaskStatus.RanToCompletion, closed.Status);
            Drain(queue);

            CollectionAssert.AreEqual(new[] { "m0", "closed", "m1" }, _outcomes.Order);
        }

        // Setting up the wait fails after the item joined the list: it leaves the list and never runs.
        [Test]
        public void TimeoutTheTimerCannotHold_RefusesTheItem_AndLeavesNoWaiter()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Wait, capacity: 1);
            settings.WaitTimeout = TimeSpan.MaxValue;
            var queue = new MainThreadWorkQueue(settings);
            Offer(queue, "m0", post: true);
            Offer(queue, "m1", post: true);

            _outcomes.WaitForFailures(1);
            Assert.IsInstanceOf<ArgumentOutOfRangeException>(_outcomes.Failure("m1"));
            Assert.AreEqual(0, queue.SnapshotMetrics().WaiterDepth);
            Drain(queue);
            CollectionAssert.AreEqual(new[] { "m0" }, _outcomes.Order);
        }

        [Test]
        public void SheddingAndGrowing_AdmitTheOldestWaitersFirst()
        {
            var queue = Queue(capacity: 1);
            for (var i = 0; i < 5; i++)
                Offer(queue, "m" + i, post: true);

            Assert.AreEqual(1, queue.DropUserWork(new OperationCanceledException("shed"), maxDrop: 4));
            Assert.AreEqual(1, queue.SnapshotMetrics().UserQueueDepth);
            Assert.AreEqual(3, queue.SnapshotMetrics().WaiterDepth);

            queue.Reconfigure(Settings(MainThreadBackpressurePolicy.Wait, capacity: 3));
            Assert.AreEqual(3, queue.SnapshotMetrics().UserQueueDepth);
            Assert.AreEqual(1, queue.SnapshotMetrics().WaiterDepth);

            Offer(queue, "m5", post: true);
            Drain(queue);
            CollectionAssert.AreEqual(new[] { "m1", "m2", "m3", "m4", "m5" }, _outcomes.Order);
        }

        [Test]
        public void Shrinking_KeepsTheWaitersInOrder_WithinTheNewCapacity()
        {
            var queue = Queue(capacity: 3);
            for (var i = 0; i < 5; i++)
                Offer(queue, "m" + i, post: true);

            queue.Reconfigure(Settings(MainThreadBackpressurePolicy.Wait, capacity: 1));
            Assert.AreEqual(1, queue.SnapshotMetrics().UserQueueDepth);
            Assert.AreEqual(2, queue.SnapshotMetrics().WaiterDepth);
            Drain(queue);

            CollectionAssert.AreEqual(new[] { "m2", "m3", "m4" }, _outcomes.Order);
            _outcomes.WaitForFailures(2);
        }

        [Test]
        public void ChangeToReject_RejectsNewWork_AndStillAdmitsTheWaiter()
        {
            var queue = Queue(capacity: 1);
            Offer(queue, "m0", post: true);
            Offer(queue, "m1", post: true);
            queue.Reconfigure(Settings(MainThreadBackpressurePolicy.Reject, capacity: 1));

            RunNext(queue);
            Offer(queue, "m2", post: true);
            Drain(queue);

            CollectionAssert.AreEqual(new[] { "m0", "m1" }, _outcomes.Order);
            var rejection = _outcomes.Failure("m2") as MainThreadDispatchRejectedException;
            Assert.AreEqual(MainThreadDispatchRejectionReason.QueueFull, rejection?.Reason);
        }

        [Test]
        public void ChangeToDropOldest_KeepsTheNewestWorkOffered_InOrder()
        {
            var queue = Queue(capacity: 2);
            for (var i = 0; i < 5; i++)
                Offer(queue, "m" + i, post: true);
            queue.Reconfigure(Settings(MainThreadBackpressurePolicy.DropOldest, capacity: 2));

            Offer(queue, "m5", post: true);
            Assert.AreEqual(2, queue.SnapshotMetrics().UserQueueDepth);
            Assert.AreEqual(0, queue.SnapshotMetrics().WaiterDepth);
            Assert.AreEqual(4, queue.SnapshotMetrics().DroppedItems);
            Drain(queue);

            _outcomes.WaitForFailures(4);
            CollectionAssert.AreEqual(new[] { "m4", "m5" }, _outcomes.Order);
        }

        [Test]
        public void ClosedQueue_TurnsWaitersAwayWhenASlotFrees()
        {
            var queue = Queue(capacity: 1);
            Offer(queue, "m0", post: true);
            Offer(queue, "m1", post: true);
            Offer(queue, "m2", post: true);
            queue.RejectNewWork("closed");
            Drain(queue);

            _outcomes.WaitForFailures(2);
            Assert.IsInstanceOf<InvalidOperationException>(_outcomes.Failure("m1"));
            Assert.IsInstanceOf<InvalidOperationException>(_outcomes.Failure("m2"));
            CollectionAssert.AreEqual(new[] { "m0" }, _outcomes.Order);
        }

        // The hostile interleaving: grants race cancellations, timeouts, shedding and finally a shutdown. Every
        // item either ran or was refused, never both and never twice, and each producer's items ran in order.
        [Test]
        public void ConcurrentGrantCancelTimeoutShedAndShutdown_EndsEveryItemOnce_InOrder()
        {
            const int producers = 4;
            const int perProducer = 2_000;
            var settings = Settings(MainThreadBackpressurePolicy.Wait, capacity: 2);
            settings.MaxPendingWaiters = 64;
            settings.WaitTimeout = TimeSpan.FromMilliseconds(1);
            var queue = new MainThreadWorkQueue(settings);
            var ended = new int[producers * perProducer];
            var lastRun = new int[producers];
            var total = 0;
            var overtaken = 0;
            for (var p = 0; p < producers; p++)
                lastRun[p] = -1;

            void End(int index)
            {
                Interlocked.Increment(ref ended[index]);
                Interlocked.Increment(ref total);
            }

            // Runs on the draining thread only.
            void RunItem(int index)
            {
                if (index < lastRun[index / perProducer])
                    overtaken++;
                lastRun[index / perProducer] = index;
                End(index);
            }

            PostedWork run = (owner, callback, state) => RunItem((int)state);
            PostedWorkFailed fail = (owner, state, exception) => End((int)state);

            async Task EnqueueAndCancel(int index)
            {
                using (var cts = new CancellationTokenSource())
                {
                    var item = new CallbackItem(() => RunItem(index), () => End(index));
                    var enqueued = queue.EnqueueAsync(item, User, cts.Token).AsTask();
                    cts.Cancel();
                    try
                    {
                        await enqueued.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The queue never took it, so nobody else ends it.
                        End(index);
                    }
                }
            }

            var tasks = new Task[producers];
            for (var p = 0; p < producers; p++)
            {
                var first = p * perProducer;
                tasks[p] = Task.Run(async () =>
                {
                    for (var i = 0; i < perProducer; i++)
                    {
                        if (i % 3 == 0)
                            await EnqueueAndCancel(first + i).ConfigureAwait(false);
                        else
                            queue.Post(PostedWorkItem.Rent(run, fail, null, null, first + i));
                    }
                });
            }

            var all = Task.WhenAll(tasks);
            var closed = false;
            var maxDepth = 0;
            for (var pass = 0; !all.IsCompleted; pass++)
            {
                maxDepth = Math.Max(maxDepth, queue.SnapshotMetrics().UserQueueDepth);
                if (queue.TryDequeue(out var dequeued))
                    dequeued.WorkItem.Execute();
                if (pass % 64 == 0)
                    queue.DropUserWork(new OperationCanceledException("shed"), maxDrop: 1);
                if (!closed && Volatile.Read(ref total) > ended.Length * 3 / 4)
                {
                    closed = true;
                    queue.FailAll(new OperationCanceledException("shutdown"));
                }
            }

            Assert.AreEqual(TaskStatus.RanToCompletion, all.Status, all.Exception?.ToString());
            queue.FailAll(new OperationCanceledException("shutdown"));
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref total) >= ended.Length, Bound), "ended: " + total);

            Assert.That(ended, Is.All.EqualTo(1));
            Assert.AreEqual(0, overtaken, "items of one producer that ran after a later one");
            Assert.LessOrEqual(maxDepth, 2);
            Assert.AreEqual(0, queue.SnapshotMetrics().WaiterDepth);
        }

        private void Offer(MainThreadWorkQueue queue, string name, bool post)
        {
            if (post)
                queue.Post(PostedWorkItem.Rent(Run, Fail, _outcomes, null, name));
            else
                _ = Enqueue(queue, name);
        }

        private Task Enqueue(
            MainThreadWorkQueue queue,
            string name,
            bool lifecycle = false,
            CancellationToken cancellationToken = default)
        {
            var item = new CallbackItem(() => _outcomes.Ran(name), () => _outcomes.Failed(name, null));
            return queue.EnqueueAsync(item, User, cancellationToken, lifecycle).AsTask();
        }

        private static void RunNext(MainThreadWorkQueue queue)
        {
            Assert.IsTrue(queue.TryDequeue(out var dequeued));
            dequeued.WorkItem.Execute();
        }

        // A waiter's slot is filled by the dequeue itself, so nothing here has to wait for a continuation.
        private static void Drain(MainThreadWorkQueue queue)
        {
            while (queue.TryDequeue(out var dequeued))
                dequeued.WorkItem.Execute();
        }

        private void RunUntilEnded(MainThreadWorkQueue queue, int count)
        {
            Assert.IsTrue(SpinWait.SpinUntil(
                () =>
                {
                    Drain(queue);
                    return _outcomes.Order.Count + _outcomes.FailureCount >= count;
                },
                Bound));
        }

        private static void WaitFor(Task task)
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => task.IsCompleted, Bound));
        }

        private static object Gate(MainThreadWorkQueue queue)
        {
            var field = typeof(MainThreadWorkQueue).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "the lock that owns the queue's state");
            return field.GetValue(queue);
        }

        private static MainThreadWorkQueue Queue(int capacity)
        {
            return new MainThreadWorkQueue(Settings(MainThreadBackpressurePolicy.Wait, capacity));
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

        /// <summary>What happened to each named item. Items run on the test thread and may fail on any.</summary>
        private sealed class Outcomes
        {
            private readonly Dictionary<string, Exception> _failures = new Dictionary<string, Exception>();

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
                    _failures.Add(name, exception);
            }

            public Exception Failure(string name)
            {
                lock (_failures)
                    return _failures.TryGetValue(name, out var failure) ? failure : null;
            }

            public void WaitForFailures(int count)
            {
                Assert.IsTrue(SpinWait.SpinUntil(() => FailureCount >= count, Bound), "failures: " + FailureCount);
            }
        }

        private sealed class CallbackItem : IMainThreadDispatchWorkItem
        {
            private readonly Action _run;
            private readonly Action _fail;

            public CallbackItem(Action run, Action fail)
            {
                _run = run;
                _fail = fail;
            }

            public void Execute() => _run();

            public void Fail(Exception exception) => _fail();
        }
    }
}
