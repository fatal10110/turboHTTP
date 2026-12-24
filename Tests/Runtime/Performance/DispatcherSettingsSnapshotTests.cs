#if NETCOREAPP
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// The dispatcher reads its settings from a published snapshot (#971): an idle drain and an inline
    /// dispatch neither copy them nor take the lifecycle lock. The engine-free harness only: the dispatcher
    /// object is created without running a constructor, so no native engine call is made. The budget on the
    /// live dispatcher is <c>UnityPerformanceBudgetTests.DispatcherBudget_IdleDrain_AllocatesNothing</c>.
    /// </summary>
    [TestFixture]
    public sealed class DispatcherSettingsSnapshotTests
    {
        // Only bounds a failing run: the worker finishes at once unless it waits for the held lock.
        private static readonly TimeSpan BlockedBound = TimeSpan.FromSeconds(10);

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
            BecomeMainThread();
        }

        [TearDown]
        public void TearDown()
        {
            MainThreadDispatcher.Configure(_savedSettings);
            Field("_mainThreadManagedId").SetValue(null, _savedMainThreadId);
            Field("_state").SetValue(null, _savedState);
            Field("_instance").SetValue(null, _savedInstance);
        }

        [Test]
        public void IdleDrain_AllocatesNothing()
        {
            var bytes = ThreadAllocations.PerRun(_dispatcher.DrainQueueWithinFrameBudget);

            TestContext.Out.WriteLine("dispatcher_idle_drain bytes=" + bytes);
            Assert.AreEqual(0, bytes);
        }

        [Test]
        public void InlineDispatch_AllocatesNoSettingsCopy()
        {
            Action action = () => { };
            var result = new object();
            Func<object> func = () => result;

            var completedTask = ThreadAllocations.PerRun(() => Task.FromResult(result));
            var inlineAction = ThreadAllocations.PerRun(() => MainThreadDispatcher.ExecuteAsync(action));
            var inlineFunc = ThreadAllocations.PerRun(() => MainThreadDispatcher.ExecuteAsync(func));
            var inlineFinalization = ThreadAllocations.PerRun(
                () => MainThreadDispatcher.ExecuteFinalizationAsync(func, null, CancellationToken.None));

            Assert.AreEqual(0, inlineAction);
            Assert.AreEqual(completedTask, inlineFunc, "only the result task");
            Assert.AreEqual(completedTask, inlineFinalization, "only the result task");
        }

        [Test]
        public void InternalReads_DoNotTakeTheLifecycleLock()
        {
            var lifecycleLock = Field("LifecycleLock").GetValue(null);
            Exception failure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    BecomeMainThread();
                    _dispatcher.DrainQueueWithinFrameBudget();
                    MainThreadDispatcher.HandleLowMemory();
                    Assert.IsTrue(MainThreadDispatcher.ExecuteAsync(() => { }).IsCompletedSuccessfully);
                    Assert.IsTrue(MainThreadDispatcher.ExecuteAsync(() => 1).IsCompletedSuccessfully);
                    Assert.IsTrue(MainThreadDispatcher
                        .ExecuteFinalizationAsync(() => 1, null, CancellationToken.None).IsCompletedSuccessfully);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }) { IsBackground = true };

            bool finished;
            lock (lifecycleLock)
            {
                worker.Start();
                finished = worker.Join(BlockedBound);
            }

            worker.Join();
            Assert.IsNull(failure, failure?.ToString());
            Assert.IsTrue(finished, "the internal paths waited for the lifecycle lock");
        }

        [Test]
        public void Configure_AppliesToTheNextDrain_AndLaterEditsOfACopyDoNot()
        {
            var configured = MainThreadDispatcher.GetSettings();
            configured.AllowInlineExecutionOnMainThread = false;
            configured.MaxItemsPerFrame = 1;
            configured.MaxWorkTimeMs = 60_000;
            MainThreadDispatcher.Configure(configured);

            configured.MaxItemsPerFrame = 100;
            MainThreadDispatcher.GetSettings().MaxItemsPerFrame = 100;

            var ran = 0;
            for (var i = 0; i < 3; i++)
                _ = MainThreadDispatcher.ExecuteAsync(() => { ran++; });

            _dispatcher.DrainQueueWithinFrameBudget();
            Assert.AreEqual(1, ran, "the drain uses the configured values, not an edited copy");
            Assert.AreEqual(1, MainThreadDispatcher.GetSettings().MaxItemsPerFrame);

            MainThreadDispatcher.Configure(configured);
            _dispatcher.DrainQueueWithinFrameBudget();
            Assert.AreEqual(3, ran, "a new Configure applies to the next drain");
        }

        private static void BecomeMainThread()
        {
            Field("_mainThreadManagedId").SetValue(null, Thread.CurrentThread.ManagedThreadId);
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
