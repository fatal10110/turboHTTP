#if UNITY_ANDROID || UNITY_EDITOR
using System;

namespace TurboHTTP.Unity.Mobile.Android
{
    /// <summary>
    /// Options of <see cref="AndroidBackgroundWorkBridge"/>, which copies them when it is created.
    /// </summary>
    public sealed class AndroidBackgroundWorkConfig
    {
        /// <summary>
        /// Fully qualified name of the Java plugin class. Change it only for a plugin with the same static methods;
        /// defaults to the bundled one.
        /// </summary>
        public string PluginClassName { get; set; } = "com.turbohttp.background.TurboHttpBackgroundPlugin";

        /// <summary>
        /// Grace period in milliseconds passed to the plugin with each request's in-process guard. Default 2000. The
        /// bundled plugin only records it: it ends no guard and extends no background time.
        /// <see cref="BackgroundBudgetMilliseconds"/> sets when a paused app's requests expire.
        /// </summary>
        public int GuardGraceMilliseconds { get; set; } = 2000;

        /// <summary>
        /// Registers a WorkManager job for each request put into the replay queue. Default <see langword="true"/>.
        /// The job does not send the request: the replay queue lives in this process and the app drains it.
        /// </summary>
        public bool EnableDeferredWork { get; set; } = true;

        /// <summary>
        /// Maximum number of deferred jobs registered at the same time; further ones are not registered. Default 256.
        /// The replay queue itself is bounded by <see cref="BackgroundNetworkingPolicy.MaxQueuedRequests"/>.
        /// </summary>
        public int MaxQueuedRequests { get; set; } = 256;

        /// <summary>
        /// How long, in milliseconds, requests may keep running after the app is paused before their
        /// background scopes expire (default 5000). On expiry
        /// <see cref="BackgroundNetworkingInterceptor"/> cancels the in-flight requests, queues the
        /// replayable ones and hands them to WorkManager; the others fail as they would in the
        /// foreground. Zero or less expires the scopes as soon as the app pauses. Android has no
        /// <c>backgroundTimeRemaining</c>, so this is an app-chosen budget: keep it short enough to run
        /// before the OS freezes or kills the paused process.
        /// </summary>
        public int BackgroundBudgetMilliseconds { get; set; } = 5000;

        /// <summary>Returns an independent copy of this configuration.</summary>
        public AndroidBackgroundWorkConfig Clone()
        {
            return new AndroidBackgroundWorkConfig
            {
                PluginClassName = PluginClassName,
                GuardGraceMilliseconds = GuardGraceMilliseconds,
                EnableDeferredWork = EnableDeferredWork,
                MaxQueuedRequests = MaxQueuedRequests,
                BackgroundBudgetMilliseconds = BackgroundBudgetMilliseconds
            };
        }
    }
}
#endif
