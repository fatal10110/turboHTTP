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
    /// What each <c>Execute*Async</c> method decides before it queues (#1875): argument, token and initialization
    /// failures, then its own condition for running inline, then the rejection of a terminal state. The engine-free
    /// harness only, set up as in MainThreadQueuedDispatchTests. In-order work on the main thread of a ready
    /// dispatcher asks the engine whether it plays: MainThreadDispatcherInlineConditionTests and
    /// MainThreadDispatcherEditModeInlineTests cover that.
    /// </summary>
    [TestFixture]
    public sealed class MainThreadInlineDispatchTests
    {
        public enum Form
        {
            UserAction,
            UserFunc,
            InOrder,
            LifecycleInOrder,
            Control,
            Finalization
        }

        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private static readonly string[] Fields =
        {
            "_instance", "_state", "_mainThreadManagedId", "_workerCreationContext", "_workerCreationRequest"
        };

        private readonly Dictionary<string, object> _saved = new Dictionary<string, object>();
        private MainThreadDispatcherSettings _savedSettings;
        private MainThreadDispatcher _dispatcher;

        [SetUp]
        public void SetUp()
        {
            _savedSettings = MainThreadDispatcher.GetSettings();
            foreach (var name in Fields)
                _saved[name] = Field(name).GetValue(null);

            _dispatcher = (MainThreadDispatcher)RuntimeHelpers.GetUninitializedObject(typeof(MainThreadDispatcher));
            Field("_instance").SetValue(null, _dispatcher);
            Field("_workerCreationContext").SetValue(null, null);
            Field("_workerCreationRequest").SetValue(null, null);
        }

        [TearDown]
        public void TearDown()
        {
            MainThreadDispatcher.Configure(_savedSettings);
            foreach (var pair in _saved)
                Field(pair.Key).SetValue(null, pair.Value);
        }

        // User and finalization work follow the setting, in every lifecycle state (#967).
        [Test]
        public void UserWork_RunsInline_OnlyOnTheMainThreadWithTheSettingOn(
            [Values(Form.UserAction, Form.UserFunc, Form.Finalization)] Form form,
            [Values] bool onMainThread,
            [Values] bool inlineAllowed,
            [Values(
                MainThreadDispatcherLifecycleState.Initializing,
                MainThreadDispatcherLifecycleState.Ready,
                MainThreadDispatcherLifecycleState.Disposing,
                MainThreadDispatcherLifecycleState.Reloading)] MainThreadDispatcherLifecycleState state)
        {
            AssertOutcome(form, onMainThread, inlineAllowed, state, runsInline: onMainThread && inlineAllowed);
        }

        // Control work ignores the setting.
        [Test]
        public void ControlWork_RunsInline_OnTheMainThreadWhateverTheSetting(
            [Values] bool onMainThread,
            [Values] bool inlineAllowed,
            [Values(
                MainThreadDispatcherLifecycleState.Initializing,
                MainThreadDispatcherLifecycleState.Ready,
                MainThreadDispatcherLifecycleState.Disposing,
                MainThreadDispatcherLifecycleState.Reloading)] MainThreadDispatcherLifecycleState state)
        {
            AssertOutcome(Form.Control, onMainThread, inlineAllowed, state, runsInline: onMainThread);
        }

        // In-order work ignores the setting too: it runs inline only where nothing queued can run before it.
        [Test]
        public void InOrderWork_RunsInline_OnTheMainThreadOfADispatcherThatIsNotReady(
            [Values(Form.InOrder, Form.LifecycleInOrder)] Form form,
            [Values] bool inlineAllowed,
            [Values(
                MainThreadDispatcherLifecycleState.Initializing,
                MainThreadDispatcherLifecycleState.Disposing,
                MainThreadDispatcherLifecycleState.Reloading)] MainThreadDispatcherLifecycleState state)
        {
            AssertOutcome(form, onMainThread: true, inlineAllowed, state, runsInline: true);
        }

        [Test]
        public void InOrderWork_FromAWorker_NeverRunsInline(
            [Values(Form.InOrder, Form.LifecycleInOrder)] Form form,
            [Values(
                MainThreadDispatcherLifecycleState.Initializing,
                MainThreadDispatcherLifecycleState.Ready,
                MainThreadDispatcherLifecycleState.Disposing,
                MainThreadDispatcherLifecycleState.Reloading)] MainThreadDispatcherLifecycleState state)
        {
            AssertOutcome(form, onMainThread: false, inlineAllowed: true, state, runsInline: false);
        }

        // Inline work that throws faults the task, also with a cancellation exception; it never throws at the caller.
        [Test]
        public void InlineWorkThatThrows_FaultsTheTask([Values] Form form, [Values] bool cancellation)
        {
            Arrange(onMainThread: true, inlineAllowed: true, InlineState(form));
            var failure = cancellation ? new OperationCanceledException() : (Exception)new FormatException();

            var task = Dispatch(form, () => throw failure);

            Assert.AreEqual(TaskStatus.Faulted, task.Status);
            Assert.AreSame(failure, task.Exception.InnerException);
        }

        [Test]
        public void MissingWork_ThrowsAtTheCaller_BeforeTheTokenIsRead([Values] Form form)
        {
            Arrange(onMainThread: true, inlineAllowed: true, InlineState(form));

            var thrown = Assert.Throws<ArgumentNullException>(
                () => Dispatch(form, null, new CancellationToken(canceled: true)));

            Assert.AreEqual(form == Form.UserFunc || form == Form.Finalization ? "func" : "action", thrown.ParamName);
        }

        // The token is read before the dispatcher: the call neither runs the work nor reports the missing dispatcher.
        [Test]
        public void CanceledToken_CancelsTheTask_BeforeInitialization(
            [Values(Form.UserAction, Form.UserFunc, Form.InOrder, Form.Control, Form.Finalization)] Form form,
            [Values] bool onMainThread)
        {
            Arrange(onMainThread, inlineAllowed: true, MainThreadDispatcherLifecycleState.Uninitialized);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var ran = 0;

            var task = Dispatch(form, () => ran++, cts.Token);

            Assert.AreEqual(TaskStatus.Canceled, task.Status);
            var thrown = AssertAsync.ThrowsAsync<TaskCanceledException>(() => task);
            Assert.AreEqual(cts.Token, thrown.CancellationToken);
            Assert.AreEqual(0, ran);
            Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);
        }

        // Outside a Play session a worker cannot start the dispatcher, and the harness has no engine object for the
        // main thread to create. The failure comes before the inline condition, which reads the state it leaves.
        [Test]
        public void FailedInitialization_FaultsTheTask_WithoutRunningTheWork(
            [Values] Form form, [Values] bool onMainThread)
        {
            Arrange(onMainThread, inlineAllowed: true, MainThreadDispatcherLifecycleState.Uninitialized);
            Field("_instance").SetValue(null, null);
            var ran = 0;

            var task = Dispatch(form, () => ran++);

            Assert.AreEqual(TaskStatus.Faulted, task.Status);
            Assert.AreEqual(0, ran);
        }

        [Test]
        public void InlineDispatch_AllocatesOnlyTheResultTask([Values] Form form)
        {
            Arrange(onMainThread: true, inlineAllowed: true, InlineState(form));
            var result = new object();
            Action action = () => { };
            Func<object> func = () => result;

            var returnsValue = form == Form.UserFunc || form == Form.Finalization;
            var expected = returnsValue ? ThreadAllocations.PerRun(() => Task.FromResult(result)) : 0;

            Assert.AreEqual(expected, ThreadAllocations.PerRun(() => Dispatch(form, action, func)));
        }

        // What a queued dispatch allocated before the methods shared their preamble (.NET 8, 64-bit).
        [Test]
        public void QueuedDispatch_AllocatesNoMoreThanWithSeparatePreambles(
            [Values] Form form, [Values] bool cancelable)
        {
            Arrange(onMainThread: false, inlineAllowed: true, MainThreadDispatcherLifecycleState.Ready);
            using var cts = new CancellationTokenSource();
            var token = cancelable ? cts.Token : CancellationToken.None;
            Action action = () => { };
            Func<object> func = () => null;

            var bytes = ThreadAllocations.PerRun(() =>
            {
                Dispatch(form, action, func, token);
                _dispatcher.DrainQueueWithinFrameBudget();
            });

            TestContext.Out.WriteLine("queued " + form + " cancelable=" + cancelable + " bytes=" + bytes);
            Assert.LessOrEqual(bytes, form == Form.UserFunc || form == Form.Finalization ? 456 : 448);
        }

        private void AssertOutcome(
            Form form,
            bool onMainThread,
            bool inlineAllowed,
            MainThreadDispatcherLifecycleState state,
            bool runsInline)
        {
            Arrange(onMainThread, inlineAllowed, state);
            var ran = 0;

            var task = Dispatch(form, () => ran++);

            if (runsInline)
            {
                Assert.AreEqual(TaskStatus.RanToCompletion, task.Status);
                Assert.AreEqual(1, ran);
                return;
            }

            Assert.AreEqual(0, ran, "the work does not run inline");
            if (state == MainThreadDispatcherLifecycleState.Disposing ||
                state == MainThreadDispatcherLifecycleState.Reloading)
            {
                Assert.AreEqual(TaskStatus.Faulted, task.Status);
                Assert.IsInstanceOf<InvalidOperationException>(task.Exception.InnerException);
                return;
            }

            Assert.IsFalse(task.IsCompleted, "the work waits in the queue");
            _dispatcher.DrainQueueWithinFrameBudget();
            Assert.IsTrue(task.Wait(Bound));
            Assert.AreEqual(1, ran);
        }

        // In-order work of a ready dispatcher does not run inline.
        private static MainThreadDispatcherLifecycleState InlineState(Form form)
        {
            return form == Form.InOrder || form == Form.LifecycleInOrder
                ? MainThreadDispatcherLifecycleState.Reloading
                : MainThreadDispatcherLifecycleState.Ready;
        }

        private static void Arrange(bool onMainThread, bool inlineAllowed, MainThreadDispatcherLifecycleState state)
        {
            var settings = MainThreadDispatcher.GetSettings();
            settings.AllowInlineExecutionOnMainThread = inlineAllowed;
            settings.MaxWorkTimeMs = 60_000;
            MainThreadDispatcher.Configure(settings);

            Field("_state").SetValue(null, (int)state);
            Field("_mainThreadManagedId").SetValue(
                null, onMainThread ? Thread.CurrentThread.ManagedThreadId : int.MaxValue);
        }

        private static Task Dispatch(Form form, Action work, CancellationToken cancellationToken = default)
        {
            Func<object> func = null;
            if (work != null)
            {
                func = () =>
                {
                    work();
                    return null;
                };
            }

            return Dispatch(form, work, func, cancellationToken);
        }

        private static Task Dispatch(
            Form form, Action action, Func<object> func, CancellationToken cancellationToken = default)
        {
            switch (form)
            {
                case Form.UserAction:
                    return MainThreadDispatcher.ExecuteAsync(action, cancellationToken);
                case Form.UserFunc:
                    return MainThreadDispatcher.ExecuteAsync(func, cancellationToken);
                case Form.InOrder:
                    return MainThreadDispatcher.ExecuteInOrderAsync(action, cancellationToken);
                case Form.LifecycleInOrder:
                    return MainThreadDispatcher.ExecuteLifecycleInOrderAsync(action);
                case Form.Control:
                    return MainThreadDispatcher.ExecuteControlAsync(action, cancellationToken);
                case Form.Finalization:
                    return MainThreadDispatcher.ExecuteFinalizationAsync(func, null, cancellationToken);
                default:
                    throw new ArgumentOutOfRangeException(nameof(form));
            }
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
