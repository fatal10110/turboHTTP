using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1478: lifecycle work (WebSocket connected/closed/disconnected) is never dropped by user-lane
    /// backpressure and never overtakes the user items queued before it, while the user lane stays
    /// within its capacity. #974: EnqueueAsync is the one backpressure implementation. The queue is
    /// driven directly on the test thread (TryDequeue stands in for the main-thread drain), so the
    /// interleavings are deterministic and need no player loop.
    /// </summary>
    [TestFixture]
    public class MainThreadWorkQueueLifecycleTests
    {
        private const MainThreadDispatcherWorkKind User = MainThreadDispatcherWorkKind.User;

        [Test]
        public void Reject_LifecycleBehindFullUserLane_RunsAfterEarlierItems_AndBeforeLaterOnes()
        {
            var queue = new MainThreadWorkQueue(Settings(MainThreadBackpressurePolicy.Reject));
            var log = new List<string>();
            try
            {
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m0", log), User, default).IsCompletedSuccessfully);
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m1", log), User, default).IsFaulted, "m1 is rejected");

                var closed = queue.EnqueueAsync(new Recording("closed", log), User, default, lifecycle: true);
                Assert.IsTrue(closed.IsCompletedSuccessfully, "a lifecycle item is never rejected");
                Assert.AreEqual(1, queue.SnapshotMetrics().UserQueueDepth, "the user lane stays at its capacity");

                RunNext(queue);
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m2", log), User, default).IsCompletedSuccessfully);
                RunNext(queue);
                RunNext(queue);

                CollectionAssert.AreEqual(new[] { "m0", "closed", "m2" }, log);
                Assert.IsFalse(queue.TryDequeue(out _));
            }
            finally
            {
                queue.FailAll(new OperationCanceledException("test end"));
            }
        }

        [Test]
        public void DropOldest_EvictedLifecycle_IsKept_AndRunsBeforeTheItemThatEvictedIt()
        {
            var queue = new MainThreadWorkQueue(Settings(MainThreadBackpressurePolicy.DropOldest));
            var log = new List<string>();
            try
            {
                Assert.IsTrue(queue.EnqueueAsync(new Recording("closed", log), User, default, lifecycle: true)
                    .IsCompletedSuccessfully);
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m1", log), User, default).IsCompletedSuccessfully);
                Assert.AreEqual(1, queue.SnapshotMetrics().UserQueueDepth, "the user lane stays at its capacity");
                Assert.AreEqual(0, queue.SnapshotMetrics().DroppedItems, "the lifecycle item is not dropped");

                Drain(queue);

                CollectionAssert.AreEqual(new[] { "closed", "m1" }, log);
            }
            finally
            {
                queue.FailAll(new OperationCanceledException("test end"));
            }
        }

        [Test]
        public void DropOldest_EvictedMessage_IsStillDropped()
        {
            var queue = new MainThreadWorkQueue(Settings(MainThreadBackpressurePolicy.DropOldest));
            var log = new List<string>();
            try
            {
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m0", log), User, default).IsCompletedSuccessfully);
                Assert.IsTrue(queue.EnqueueAsync(new Recording("closed", log), User, default, lifecycle: true)
                    .IsCompletedSuccessfully);

                Drain(queue);

                CollectionAssert.AreEqual(new[] { "failed:m0:DroppedOldest", "closed" }, log);
            }
            finally
            {
                queue.FailAll(new OperationCanceledException("test end"));
            }
        }

        [Test]
        public void Wait_WaiterLimitReached_LifecycleRunsAfterTheQueuedItem_AndMessagesAreRejected()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Wait);
            settings.MaxPendingWaiters = 1;
            settings.WaitTimeout = TimeSpan.FromHours(1);
            var queue = new MainThreadWorkQueue(settings);
            var log = new List<string>();
            Task waiting = null;
            try
            {
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m0", log), User, default).IsCompletedSuccessfully);
                waiting = queue.EnqueueAsync(new Recording("m1", log), User, default).AsTask();
                Assert.IsFalse(waiting.IsCompleted, "m1 waits for space");

                var limited = queue.EnqueueAsync(new Recording("m2", log), User, default);
                Assert.IsTrue(limited.IsFaulted, "an ordinary item past the waiter limit is rejected");
                Assert.AreEqual(
                    MainThreadDispatchRejectionReason.WaiterLimitReached,
                    ((MainThreadDispatchRejectedException)limited.AsTask().Exception.InnerException).Reason);

                var closed = queue.EnqueueAsync(new Recording("closed", log), User, default, lifecycle: true);
                Assert.IsTrue(closed.IsCompletedSuccessfully, "a lifecycle item past the waiter limit is kept");

                RunNext(queue);
                RunNext(queue);

                CollectionAssert.AreEqual(new[] { "m0", "closed" }, log);
            }
            finally
            {
                queue.FailAll(new OperationCanceledException("test end"));
                _ = waiting?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        [Test]
        public void LowMemoryShed_KeepsLifecycle_AndRunsItBeforeLaterItems()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Reject);
            settings.UserQueueCapacity = 4;
            var queue = new MainThreadWorkQueue(settings);
            var log = new List<string>();
            try
            {
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m0", log), User, default).IsCompletedSuccessfully);
                Assert.IsTrue(queue.EnqueueAsync(new Recording("closed", log), User, default, lifecycle: true)
                    .IsCompletedSuccessfully);
                Assert.IsTrue(queue.EnqueueAsync(new Recording("m2", log), User, default).IsCompletedSuccessfully);

                var shed = queue.DropUserWork(
                    new MainThreadDispatchRejectedException(MainThreadDispatchRejectionReason.LowMemory, "low memory"),
                    maxDrop: 2);

                Assert.AreEqual(1, shed, "only the message is shed");
                Drain(queue);
                CollectionAssert.AreEqual(new[] { "failed:m0:LowMemory", "closed", "m2" }, log);
            }
            finally
            {
                queue.FailAll(new OperationCanceledException("test end"));
            }
        }

        // An evicted lifecycle entry must not land behind a lane entry queued after it: here
        // "closed" is already in the lifecycle lane when shedding evicts "connected".
        [Test]
        public void LowMemoryShed_EvictedLifecycle_RunsBeforeLaneEntryQueuedAfterIt()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Reject);
            settings.UserQueueCapacity = 2;
            var queue = new MainThreadWorkQueue(settings);
            var log = new List<string>();
            try
            {
                EnqueueConnectedMessageClosed(queue, log);

                var shed = queue.DropUserWork(
                    new MainThreadDispatchRejectedException(MainThreadDispatchRejectionReason.LowMemory, "low memory"),
                    maxDrop: 1);

                Assert.AreEqual(0, shed, "the lifecycle item is moved, not shed");
                Drain(queue);
                CollectionAssert.AreEqual(new[] { "connected", "m1", "closed" }, log);
            }
            finally
            {
                queue.FailAll(new OperationCanceledException("test end"));
            }
        }

        [Test]
        public void ReconfigureShrink_EvictedLifecycle_RunsBeforeLaneEntryQueuedAfterIt()
        {
            var settings = Settings(MainThreadBackpressurePolicy.Reject);
            settings.UserQueueCapacity = 2;
            var queue = new MainThreadWorkQueue(settings);
            var log = new List<string>();
            try
            {
                EnqueueConnectedMessageClosed(queue, log);

                queue.Reconfigure(Settings(MainThreadBackpressurePolicy.Reject));

                Drain(queue);
                CollectionAssert.AreEqual(new[] { "connected", "m1", "closed" }, log);
            }
            finally
            {
                queue.FailAll(new OperationCanceledException("test end"));
            }
        }

        // Capacity 2: "connected" (lifecycle) and "m1" fill the user lane, so "closed" (lifecycle) goes
        // to the lifecycle lane behind both.
        private static void EnqueueConnectedMessageClosed(MainThreadWorkQueue queue, List<string> log)
        {
            Assert.IsTrue(queue.EnqueueAsync(new Recording("connected", log), User, default, lifecycle: true)
                .IsCompletedSuccessfully);
            Assert.IsTrue(queue.EnqueueAsync(new Recording("m1", log), User, default).IsCompletedSuccessfully);
            Assert.IsTrue(queue.EnqueueAsync(new Recording("closed", log), User, default, lifecycle: true)
                .IsCompletedSuccessfully);
            Assert.AreEqual(2, queue.SnapshotMetrics().UserQueueDepth);
        }

        [Test]
        public void FailAll_FailsWaitingLifecycleWork()
        {
            var queue = new MainThreadWorkQueue(Settings(MainThreadBackpressurePolicy.Reject));
            var log = new List<string>();
            Assert.IsTrue(queue.EnqueueAsync(new Recording("m0", log), User, default).IsCompletedSuccessfully);
            Assert.IsTrue(queue.EnqueueAsync(new Recording("closed", log), User, default, lifecycle: true)
                .IsCompletedSuccessfully);

            queue.FailAll(new OperationCanceledException("shutdown"));

            CollectionAssert.AreEquivalent(new[] { "failed:m0:", "failed:closed:" }, log);
            Assert.IsFalse(queue.TryDequeue(out _));
        }

        // #974: the immediate-enqueue duplicate of the backpressure switch is gone.
        [Test]
        public void TryEnqueueImmediate_IsRemoved()
        {
            var method = typeof(MainThreadWorkQueue).GetMethod(
                "TryEnqueueImmediate",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            Assert.IsNull(method, "EnqueueAsync is the one backpressure implementation");
        }

        private static MainThreadDispatcherSettings Settings(MainThreadBackpressurePolicy policy)
        {
            return new MainThreadDispatcherSettings
            {
                UserQueueCapacity = 1,
                BackpressurePolicy = policy,
                MaxPendingWaiters = 8,
                AllowInlineExecutionOnMainThread = false
            };
        }

        private static void RunNext(MainThreadWorkQueue queue)
        {
            Assert.IsTrue(queue.TryDequeue(out var next), "an item is queued");
            next.WorkItem.Execute();
        }

        private static void Drain(MainThreadWorkQueue queue)
        {
            while (queue.TryDequeue(out var next))
                next.WorkItem.Execute();
        }

        private sealed class Recording : IMainThreadDispatchWorkItem
        {
            private readonly string _name;
            private readonly List<string> _log;

            public Recording(string name, List<string> log)
            {
                _name = name;
                _log = log;
            }

            public void Execute()
            {
                _log.Add(_name);
            }

            public void Fail(Exception exception)
            {
                var reason = exception is MainThreadDispatchRejectedException rejected ? rejected.Reason.ToString() : string.Empty;
                _log.Add("failed:" + _name + ":" + reason);
            }
        }
    }
}
