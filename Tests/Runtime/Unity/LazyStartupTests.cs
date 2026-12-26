using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity;
using TurboHTTP.Unity.WebSocket;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// A Play session that uses no TurboHTTP.Unity feature has no dispatcher object, no PlayerLoop system and no
    /// <c>Application.lowMemory</c> subscription; the first use brings them, also from a worker thread (#965). The
    /// startup is replayed through its hooks, because other tests have used the dispatcher before.
    /// </summary>
    public class LazyStartupTests
    {
        private const string HostName = "[TurboHTTP MainThreadDispatcher]";
        private const string HookTypeName = "PlayerLoopDispatchMarker";
        private const int FrameBound = 30;
        private const float PoolBoundSeconds = 30f;

        [UnityTest]
        public IEnumerator Startup_CreatesNothing_UntilAWorkerUsesTheDispatcher()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            yield return null;

            using var creations = new CreationLog();
            try
            {
                EndSession(oldHost);
                oldHost = null;
                yield return null;

                StartSession();
                AssertNothingCreated("right after startup", creations);

                for (var i = 0; i < 3; i++)
                    yield return null;
                AssertNothingCreated("some frames later", creations);

                var ranOnMainThread = false;
                Task work = null;
                var handOver = Task.Run(() =>
                {
                    work = MainThreadDispatcher.ExecuteAsync(
                        () => { ranOnMainThread = MainThreadDispatcher.IsMainThread(); });
                });
                var poolBound = Time.realtimeSinceStartup + PoolBoundSeconds;
                while (!handOver.IsCompleted && Time.realtimeSinceStartup < poolBound)
                    yield return null;
                Assert.AreEqual(TaskStatus.RanToCompletion, handOver.Status, "the pool ran the worker");

                for (var i = 0; i < FrameBound && !work.IsCompleted; i++)
                    yield return null;

                Assert.AreEqual(TaskStatus.RanToCompletion, work.Status, Describe(work, creations));
                Assert.AreEqual(2, creations.Count, "the worker's request, then the creation:" + creations);
                Assert.IsTrue(ranOnMainThread, "the worker's work ran on the main thread");
                Assert.AreEqual(MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState);
                Assert.IsNotNull(GameObject.Find(HostName));
                Assert.IsTrue(ContainsHook(PlayerLoop.GetCurrentPlayerLoop()));
                Assert.AreEqual(1, DispatcherLowMemoryHandlers());
            }
            finally
            {
                RestoreLiveDispatcher(oldHost);
            }
        }

        /// <summary>
        /// Why the other tests replay the startup over two frames (#1908): PlayerLoop.SetPlayerLoop takes effect from
        /// the next full iteration (Unity documentation), so a hook removed inside a frame still runs in that frame.
        /// In a replay within one frame it finds the reset state and recovers from it as from a destroyed dispatcher
        /// (#1356). The real reset is a SubsystemRegistration hook, not code inside a frame. A failure here means that
        /// something else created the dispatcher in #1908; the message lists what did.
        /// </summary>
        [UnityTest]
        public IEnumerator StartupReplayedWithinOneFrame_IsUndoneByTheRemovedHook()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            yield return null;

            using var creations = new CreationLog();
            try
            {
                EndSession(oldHost);
                oldHost = null;
                StartSession();
                AssertNothingCreated("right after startup", creations);

                yield return null;
                Assert.AreEqual(
                    MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState,
                    "the removed hook ran in the frame that removed it");
                Assert.AreEqual(1, creations.Count, creations.ToString());
                AssertCreator("PlayerLoopDispatch", creations.Stacks, "the hook created the dispatcher" + creations);
            }
            finally
            {
                RestoreLiveDispatcher(oldHost);
            }
        }

        [UnityTest]
        public IEnumerator Startup_WithAReplacedContext_CreatesTheDispatcher()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            var original = SynchronizationContext.Current;
            try
            {
                EndSession(oldHost);
                oldHost = null;
                yield return null;

                try
                {
                    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                    StartSession();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(original);
                }

                Assert.AreEqual(MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState,
                    "a worker could not reach the main thread, so startup creates the dispatcher");
                yield return null;
            }
            finally
            {
                RestoreLiveDispatcher(oldHost);
            }
        }

        [UnityTest]
        public IEnumerator FeatureStartedOnTheMainThread_CreatesTheDispatcher_WithAContextReplacedLater(
            [Values("texture", "sprite", "audio", "clip", "bridge")] string feature)
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            var original = SynchronizationContext.Current;
            using var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport() });
            using var response = new UHttpResponse(
                HttpStatusCode.OK,
                new HttpHeaders(),
                new byte[64],
                TimeSpan.Zero,
                new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/clip.wav")));
            yield return null;

            using var creations = new CreationLog();
            try
            {
                EndSession(oldHost);
                oldHost = null;
                yield return null;

                StartSession();
                AssertNothingCreated("right after startup", creations);

                Task load;
                Task work = null;
                Task handOver;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                    load = Start(feature, client, response);
                    Assert.AreEqual(
                        MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState, feature);
                    handOver = Task.Run(() => { work = MainThreadDispatcher.ExecuteAsync(() => { }); });
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(original);
                }

                // How soon the pool runs the worker is not counted in frames, which can be very short in a player
                // without graphics; how soon the dispatcher runs the queued work is (#1908).
                var poolBound = Time.realtimeSinceStartup + PoolBoundSeconds;
                while (!handOver.IsCompleted && Time.realtimeSinceStartup < poolBound)
                    yield return null;
                Assert.AreEqual(TaskStatus.RanToCompletion, handOver.Status, "the pool ran the worker");

                for (var i = 0; i < FrameBound && !work.IsCompleted; i++)
                    yield return null;
                Assert.AreEqual(TaskStatus.RanToCompletion, work.Status,
                    "a worker's dispatch runs: " + Describe(work, creations));

                // The empty or invalid body fails the load; it must end either way.
                var bound = Time.realtimeSinceStartup + 30f;
                while (!load.IsCompleted && Time.realtimeSinceStartup < bound)
                    yield return null;
                Assert.IsTrue(load.IsCompleted, feature + " load ended");
                _ = load.Exception;
            }
            finally
            {
                RestoreLiveDispatcher(oldHost);
            }
        }

        [Test]
        public void CreatorCheck_IsSkipped_OnlyWithoutAStackTrace()
        {
            Assert.DoesNotThrow(() => AssertCreator("PlayerLoopDispatch", string.Empty, "no stack"));
            Assert.DoesNotThrow(() => AssertCreator("PlayerLoopDispatch", "at X.PlayerLoopDispatch ()", "named"));
            Assert.Throws<AssertionException>(() => AssertCreator("PlayerLoopDispatch", "at X.Update ()", "other"));
        }

        // Android IL2CPP gives an empty Environment.StackTrace (#1940): there the creator cannot be named, and only
        // this check is skipped.
        private static void AssertCreator(string method, string stacks, string message)
        {
            if (!string.IsNullOrWhiteSpace(stacks))
                StringAssert.Contains(method, stacks, message);
        }

        private static Task Start(string feature, UHttpClient client, UHttpResponse response)
        {
            switch (feature)
            {
                case "texture":
                    return client.GetTextureAsync("https://example.test/a.png");
                case "sprite":
                    return client.GetSpriteAsync("https://example.test/a.png");
                case "audio":
                    return client.GetAudioClipAsync("https://example.test/a.wav", AudioClipType.WAV);
                case "clip":
                    return response.AsAudioClipAsync(AudioClipType.WAV);
                default:
                    new UnityWebSocketBridge(new ScriptedWebSocketClient()).Dispose();
                    return Task.CompletedTask;
            }
        }

        // EndSession, a frame, StartSession: Enter Play Mode without a domain reload. The reset takes the hook out
        // of the PlayerLoop, but the frame in progress may still run it, which must find a terminal state, as after
        // a real Play Mode exit: an uninitialized one it would recover from (#1908).
        private static void EndSession(GameObject oldHost)
        {
            const string reason = "lazy startup test: simulated Play Mode exit";
            MainThreadDispatcher.BeginShutdown(reason, MainThreadDispatcherLifecycleState.Reloading);
            UnityEngine.Object.DestroyImmediate(oldHost);
            MainThreadDispatcher.ResetStaticState();
            Assert.IsFalse(ContainsHook(PlayerLoop.GetCurrentPlayerLoop()), "the reset removes the PlayerLoop system");
            MainThreadDispatcher.BeginShutdown(reason, MainThreadDispatcherLifecycleState.Reloading);
        }

        private static void StartSession()
        {
            MainThreadDispatcher.ResetStaticState();
            MainThreadDispatcher.BootstrapBeforeSceneLoad();
        }

        private static string Describe(Task work, CreationLog creations)
        {
            return $"dispatcher {MainThreadDispatcher.LifecycleState}, " +
                   $"{MainThreadDispatcher.GetMetrics().Queue.TotalQueueDepth} queued, {work.Exception}{creations}";
        }

        private static void AssertNothingCreated(string when, CreationLog creations)
        {
            Assert.AreEqual(
                MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState,
                when + creations);
            Assert.IsNull(GameObject.Find(HostName), "dispatcher object " + when);
            Assert.IsFalse(ContainsHook(PlayerLoop.GetCurrentPlayerLoop()), "PlayerLoop system " + when);
            Assert.AreEqual(0, DispatcherLowMemoryHandlers(), "lowMemory subscription " + when);
        }

        private static int DispatcherLowMemoryHandlers()
        {
            // The compiler-generated field behind the static event.
            var field = typeof(Application).GetField("lowMemory", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Application.lowMemory is still a field-like event");
            var count = 0;
            foreach (var handler in ((Delegate)field.GetValue(null))?.GetInvocationList() ?? Array.Empty<Delegate>())
            {
                if (handler.Method.DeclaringType == typeof(MainThreadDispatcher))
                    count++;
            }

            return count;
        }

        private static void RestoreLiveDispatcher(GameObject oldHost)
        {
            if (MainThreadDispatcher.LifecycleState == MainThreadDispatcherLifecycleState.Ready && oldHost == null)
                return;

            MainThreadDispatcher.ResetStaticState();
            if (oldHost != null)
                UnityEngine.Object.DestroyImmediate(oldHost);
            _ = MainThreadDispatcher.Instance;
        }

        private static bool ContainsHook(PlayerLoopSystem system)
        {
            if (system.type != null && system.type.Name == HookTypeName)
                return true;

            foreach (var child in system.subSystemList ?? Array.Empty<PlayerLoopSystem>())
            {
                if (ContainsHook(child))
                    return true;
            }

            return false;
        }

        // Records who creates the dispatcher while it is open, for the failure message (#1908).
        private sealed class CreationLog : IDisposable
        {
            private readonly List<string> _entries = new List<string>();
            private readonly List<string> _stacks = new List<string>();

            public CreationLog()
            {
                MainThreadDispatcher.CreationObserver = Record;
            }

            public int Count
            {
                get
                {
                    lock (_entries)
                        return _entries.Count;
                }
            }

            // The stack traces alone; empty where the platform provides none.
            public string Stacks
            {
                get
                {
                    lock (_entries)
                        return string.Join("\n", _stacks);
                }
            }

            public void Dispose()
            {
                MainThreadDispatcher.CreationObserver = null;
            }

            public override string ToString()
            {
                lock (_entries)
                {
                    return _entries.Count == 0
                        ? "\nno creation recorded"
                        : "\n" + string.Join("\n", _entries);
                }
            }

            // Runs on the thread that creates or requests the dispatcher.
            private void Record(string what)
            {
                var stack = Environment.StackTrace;
                var entry = "dispatcher " + what + ", thread " + Thread.CurrentThread.ManagedThreadId + ":\n" + stack;
                lock (_entries)
                {
                    _entries.Add(entry);
                    _stacks.Add(stack);
                }
            }
        }
    }
}
