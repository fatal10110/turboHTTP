using System;
using System.Collections;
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

        [UnityTest]
        public IEnumerator Startup_CreatesNothing_UntilAWorkerUsesTheDispatcher()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            yield return null;

            try
            {
                ReplayStartup(oldHost);
                oldHost = null;
                AssertNothingCreated("right after startup");

                for (var i = 0; i < 3; i++)
                    yield return null;
                AssertNothingCreated("some frames later");

                var ranOnMainThread = false;
                var work = Task.Run(() => MainThreadDispatcher.ExecuteAsync(
                    () => { ranOnMainThread = MainThreadDispatcher.IsMainThread(); }));
                for (var i = 0; i < FrameBound && !work.IsCompleted; i++)
                    yield return null;

                Assert.AreEqual(TaskStatus.RanToCompletion, work.Status, work.Exception?.ToString());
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

        [UnityTest]
        public IEnumerator Startup_WithAReplacedContext_CreatesTheDispatcher()
        {
            var oldHost = MainThreadDispatcher.Instance.gameObject;
            var original = SynchronizationContext.Current;
            try
            {
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                    ReplayStartup(oldHost);
                    oldHost = null;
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

            try
            {
                ReplayStartup(oldHost);
                oldHost = null;
                AssertNothingCreated("right after startup");

                Task load;
                Task work;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                    load = Start(feature, client, response);
                    Assert.AreEqual(
                        MainThreadDispatcherLifecycleState.Ready, MainThreadDispatcher.LifecycleState, feature);
                    work = Task.Run(() => MainThreadDispatcher.ExecuteAsync(() => { }));
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(original);
                }

                for (var i = 0; i < FrameBound && !work.IsCompleted; i++)
                    yield return null;
                Assert.AreEqual(TaskStatus.RanToCompletion, work.Status, "a worker's dispatch runs");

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

        // Shutdown, destroy, reset, bootstrap: Enter Play Mode without a domain reload.
        private static void ReplayStartup(GameObject oldHost)
        {
            MainThreadDispatcher.BeginShutdown(
                "lazy startup test: simulated Play Mode exit", MainThreadDispatcherLifecycleState.Reloading);
            UnityEngine.Object.DestroyImmediate(oldHost);
            MainThreadDispatcher.ResetStaticState();
            MainThreadDispatcher.BootstrapBeforeSceneLoad();
        }

        private static void AssertNothingCreated(string when)
        {
            Assert.AreEqual(
                MainThreadDispatcherLifecycleState.Uninitialized, MainThreadDispatcher.LifecycleState, when);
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
    }
}
