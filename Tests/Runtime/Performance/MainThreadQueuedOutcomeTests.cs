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
    /// How a queued dispatch ends, the same for an <see cref="Action"/> and a <see cref="Func{TResult}"/> (#1851):
    /// result, exception, cancellation, refusal, eviction, shedding and shutdown. The engine-free harness only: the
    /// dispatcher object is created without running a constructor, and the test thread is not the recorded main
    /// thread, so every call is queued. The live dispatcher is covered in MainThreadDispatcherQueuedFormsTests.
    /// </summary>
    [TestFixture(Form.Action)]
    [TestFixture(Form.Func)]
    public sealed class MainThreadQueuedOutcomeTests
    {
        public enum Form
        {
            Action,
            Func
        }

        // Only bounds a failing run: the outcome under test is reached without waiting for time to pass.
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        private readonly Form _form;
        private readonly List<object> _released = new List<object>();
        private MainThreadDispatcherSettings _savedSettings;
        private object _savedInstance;
        private object _savedState;
        private object _savedMainThreadId;
        private MainThreadDispatcher _dispatcher;

        public MainThreadQueuedOutcomeTests(Form form)
        {
            _form = form;
        }

        [SetUp]
        public void SetUp()
        {
            _released.Clear();
            _savedSettings = MainThreadDispatcher.GetSettings();
            _savedInstance = Field("_instance").GetValue(null);
            _savedState = Field("_state").GetValue(null);
            _savedMainThreadId = Field("_mainThreadManagedId").GetValue(null);

            _dispatcher = (MainThreadDispatcher)RuntimeHelpers.GetUninitializedObject(typeof(MainThreadDispatcher));
            Field("_instance").SetValue(null, _dispatcher);
            Field("_state").SetValue(null, (int)MainThreadDispatcherLifecycleState.Ready);
            Field("_mainThreadManagedId").SetValue(null, int.MaxValue);
            Queue().Reset();
            Configure(capacity: 8, MainThreadBackpressurePolicy.Reject);
        }

        [TearDown]
        public void TearDown()
        {
            Queue().FailAll(new OperationCanceledException("test ended"));
            Queue().Reset();
            MainThreadDispatcher.Configure(_savedSettings);
            Field("_mainThreadManagedId").SetValue(null, _savedMainThreadId);
            Field("_state").SetValue(null, _savedState);
            Field("_instance").SetValue(null, _savedInstance);
        }

        [Test]
        public void Success_CompletesOnceTheWorkRan([Values] bool control)
        {
            using var cts = new CancellationTokenSource();
            var ran = 0;
            var task = Dispatch(() => ran++, cts.Token, control);
            Assert.IsFalse(task.IsCompleted, "the work is queued");

            Drain();
            AssertCompletes(task);

            Assert.AreEqual(TaskStatus.RanToCompletion, task.Status);
            Assert.AreEqual(1, ran);
            if (_form == Form.Func)
                Assert.AreSame(this, ((Task<object>)task).Result);
            Assert.IsEmpty(_released, "a delivered result is not released");
        }

        [Test]
        public void Exception_FaultsTheTaskWithIt([Values] bool control)
        {
            using var cts = new CancellationTokenSource();
            var failure = new InvalidOperationException("work failed");
            var task = Dispatch(() => throw failure, cts.Token, control);

            Drain();
            AssertFaulted(task, failure);
        }

        [Test]
        public void OperationCanceledException_CancelsTheTaskWithItsToken()
        {
            using var cts = new CancellationTokenSource();
            using var other = new CancellationTokenSource();
            other.Cancel();
            var task = Dispatch(() => throw new OperationCanceledException(other.Token), cts.Token);

            Drain();
            AssertCanceled(task, other.Token);
        }

        [Test]
        public void CancelWhileQueued_CancelsBeforeTheDrain_AndTheWorkNeverRuns([Values] bool control)
        {
            using var cts = new CancellationTokenSource();
            var ran = 0;
            var task = Dispatch(() => ran++, cts.Token, control);

            cts.Cancel();
            AssertCanceled(task, cts.Token);

            Drain();
            Assert.AreEqual(0, ran);
            Assert.IsEmpty(_released, "there is no result to release");
        }

        [Test]
        public void CancelWhileRunning_CancelsTheTask_AndReleasesTheResultOnce([Values] bool control)
        {
            using var cts = new CancellationTokenSource();
            var ran = 0;
            var task = Dispatch(() =>
            {
                ran++;
                cts.Cancel();
            }, cts.Token, control);

            Drain();
            AssertCanceled(task, cts.Token);
            Assert.AreEqual(1, ran);
            Assert.AreEqual(_form == Form.Func ? new object[] { this } : Array.Empty<object>(), _released);
        }

        [Test]
        public void CancelWhileRunning_ThenAnException_StaysCanceled()
        {
            using var cts = new CancellationTokenSource();
            var task = Dispatch(() =>
            {
                cts.Cancel();
                throw new InvalidOperationException("after the cancel");
            }, cts.Token);

            Drain();
            AssertCanceled(task, cts.Token);
            Assert.IsEmpty(_released, "there is no result to release");
        }

        [Test]
        public void Reject_FullQueue_FaultsTheNewWork()
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.Reject);
            using var cts = new CancellationTokenSource();
            var ran = new List<int>();
            var queued = Dispatch(() => ran.Add(1), cts.Token);
            var refused = Dispatch(() => ran.Add(2), cts.Token);

            AssertRejected(refused, MainThreadDispatchRejectionReason.QueueFull);

            Drain();
            AssertCompletes(queued);
            Assert.AreEqual(TaskStatus.RanToCompletion, queued.Status);
            Assert.AreEqual(new[] { 1 }, ran);
        }

        [Test]
        public void Reject_FullQueue_DoesNotApplyToTheControlLane()
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.Reject);
            using var cts = new CancellationTokenSource();
            var ran = new List<int>();
            var user = Dispatch(() => ran.Add(1), cts.Token);
            var control = Dispatch(() => ran.Add(2), cts.Token, control: true);

            Drain();
            AssertCompletes(Task.WhenAll(user, control));
            Assert.AreEqual(new[] { 2, 1 }, ran, "control work runs first");
        }

        [Test]
        public void DropOldest_FullQueue_FaultsTheOldestWork()
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.DropOldest);
            using var cts = new CancellationTokenSource();
            var ran = new List<int>();
            var oldest = Dispatch(() => ran.Add(1), cts.Token);
            var newest = Dispatch(() => ran.Add(2), cts.Token);

            AssertRejected(oldest, MainThreadDispatchRejectionReason.DroppedOldest);

            Drain();
            AssertCompletes(newest);
            Assert.AreEqual(TaskStatus.RanToCompletion, newest.Status);
            Assert.AreEqual(new[] { 2 }, ran);
        }

        [Test]
        public void Wait_CancelWhileWaiting_CancelsTheTask_AndTheWorkNeverRuns()
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.Wait);
            using var cts = new CancellationTokenSource();
            var ran = new List<int>();
            var queued = Dispatch(() => ran.Add(1), CancellationToken.None);
            var waiting = Dispatch(() => ran.Add(2), cts.Token);
            Assert.AreEqual(1, Queue().SnapshotMetrics().WaiterDepth);

            cts.Cancel();
            AssertCanceled(waiting, cts.Token);

            Drain();
            AssertCompletes(queued);
            Assert.AreEqual(new[] { 1 }, ran);
        }

        [Test]
        public void Wait_FreedSlot_RunsTheWaitingWorkInOrder()
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.Wait);
            var ran = new List<int>();
            var tasks = new List<Task>();
            for (var i = 0; i < 4; i++)
            {
                var item = i;
                tasks.Add(Dispatch(() => ran.Add(item), CancellationToken.None));
            }

            Drain();
            AssertCompletes(Task.WhenAll(tasks));
            Assert.AreEqual(new[] { 0, 1, 2, 3 }, ran);
        }

        [Test]
        public void Wait_TimedOut_FaultsTheWork()
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.Wait, TimeSpan.FromMilliseconds(1));
            var queued = Dispatch(() => { }, CancellationToken.None);

            AssertRejected(
                Dispatch(() => { }, CancellationToken.None), MainThreadDispatchRejectionReason.WaitTimedOut);
            Assert.IsFalse(queued.IsCompleted);
        }

        [Test]
        public void LowMemory_FaultsTheShedWork_ButNotControlWork()
        {
            using var cts = new CancellationTokenSource();
            var ran = new List<int>();
            var user = Dispatch(() => ran.Add(1), cts.Token);
            var control = Dispatch(() => ran.Add(2), cts.Token, control: true);

            // What the low-memory handler does, without its log line, which is an engine call.
            Queue().DropUserWork(
                new MainThreadDispatchRejectedException(MainThreadDispatchRejectionReason.LowMemory, "low memory"),
                maxDrop: 8);
            AssertRejected(user, MainThreadDispatchRejectionReason.LowMemory);

            Drain();
            AssertCompletes(control);
            Assert.AreEqual(new[] { 2 }, ran);
        }

        [Test]
        public void Shutdown_CancelsQueuedAndWaitingWork([Values] bool cancelable)
        {
            Configure(capacity: 1, MainThreadBackpressurePolicy.Wait);
            using var cts = new CancellationTokenSource();
            var token = cancelable ? cts.Token : CancellationToken.None;
            var ran = 0;
            var queued = Dispatch(() => ran++, token);
            var control = Dispatch(() => ran++, token, control: true);
            var waiting = Dispatch(() => ran++, token);

            MainThreadDispatcher.BeginShutdown("test: quit", MainThreadDispatcherLifecycleState.Disposing);

            // Nobody canceled the caller's token: queued work reports the shutdown's own (empty) token. Work the
            // queue never took reports the caller's.
            AssertCanceled(queued, CancellationToken.None);
            AssertCanceled(control, CancellationToken.None);
            AssertCanceled(waiting, token);

            Drain();
            Assert.AreEqual(0, ran);
        }

        // What a dispatcher that could not be created does to the work waiting for it.
        [Test]
        public void QueueFailure_FaultsTheQueuedWork([Values] bool control)
        {
            using var cts = new CancellationTokenSource();
            var failure = new InvalidOperationException("could not be created");
            var task = Dispatch(() => { }, cts.Token, control);

            Queue().FailAll(failure);
            AssertFaulted(task, failure);
        }

        // The control lane is ExecuteControlAsync for an Action and ExecuteFinalizationAsync for a Func.
        private Task Dispatch(Action work, CancellationToken cancellationToken, bool control = false)
        {
            if (_form == Form.Action)
            {
                return control
                    ? MainThreadDispatcher.ExecuteControlAsync(work, cancellationToken)
                    : MainThreadDispatcher.ExecuteAsync(work, cancellationToken);
            }

            Func<object> func = () =>
            {
                work();
                return this;
            };
            return control
                ? MainThreadDispatcher.ExecuteFinalizationAsync(func, _released.Add, cancellationToken)
                : MainThreadDispatcher.ExecuteAsync(func, _released.Add, cancellationToken);
        }

        private void Drain()
        {
            _dispatcher.DrainQueueWithinFrameBudget();
        }

        private static void Configure(
            int capacity,
            MainThreadBackpressurePolicy policy,
            TimeSpan? waitTimeout = null)
        {
            var settings = MainThreadDispatcher.GetSettings();
            settings.UserQueueCapacity = capacity;
            settings.BackpressurePolicy = policy;
            settings.WaitTimeout = waitTimeout ?? TimeSpan.FromMinutes(10);
            settings.MaxPendingWaiters = 8;
            settings.MaxItemsPerFrame = 100;
            settings.MaxWorkTimeMs = 60_000;
            MainThreadDispatcher.Configure(settings);
        }

        private static void AssertCompletes(Task task)
        {
            Assert.IsTrue(Task.WhenAny(task).Wait(Bound), "the task did not complete");
        }

        private static void AssertCanceled(Task task, CancellationToken token)
        {
            AssertCompletes(task);
            Assert.AreEqual(TaskStatus.Canceled, task.Status);
            var canceled = Assert.Catch<OperationCanceledException>(() => task.GetAwaiter().GetResult());
            Assert.AreEqual(token, canceled.CancellationToken);
        }

        private static void AssertFaulted(Task task, Exception expected)
        {
            AssertCompletes(task);
            Assert.AreEqual(TaskStatus.Faulted, task.Status);
            Assert.AreSame(expected, task.Exception.InnerException);
        }

        private static void AssertRejected(Task task, MainThreadDispatchRejectionReason reason)
        {
            AssertCompletes(task);
            Assert.AreEqual(TaskStatus.Faulted, task.Status);
            var rejected = task.Exception.InnerException as MainThreadDispatchRejectedException;
            Assert.IsNotNull(rejected, task.Exception.ToString());
            Assert.AreEqual(reason, rejected.Reason);
        }

        private static MainThreadWorkQueue Queue()
        {
            return (MainThreadWorkQueue)Field("WorkQueue").GetValue(null);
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
