using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// When a main-thread call runs inline on the live dispatcher in Play Mode (#1875): user work follows the
    /// setting, control work always does, in-order work never does. The other lifecycle states and the calls from
    /// a worker are covered without an engine in MainThreadInlineDispatchTests.
    /// </summary>
    public class MainThreadDispatcherInlineConditionTests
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
        public void MainThreadCall_RunsInlineOrQueuesByLane([Values] bool inlineAllowed)
        {
            var settings = _saved.Clone();
            settings.AllowInlineExecutionOnMainThread = inlineAllowed;
            settings.MaxItemsPerFrame = 1_000;
            settings.MaxWorkTimeMs = 60_000;
            MainThreadDispatcher.Configure(settings);
            var ran = new List<string>();

            // The outer task ends when the worker's call has returned, with the work queued.
            var worker = Task.Factory.StartNew(
                () => MainThreadDispatcher.ExecuteAsync(() => ran.Add("earlier")),
                CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
            Assert.IsTrue(worker.Wait(Bound));
            var earlier = worker.Result;

            var inOrder = MainThreadDispatcher.ExecuteInOrderAsync(() => ran.Add("in-order"));
            var lifecycle = MainThreadDispatcher.ExecuteLifecycleInOrderAsync(() => ran.Add("lifecycle"));
            Assert.IsEmpty(ran, "in-order work waits behind the earlier work, whatever the setting");

            var control = MainThreadDispatcher.ExecuteControlAsync(() => ran.Add("control"));
            Assert.AreEqual(TaskStatus.RanToCompletion, control.Status);
            Assert.AreEqual(new[] { "control" }, ran);

            var user = MainThreadDispatcher.ExecuteAsync(() => ran.Add("user"));
            Assert.AreEqual(inlineAllowed, user.IsCompleted);

            _dispatcher.DrainQueueWithinFrameBudget();
            var tasks = new[] { earlier, inOrder, lifecycle, user };
            Assert.IsTrue(
                SpinWait.SpinUntil(() => Array.TrueForAll(tasks, task => task.IsCompleted), Bound),
                "a queued task did not complete");

            Assert.AreEqual(
                inlineAllowed
                    ? new[] { "control", "user", "earlier", "in-order", "lifecycle" }
                    : new[] { "control", "earlier", "in-order", "lifecycle", "user" },
                ran);
        }
    }
}
