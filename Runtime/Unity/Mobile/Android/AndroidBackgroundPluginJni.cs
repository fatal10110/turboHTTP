#if UNITY_ANDROID || UNITY_EDITOR
namespace TurboHTTP.Unity.Mobile.Android
{
    /// <summary>
    /// Calls the bridge needs from <c>com.turbohttp.background.TurboHttpBackgroundPlugin</c>. Every
    /// method is synchronous: it returns once the plugin has handled the call. A request needs only
    /// <see cref="EnsureInitialized"/>, which makes no JNI call after its first success (#983).
    /// Implemented over JNI by <see cref="AndroidBackgroundPluginJni"/> (run through
    /// <see cref="AndroidBackgroundPluginOnJniThread"/>), and by fakes in tests.
    /// </summary>
    internal interface IAndroidBackgroundPlugin
    {
        /// <summary>
        /// Hands the application context to the plugin once; <see langword="false"/> while unavailable.
        /// The plugin's first initialization in a process cancels the tagged deferred work earlier
        /// processes left behind (#940).
        /// </summary>
        bool EnsureInitialized();

        bool EnqueueDeferredWork(string dedupeKey);

        void CancelDeferredWork(string dedupeKey);
    }

    /// <summary>
    /// Runs every call of an inner plugin on <see cref="AndroidJniThread"/>, so the bridge's
    /// thread-pool callers are never attached to the Java VM (#328). The Unity main thread runs the
    /// call inline.
    /// </summary>
    internal sealed class AndroidBackgroundPluginOnJniThread : IAndroidBackgroundPlugin
    {
        private readonly IAndroidBackgroundPlugin _inner;
        private readonly AndroidJniThread _jni;

        // 0 until the inner plugin reported success, then 1 for good; accessed with Volatile.
        private int _initialized;

        internal AndroidBackgroundPluginOnJniThread(IAndroidBackgroundPlugin inner, AndroidJniThread jni)
        {
            _inner = inner ?? throw new System.ArgumentNullException(nameof(inner));
            _jni = jni ?? throw new System.ArgumentNullException(nameof(jni));
        }

        /// <summary>
        /// Checked before the hand-off, so only calls made before the first success reach the JNI
        /// thread (#983). A failure is not cached. Callers that race the first success may each hand
        /// off once; the inner plugin initializes once.
        /// </summary>
        public bool EnsureInitialized()
        {
            if (System.Threading.Volatile.Read(ref _initialized) != 0)
                return true;

            if (!_jni.Invoke(_inner.EnsureInitialized))
                return false;

            System.Threading.Volatile.Write(ref _initialized, 1);
            return true;
        }

        public bool EnqueueDeferredWork(string dedupeKey) =>
            _jni.Invoke(() => _inner.EnqueueDeferredWork(dedupeKey));

        public void CancelDeferredWork(string dedupeKey) => _jni.Invoke(() =>
        {
            _inner.CancelDeferredWork(dedupeKey);
            return true;
        });
    }

    /// <summary>
    /// JNI implementation, compiled only into Android players built with <c>TURBOHTTP_BACKGROUND_NETWORKING</c>
    /// (the same defines the Editor plugin gate keys the .androidlib on, so the Java class is present; a
    /// missing class is logged once by <see cref="AndroidBackgroundWorkBridge"/>).
    /// It assumes an attached thread: <see cref="Create"/> wraps it in
    /// <see cref="AndroidBackgroundPluginOnJniThread"/>, and nothing calls it directly.
    /// </summary>
    internal sealed class AndroidBackgroundPluginJni
#if UNITY_ANDROID && !UNITY_EDITOR && TURBOHTTP_BACKGROUND_NETWORKING
        : IAndroidBackgroundPlugin
#endif
    {
        /// <summary>The JNI plugin in opted-in Android players; otherwise <see langword="null"/>.</summary>
        internal static IAndroidBackgroundPlugin Create(string className)
        {
#if UNITY_ANDROID && !UNITY_EDITOR && TURBOHTTP_BACKGROUND_NETWORKING
            return string.IsNullOrEmpty(className)
                ? null
                : new AndroidBackgroundPluginOnJniThread(new AndroidBackgroundPluginJni(className), AndroidJniThread.Shared);
#else
            return null;
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR && TURBOHTTP_BACKGROUND_NETWORKING
        private readonly string _className;
        private readonly object _initLock = new object();
        private int _initialized;

        private AndroidBackgroundPluginJni(string className)
        {
            _className = className;
        }

        public bool EnsureInitialized()
        {
            if (System.Threading.Volatile.Read(ref _initialized) != 0)
                return true;

            lock (_initLock)
            {
                if (_initialized != 0)
                    return true;

                using var plugin = new UnityEngine.AndroidJavaClass(_className);
                using var unityPlayer = new UnityEngine.AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<UnityEngine.AndroidJavaObject>("currentActivity");
                if (activity == null || !plugin.CallStatic<bool>("initialize", activity))
                    return false;

                System.Threading.Volatile.Write(ref _initialized, 1);
                return true;
            }
        }

        public bool EnqueueDeferredWork(string dedupeKey)
        {
            using var plugin = new UnityEngine.AndroidJavaClass(_className);
            return plugin.CallStatic<bool>("enqueueDeferredWork", dedupeKey);
        }

        public void CancelDeferredWork(string dedupeKey)
        {
            // Initializes instead of skipping the cancel in a process that has not called the plugin yet (#940).
            if (!EnsureInitialized())
                return;

            using var plugin = new UnityEngine.AndroidJavaClass(_className);
            plugin.CallStatic<bool>("cancelDeferredWork", dedupeKey);
        }
#endif
    }
}
#endif
