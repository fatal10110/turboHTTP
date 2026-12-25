#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// TurboHTTP.Unity starts lazily (#965): startup records the main thread and how a worker reaches it, and the
    /// first use creates the rest. The engine-free harness only: the engine object the main thread would create is
    /// stood in for by an instance made without a constructor. The live start is covered in LazyStartupTests.
    /// </summary>
    [TestFixture]
    public sealed class DispatcherLazyStartTests
    {
        private const BindingFlags Statics = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        // RuntimeInitializeLoadType values; the harness selects only files that do not name the engine.
        private const int AfterSceneLoad = 0;
        private const int BeforeSceneLoad = 1;

        private static readonly string[] DispatcherFields =
        {
            "_instance", "_state", "_mainThreadManagedId", "_workerCreationContext", "_workerCreationRequest"
        };

        private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();
        private SynchronizationContext _savedContext;
        private FakeUnitySynchronizationContext _context;

        [SetUp]
        public void SetUp()
        {
            foreach (var name in DispatcherFields)
                Save(typeof(MainThreadDispatcher), name);
            Save(typeof(TextureDecodeScheduler), "s_shared");
            Save(typeof(UnityTempFileManager), "s_shared");
            _savedContext = SynchronizationContext.Current;

            foreach (var name in DispatcherFields)
                Field(typeof(MainThreadDispatcher), name).SetValue(null, name == "_state" ? (object)0 : null);
            Field(typeof(MainThreadDispatcher), "_mainThreadManagedId")
                .SetValue(null, Thread.CurrentThread.ManagedThreadId);
            OpenQueue();

            _context = new FakeUnitySynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(_context);
        }

        [TearDown]
        public void TearDown()
        {
            SynchronizationContext.SetSynchronizationContext(_savedContext);
            Queue().FailAll(new OperationCanceledException("test ended"));
            OpenQueue();
            foreach (var pair in _saved)
                pair.Key.SetValue(null, pair.Value);
            _saved.Clear();
        }

        [Test]
        public void Startup_CreatesNoDispatcher_AndPostsNothing()
        {
            MainThreadDispatcher.PrepareWorkerFirstUse();

            Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);
            Assert.IsNull(Field(typeof(MainThreadDispatcher), "_instance").GetValue(null));
            Assert.AreEqual(0, _context.Posted.Count);
        }

        [Test]
        public void FirstUseFromWorkers_PostsOneCreation_AndTheQueuedWorkRunsOnceCreated()
        {
            MainThreadDispatcher.PrepareWorkerFirstUse();

            var ran = 0;
            var tasks = new List<Task>();
            OnWorker(() =>
            {
                tasks.Add(MainThreadDispatcher.ExecuteAsync(() => { ran++; }));
                tasks.Add(MainThreadDispatcher.ExecuteAsync(() => ran++));
                tasks.Add(MainThreadDispatcher.ExecuteControlAsync(() => ran++));
                MainThreadDispatcher.Enqueue(() => ran++);
            });

            Assert.AreEqual(1, _context.Posted.Count, "one creation is requested, whatever the number of calls");
            Assert.IsTrue(tasks.All(task => !task.IsCompleted), "the work waits for the dispatcher");
            Assert.AreEqual(4, MainThreadDispatcher.GetMetrics().Queue.TotalQueueDepth);

            // A frame stops once its time budget is spent, on a cold start after an item or two, so drain several frames.
            var dispatcher = BecomeReady();
            for (var frame = 0; frame < 100 && ran < 4; frame++)
                dispatcher.DrainQueueWithinFrameBudget();

            Assert.AreEqual(4, ran);
            Assert.AreEqual(0, MainThreadDispatcher.GetMetrics().Queue.TotalQueueDepth);
            Assert.IsTrue(Task.WhenAll(tasks).Wait(TimeSpan.FromSeconds(10)));
        }

        [Test]
        public void ShutdownBeforeCreation_CancelsTheQueuedWork_AndTheLateCreationDoesNothing()
        {
            MainThreadDispatcher.PrepareWorkerFirstUse();
            Task queued = null;
            OnWorker(() => queued = MainThreadDispatcher.ExecuteAsync(() => { }));

            MainThreadDispatcher.BeginShutdown("test: quit", MainThreadDispatcherLifecycleState.Disposing);
            Assert.Throws<AggregateException>(() => queued.Wait(TimeSpan.FromSeconds(10)));
            Assert.IsTrue(queued.IsCanceled);

            // The next Play session without a domain reload: the old session's callback must create nothing.
            Field(typeof(MainThreadDispatcher), "_state").SetValue(null, 0);
            _context.RunPosted();

            Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);
        }

        [Test]
        public void WorkerUseOutsideAPlaySession_StillFaults()
        {
            Task task = null;
            OnWorker(() => task = MainThreadDispatcher.ExecuteAsync(() => { }));

            Assert.IsTrue(task.IsFaulted, task.Status.ToString());
            Assert.IsInstanceOf<InvalidOperationException>(task.Exception.GetBaseException());
            Assert.AreEqual(0, _context.Posted.Count);
        }

        [Test]
        public void ExecuteFromAWorker_IsRefused_WithoutRequestingTheDispatcher()
        {
            MainThreadDispatcher.PrepareWorkerFirstUse();
            OnWorker(() => Assert.Throws<InvalidOperationException>(() => MainThreadDispatcher.Execute(() => { })));

            Assert.AreEqual(0, _context.Posted.Count);
        }

        // The harness has no engine object to create, so the posted creation fails.
        [Test]
        public void FailedCreation_FaultsTheQueuedWork()
        {
            MainThreadDispatcher.PrepareWorkerFirstUse();
            Task queued = null;
            OnWorker(() => queued = MainThreadDispatcher.ExecuteAsync(() => { }));

            try
            {
                _context.RunPosted();
            }
            catch (Exception)
            {
                // Logging the failure is an engine call too.
            }

            Assert.Throws<AggregateException>(() => queued.Wait(TimeSpan.FromSeconds(10)));
            Assert.IsTrue(queued.IsFaulted, queued.Status.ToString());
            StringAssert.Contains("could not be created", queued.Exception.InnerException.Message);
            Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);
        }

        // These features dispatch first from a worker, whose way to the main thread a game may have replaced by then.
        [TestCase("texture")]
        [TestCase("sprite")]
        [TestCase("bridge")]
        public void FeatureStartedOnTheMainThread_CreatesTheDispatcherThere(string feature)
        {
            MainThreadDispatcher.PrepareWorkerFirstUse();
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());

            // The harness has no engine object to create: the attempt fails, and its stack shows where it was made.
            var failure = Start(feature);
            Assert.IsNotNull(failure, "the creation was attempted");
            StringAssert.Contains(
                nameof(MainThreadDispatcher.EnsureCreatedByMainThreadCaller), failure.GetBaseException().StackTrace);
            Assert.AreEqual(0, _context.Posted.Count);
        }

        // LazyStartupTests reports an unexpected creation through this seam (#1908), and checks there that it also
        // sees the creation itself, which needs the engine.
        [Test]
        public void CreationObserver_SeesTheWorkersRequestOnce_OnTheWorkersStack()
        {
            var seen = new List<string>();
            MainThreadDispatcher.CreationObserver = what => seen.Add(what + "\n" + Environment.StackTrace);
            try
            {
                MainThreadDispatcher.PrepareWorkerFirstUse();
                OnWorker(() =>
                {
                    MainThreadDispatcher.Enqueue(() => { });
                    MainThreadDispatcher.Enqueue(() => { });
                });

                Assert.AreEqual(1, seen.Count, "the one request is reported, not every use");
                StringAssert.StartsWith("requested by a worker thread", seen[0]);
                StringAssert.Contains(nameof(MainThreadDispatcher.Enqueue), seen[0]);
            }
            finally
            {
                MainThreadDispatcher.CreationObserver = null;
            }
        }

        [TestCase("texture")]
        [TestCase("sprite")]
        [TestCase("bridge")]
        public void FeatureStartedOnAWorkerOrOutsideAPlaySession_CreatesNothing(string feature)
        {
            Start(feature);
            Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState,
                "no Play session recorded a context");

            MainThreadDispatcher.PrepareWorkerFirstUse();
            OnWorker(() => Start(feature));
            Assert.AreEqual(MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState);
        }

        [Test]
        public void SessionReset_CreatesNoSingleton()
        {
            foreach (var type in new[] { typeof(TextureDecodeScheduler), typeof(UnityTempFileManager) })
            {
                Field(type, "s_shared").SetValue(null, null);
                type.GetMethod("ResetStaticState", Statics).Invoke(null, null);
                Assert.IsNull(Field(type, "s_shared").GetValue(null), type.Name);
            }

            Assert.AreSame(TextureDecodeScheduler.Shared, TextureDecodeScheduler.Shared);
            Assert.AreSame(UnityTempFileManager.Shared, UnityTempFileManager.Shared);
        }

        [Test]
        public void FirstDecodeFromAWorker_SubscribesToLowMemoryThroughTheMainThread()
        {
            MainThreadDispatcher.PrepareWorkerFirstUse();
            Field(typeof(TextureDecodeScheduler), "s_shared").SetValue(null, null);

            ScheduleDecodeFromAWorker();

            Assert.AreEqual(1, _context.Posted.Count, "the dispatcher is requested");
            Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth, "the subscription is queued");
        }

        [Test]
        public void LowMemorySubscription_IsRequestedAgain_AfterARefusedDispatch()
        {
            Field(typeof(TextureDecodeScheduler), "s_shared").SetValue(null, null);

            // No Play session yet: the dispatcher refuses the worker.
            ScheduleDecodeFromAWorker();
            Assert.AreEqual(0, MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth);

            MainThreadDispatcher.PrepareWorkerFirstUse();
            ScheduleDecodeFromAWorker();
            Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth);

            ScheduleDecodeFromAWorker();
            Assert.AreEqual(1, MainThreadDispatcher.GetMetrics().Queue.ControlQueueDepth, "requested once");
        }

        // A new startup hook that runs in every player has to be added here on purpose.
        [Test]
        public void SceneLoadHooks_AreOnlyTheOnesThatCreateNothing()
        {
            var hooks = typeof(MainThreadDispatcher).Assembly.GetTypes()
                .SelectMany(type => type.GetMethods(Statics | BindingFlags.DeclaredOnly))
                .Where(method => LoadType(method) == BeforeSceneLoad || LoadType(method) == AfterSceneLoad)
                .Select(method => method.DeclaringType.Name + "." + method.Name)
                .ToArray();

            CollectionAssert.AreEquivalent(
                new[]
                {
                    "MainThreadDispatcher.BootstrapBeforeSceneLoad",
                    "MainThreadDispatcher.RecheckAfterSceneLoad",
                    "UnityExtensions.CacheDataPaths",
                    "UnityTempFileManager.CacheRootPath"
                },
                hooks);
        }

        // Returns the failure of the start, or null when it is still running or succeeded.
        private static Exception Start(string feature)
        {
            try
            {
                if (feature == "bridge")
                {
                    _ = new UnityWebSocketBridge(DispatchProxy.Create<IWebSocketClient, NoOpClient>());
                    return null;
                }

                using var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport() });
                Task load = feature == "sprite"
                    ? client.GetSpriteAsync("https://example.test/a.png")
                    : (Task)client.GetTextureAsync("https://example.test/a.png");
                return load.Exception;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        // The decode itself is canceled at once: only the scheduling matters here.
        private static void ScheduleDecodeFromAWorker()
        {
            Task decode = null;
            OnWorker(() => decode = TextureDecodeScheduler.Shared.ScheduleAsync(
                _ => throw new OperationCanceledException(), CancellationToken.None));
            Assert.Throws<AggregateException>(() => decode.Wait(TimeSpan.FromSeconds(10)));
        }

        private static int LoadType(MethodInfo method)
        {
            IList<CustomAttributeData> attributes;
            try
            {
                attributes = method.GetCustomAttributesData();
            }
            catch (FileNotFoundException)
            {
                // An editor hook: its attribute is in an editor assembly that the harness does not load.
                return -1;
            }

            foreach (var attribute in attributes)
            {
                if (attribute.AttributeType.Name == "RuntimeInitializeOnLoadMethodAttribute")
                {
                    return attribute.ConstructorArguments.Count == 0
                        ? AfterSceneLoad
                        : (int)attribute.ConstructorArguments[0].Value;
                }
            }

            return -1;
        }

        private static MainThreadDispatcher BecomeReady()
        {
            var dispatcher = (MainThreadDispatcher)RuntimeHelpers.GetUninitializedObject(typeof(MainThreadDispatcher));
            Field(typeof(MainThreadDispatcher), "_instance").SetValue(null, dispatcher);
            Field(typeof(MainThreadDispatcher), "_state")
                .SetValue(null, (int)MainThreadDispatcherLifecycleState.Ready);
            return dispatcher;
        }

        private static void OnWorker(Action action)
        {
            Exception failure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }) { IsBackground = true };
            worker.Start();
            worker.Join();
            Assert.IsNull(failure, failure?.ToString());
        }

        private static MainThreadWorkQueue Queue()
        {
            return (MainThreadWorkQueue)Field(typeof(MainThreadDispatcher), "WorkQueue").GetValue(null);
        }

        private static void OpenQueue()
        {
            Queue().Reset();
        }

        private void Save(Type type, string name)
        {
            var field = Field(type, name);
            _saved[field] = field.GetValue(null);
        }

        private static FieldInfo Field(Type type, string name)
        {
            var field = type.GetField(name, Statics);
            Assert.IsNotNull(field, type.Name + "." + name);
            return field;
        }

        public class NoOpClient : DispatchProxy
        {
            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                return null;
            }
        }

        // The dispatcher recognizes Unity's context by its type name.
        private sealed class FakeUnitySynchronizationContext : SynchronizationContext
        {
            public readonly List<(SendOrPostCallback Callback, object State)> Posted =
                new List<(SendOrPostCallback, object)>();

            public override void Post(SendOrPostCallback d, object state)
            {
                lock (Posted)
                    Posted.Add((d, state));
            }

            public void RunPosted()
            {
                foreach (var (callback, state) in Posted.ToArray())
                    callback(state);
            }
        }
    }
}
#endif
