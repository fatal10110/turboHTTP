using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Queued work on the live dispatcher ends the same for an <see cref="Action"/> and a
    /// <see cref="Func{TResult}"/> (#1851). Inline execution is off, and the test drains the queue itself, so each
    /// outcome is decided within the test. Every outcome is covered without an engine in MainThreadQueuedOutcomeTests.
    /// </summary>
    public class MainThreadDispatcherQueuedFormsTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private MainThreadDispatcherSettings _saved;
        private MainThreadDispatcher _dispatcher;

        [SetUp]
        public void SetUp()
        {
            _dispatcher = MainThreadDispatcher.Instance;
            _saved = MainThreadDispatcher.GetSettings();
        }

        [TearDown]
        public void TearDown()
        {
            MainThreadDispatcher.Configure(_saved);
        }

        [Test]
        public void ResultExceptionAndCancellation_EndTheTask([Values] bool useFunc)
        {
            Configure(capacity: 8, MainThreadBackpressurePolicy.Reject);
            using var cts = new CancellationTokenSource();
            var failure = new InvalidOperationException("work failed");
            var ran = new List<string>();

            var succeeds = Dispatch(useFunc, () => ran.Add("succeeds"), CancellationToken.None);
            var throws = Dispatch(useFunc, () => throw failure, CancellationToken.None);
            var canceled = Dispatch(useFunc, () => ran.Add("canceled"), cts.Token);
            Assert.IsFalse(succeeds.IsCompleted, "the work is queued, not run inline");
            cts.Cancel();

            _dispatcher.DrainQueueWithinFrameBudget();
            WaitFor(succeeds, throws, canceled);

            Assert.AreEqual(TaskStatus.RanToCompletion, succeeds.Status);
            Assert.AreEqual(TaskStatus.Faulted, throws.Status);
            Assert.AreSame(failure, throws.Exception.InnerException);
            Assert.AreEqual(TaskStatus.Canceled, canceled.Status);
            Assert.AreEqual(new[] { "succeeds" }, ran);
        }

        [Test]
        public void DropOldest_FaultsTheEvictedWork([Values] bool useFunc)
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.DropOldest);
            var ran = new List<string>();
            var oldest = Dispatch(useFunc, () => ran.Add("oldest"), CancellationToken.None);
            var newest = Dispatch(useFunc, () => ran.Add("newest"), CancellationToken.None);

            _dispatcher.DrainQueueWithinFrameBudget();
            WaitFor(oldest, newest);

            Assert.AreEqual(TaskStatus.Faulted, oldest.Status);
            var rejected = oldest.Exception.InnerException as MainThreadDispatchRejectedException;
            Assert.IsNotNull(rejected, oldest.Exception.ToString());
            Assert.AreEqual(MainThreadDispatchRejectionReason.DroppedOldest, rejected.Reason);
            Assert.AreEqual(TaskStatus.RanToCompletion, newest.Status);
            Assert.AreEqual(new[] { "newest" }, ran);
        }

        [Test]
        public void ThrowingRelease_IsLogged_AndTheTaskStaysCanceled()
        {
            Configure(capacity: 8, MainThreadBackpressurePolicy.Reject);
            using var cts = new CancellationTokenSource();
            var task = MainThreadDispatcher.ExecuteAsync<object>(
                () =>
                {
                    cts.Cancel();
                    return this;
                },
                _ => throw new InvalidOperationException("release failed"),
                cts.Token);
            var next = MainThreadDispatcher.ExecuteAsync(() => { });

            LogAssert.Expect(LogType.Warning, new Regex("abandoned main-thread result failed: release failed"));
            _dispatcher.DrainQueueWithinFrameBudget();
            WaitFor(task, next);

            Assert.AreEqual(TaskStatus.Canceled, task.Status);
            Assert.AreEqual(TaskStatus.RanToCompletion, next.Status);
        }

        private static Task Dispatch(bool useFunc, Action work, CancellationToken cancellationToken)
        {
            if (!useFunc)
                return MainThreadDispatcher.ExecuteAsync(work, cancellationToken);

            return MainThreadDispatcher.ExecuteAsync(
                () =>
                {
                    work();
                    return 1;
                },
                cancellationToken);
        }

        private static void Configure(int capacity, MainThreadBackpressurePolicy policy)
        {
            MainThreadDispatcher.Configure(new MainThreadDispatcherSettings
            {
                UserQueueCapacity = capacity,
                BackpressurePolicy = policy,
                MaxWorkTimeMs = 60_000,
                AllowInlineExecutionOnMainThread = false
            });
        }

        // The tasks complete on the thread pool, not on the blocked main thread.
        private static void WaitFor(params Task[] tasks)
        {
            Assert.IsTrue(
                SpinWait.SpinUntil(() => Array.TrueForAll(tasks, task => task.IsCompleted), Bound),
                "a queued task did not complete");
        }
    }
}
