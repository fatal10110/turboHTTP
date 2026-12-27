#if UNITY_ANDROID || UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity.Mobile;
using TurboHTTP.Unity.Mobile.Android;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// A request with Android background networking on makes no blocking hand-off to the JNI thread
    /// once the plugin is initialized (#983). The fake JNI counts hand-offs: each one opens exactly one
    /// local-reference frame. No Java VM here; the device check stays open in #983.
    /// </summary>
    [TestFixture]
    public class AndroidRequestJniHandOffTests
    {
        private static readonly TimeSpan JoinBound = TimeSpan.FromSeconds(30);

        [Test]
        public void Requests_AfterInitialization_MakeNoJniHandOff()
        {
            var jni = new CountingJni();
            using var jniThread = new AndroidJniThread(jni, () => false);
            var signal = new FakeExpirySignal();
            var bridge = NewBridge(new FakePlugin(), jniThread, signal);
            Assert.AreEqual(1, jni.HandOffs, "creating the bridge initializes the plugin");

            for (int i = 0; i < 3; i++)
                Release(Acquire(bridge));

            Assert.AreEqual(1, jni.HandOffs, "a request must not hand off to the JNI thread");
            Assert.AreEqual(0, signal.Listeners, "every scope was released");
        }

        [Test]
        public void ConcurrentRequests_AfterInitialization_MakeNoJniHandOff_AndKeepTheScopeCount()
        {
            const int requests = 32;
            var jni = new CountingJni();
            using var jniThread = new AndroidJniThread(jni, () => false);
            var signal = new FakeExpirySignal();
            var bridge = NewBridge(new FakePlugin(), jniThread, signal);
            var scopes = new IBackgroundExecutionScope[requests];

            RunConcurrently(requests, i => scopes[i] = Acquire(bridge));
            Assert.AreEqual(1, signal.Listeners, "one handler for all live scopes");

            signal.SetExpired(true);
            foreach (var scope in scopes)
                Assert.IsTrue(scope.ExpirationToken.IsCancellationRequested, "every live scope expires");

            RunConcurrently(requests - 1, i => Release(scopes[i]));
            Assert.AreEqual(1, signal.Listeners, "the last live scope keeps the handler attached");
            Release(scopes[requests - 1]);
            Assert.AreEqual(0, signal.Listeners);

            Assert.AreEqual(1, jni.HandOffs, "neither acquire, expiry nor release hands off to the JNI thread");
        }

        [Test]
        public void FailedInitialization_IsRetriedByTheNextRequest_AndCachedOnceItSucceeds()
        {
            var jni = new CountingJni();
            using var jniThread = new AndroidJniThread(jni, () => false);
            var plugin = new FakePlugin { Initialized = false };
            var bridge = NewBridge(plugin, jniThread, new FakeExpirySignal());

            Assert.IsNull(Acquire(bridge), "no scope while the plugin is unavailable");
            Assert.AreEqual(2, jni.HandOffs, "a failure is not cached");

            plugin.Initialized = true;
            Release(Acquire(bridge));
            Assert.AreEqual(3, jni.HandOffs, "the first request that can initialize does");

            Release(Acquire(bridge));
            Assert.AreEqual(3, jni.HandOffs, "later requests do not");
        }

        [Test]
        public void DeferredWork_StillRunsOnTheJniThread()
        {
            var jni = new CountingJni();
            using var jniThread = new AndroidJniThread(jni, () => false);
            var plugin = new FakePlugin();
            var bridge = NewBridge(plugin, jniThread, new FakeExpirySignal());

            Assert.IsTrue(bridge.TryEnqueueDeferredWork("key"));
            Assert.IsTrue(bridge.TryMarkReplayComplete("key"));

            CollectionAssert.AreEqual(new[] { "init", "enqueue:key", "cancel:key" }, plugin.Calls);
            Assert.AreEqual(3, jni.HandOffs, "one hand-off per WorkManager call, none for the initialization check");
        }

        private static AndroidBackgroundWorkBridge NewBridge(
            IAndroidBackgroundPlugin plugin,
            AndroidJniThread jniThread,
            IAndroidBackgroundExpirySignal signal)
        {
            return new AndroidBackgroundWorkBridge(
                new AndroidBackgroundWorkConfig(),
                new AndroidBackgroundPluginOnJniThread(plugin, jniThread),
                signal);
        }

        private static IBackgroundExecutionScope Acquire(AndroidBackgroundWorkBridge bridge)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/hand-off"));
            var pending = bridge.AcquireAsync(new RequestContext(request), CancellationToken.None);
            Assert.IsTrue(pending.IsCompleted);
            return pending.Result;
        }

        private static void Release(IBackgroundExecutionScope scope)
        {
            Assert.IsNotNull(scope);
            Assert.IsTrue(scope.DisposeAsync().IsCompleted);
        }

        /// <summary>Runs <paramref name="body"/> once per index on new threads released together.</summary>
        private static void RunConcurrently(int count, Action<int> body)
        {
            var errors = new List<Exception>();
            using var release = new ManualResetEventSlim(false);
            var threads = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                int index = i;
                threads[i] = new Thread(() =>
                {
                    try
                    {
                        release.Wait();
                        body(index);
                    }
                    catch (Exception e)
                    {
                        lock (errors)
                            errors.Add(e);
                    }
                })
                { IsBackground = true };
                threads[i].Start();
            }

            release.Set();
            foreach (var thread in threads)
                Assert.IsTrue(thread.Join(JoinBound), "a caller thread did not finish");

            lock (errors)
            {
                if (errors.Count > 0)
                    throw new AggregateException(errors);
            }
        }

        private sealed class CountingJni : IAndroidJniAttachment
        {
            private int _handOffs;

            /// <summary>Work items the JNI thread ran.</summary>
            public int HandOffs => Volatile.Read(ref _handOffs);

            public int AttachCurrentThread() => 0;

            public int DetachCurrentThread() => 0;

            public int PushLocalFrame(int capacity)
            {
                Interlocked.Increment(ref _handOffs);
                return 0;
            }

            public void PopLocalFrame()
            {
            }

            public void ExceptionClear()
            {
            }
        }

        // Calls run on the JNI thread, one at a time; each one completes before its caller goes on.
        private sealed class FakePlugin : IAndroidBackgroundPlugin
        {
            private volatile bool _initialized = true;

            public bool Initialized
            {
                get => _initialized;
                set => _initialized = value;
            }

            public List<string> Calls { get; } = new List<string>();

            public bool EnsureInitialized()
            {
                Calls.Add("init");
                return _initialized;
            }

            public bool EnqueueDeferredWork(string dedupeKey)
            {
                Calls.Add("enqueue:" + dedupeKey);
                return true;
            }

            public void CancelDeferredWork(string dedupeKey) => Calls.Add("cancel:" + dedupeKey);
        }

        private sealed class FakeExpirySignal : IAndroidBackgroundExpirySignal
        {
            private volatile bool _expired;
            private Action _expiryChanged;

            // The bridge attaches and detaches under its own lock.
            public int Listeners => _expiryChanged?.GetInvocationList().Length ?? 0;

            public bool IsExpired => _expired;

            public TimeSpan RemainingBudget => _expired ? TimeSpan.Zero : TimeSpan.FromSeconds(5);

            public event Action ExpiryChanged
            {
                add => _expiryChanged += value;
                remove => _expiryChanged -= value;
            }

            public void SetExpired(bool expired)
            {
                _expired = expired;
                _expiryChanged?.Invoke();
            }
        }
    }
}
#endif
