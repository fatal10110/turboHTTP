#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// What one queued dispatch with a task allocates from the call to the drained work (#1851), and the lane a
    /// queued lifecycle call keeps. The engine-free harness only, set up as in MainThreadDispatchAllocationTests,
    /// which holds the budget of the fire-and-forget path.
    /// </summary>
    [TestFixture]
    public sealed class MainThreadQueuedDispatchTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private MainThreadDispatcherSettings _savedSettings;
        private object _savedInstance;
        private object _savedState;
        private object _savedMainThreadId;
        private MainThreadDispatcher _dispatcher;

        [SetUp]
        public void SetUp()
        {
            _savedSettings = MainThreadDispatcher.GetSettings();
            _savedInstance = Field("_instance").GetValue(null);
            _savedState = Field("_state").GetValue(null);
            _savedMainThreadId = Field("_mainThreadManagedId").GetValue(null);

            _dispatcher = (MainThreadDispatcher)RuntimeHelpers.GetUninitializedObject(typeof(MainThreadDispatcher));
            Field("_instance").SetValue(null, _dispatcher);
            Field("_state").SetValue(null, (int)MainThreadDispatcherLifecycleState.Ready);
            Field("_mainThreadManagedId").SetValue(null, int.MaxValue);
        }

        [TearDown]
        public void TearDown()
        {
            MainThreadDispatcher.Configure(_savedSettings);
            Field("_mainThreadManagedId").SetValue(null, _savedMainThreadId);
            Field("_state").SetValue(null, _savedState);
            Field("_instance").SetValue(null, _savedInstance);
        }

        // The budgets are what a dispatch allocated while each form had its own body (.NET 8, 64-bit). The last
        // assertion holds on any runtime: the Action form runs as the same work item, without an adapter.
        [TestCase(false, 608, 624)]
        [TestCase(true, 672, 688)]
        public void QueuedDispatch_AllocatesNoMoreThanWithSeparateBodies(
            bool cancelable, long actionBudget, long funcBudget)
        {
            using var cts = new CancellationTokenSource();
            var token = cancelable ? cts.Token : CancellationToken.None;
            Action action = () => { };
            Func<bool> func = () => true;
            Func<object> reference = () => null;

            var actionBytes = PerDispatch(() => MainThreadDispatcher.ExecuteAsync(action, token));
            var funcBytes = PerDispatch(() => MainThreadDispatcher.ExecuteAsync(func, token));
            var referenceBytes = PerDispatch(() => MainThreadDispatcher.ExecuteAsync(reference, token));

            TestContext.Out.WriteLine("queued cancelable=" + cancelable + " action=" + actionBytes +
                " func_bool=" + funcBytes + " func_object=" + referenceBytes);
            Assert.LessOrEqual(actionBytes, actionBudget);
            Assert.LessOrEqual(funcBytes, funcBudget);
            Assert.LessOrEqual(referenceBytes, funcBudget);
            Assert.LessOrEqual(actionBytes, funcBytes, "the Action form adds an allocation to the Func form");
        }

        // Lifecycle work passes its flag to the queue: a full user lane neither refuses nor evicts it, and it keeps
        // its place between the user items queued before and after it (#1478).
        [TestCase(MainThreadBackpressurePolicy.Reject)]
        [TestCase(MainThreadBackpressurePolicy.DropOldest)]
        public void QueuedLifecycleWork_FullQueue_KeepsItsPlace(MainThreadBackpressurePolicy policy)
        {
            var settings = MainThreadDispatcher.GetSettings();
            settings.UserQueueCapacity = 1;
            settings.BackpressurePolicy = policy;
            settings.MaxItemsPerFrame = 100;
            settings.MaxWorkTimeMs = 60_000;
            MainThreadDispatcher.Configure(settings);

            var ran = new List<string>();
            var before = MainThreadDispatcher.ExecuteInOrderAsync(() => ran.Add("before"));
            var lifecycle = MainThreadDispatcher.ExecuteLifecycleInOrderAsync(() => ran.Add("lifecycle"));
            var after = MainThreadDispatcher.ExecuteInOrderAsync(() => ran.Add("after"));

            _dispatcher.DrainQueueWithinFrameBudget();
            Assert.IsTrue(Task.WhenAll(
                Task.WhenAny(before), Task.WhenAny(lifecycle), Task.WhenAny(after)).Wait(Bound));

            Assert.AreEqual(TaskStatus.RanToCompletion, lifecycle.Status);
            var dropped = policy == MainThreadBackpressurePolicy.Reject ? after : before;
            Assert.IsInstanceOf<MainThreadDispatchRejectedException>(dropped.Exception?.InnerException);
            Assert.AreEqual(
                policy == MainThreadBackpressurePolicy.Reject
                    ? new[] { "before", "lifecycle" }
                    : new[] { "lifecycle", "after" },
                ran);
        }

        // The task completes on the thread pool, whose allocations the per-thread counter does not see; what the
        // caller and the drain allocate is all there is on this thread.
        private long PerDispatch(Action dispatch)
        {
            return ThreadAllocations.PerRun(() =>
            {
                dispatch();
                _dispatcher.DrainQueueWithinFrameBudget();
            });
        }

        private static FieldInfo Field(string name)
        {
            var field = typeof(MainThreadDispatcher).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(field, name);
            return field;
        }
    }
}
#endif
