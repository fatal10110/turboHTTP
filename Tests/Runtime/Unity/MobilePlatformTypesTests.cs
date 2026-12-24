using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// A player holds the bridge types of its own mobile platform only (#982): an Android player no iOS type, an
    /// iOS player no Android type, any other player neither. The Editor holds both, for the tests with fakes.
    /// </summary>
    /// <remarks>
    /// Runs in the Editor and in test players, and without Unity on the release player assemblies
    /// (<c>Tools~/unit-tests/Shipped</c>), so the file has no engine references. The types are looked up by name:
    /// naming them in code would not compile where they are absent.
    /// </remarks>
    [TestFixture]
    public class MobilePlatformTypesTests
    {
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly string[] AndroidTypes =
        {
            "TurboHTTP.Unity.Mobile.Android.IAndroidBackgroundExpirySignal",
            "TurboHTTP.Unity.Mobile.Android.AndroidAppPauseSource",
            "TurboHTTP.Unity.Mobile.Android.AndroidPauseExpirySignal",
            "TurboHTTP.Unity.Mobile.Android.IAndroidBackgroundPlugin",
            "TurboHTTP.Unity.Mobile.Android.AndroidBackgroundPluginOnJniThread",
            "TurboHTTP.Unity.Mobile.Android.AndroidBackgroundPluginJni",
            "TurboHTTP.Unity.Mobile.Android.AndroidBackgroundWorkBridge",
            "TurboHTTP.Unity.Mobile.Android.AndroidBackgroundWorkConfig",
            "TurboHTTP.Unity.Mobile.Android.AndroidCleartextTrafficPolicy",
            "TurboHTTP.Unity.Mobile.Android.IAndroidJniAttachment",
            "TurboHTTP.Unity.Mobile.Android.AndroidJniThread",
            "TurboHTTP.Unity.Mobile.Android.UnityAndroidJni",
        };

        private static readonly string[] IosTypes =
        {
            "TurboHTTP.Unity.Mobile.iOS.IIosBackgroundTaskNative",
            "TurboHTTP.Unity.Mobile.iOS.IosBackgroundTaskBindings",
            "TurboHTTP.Unity.Mobile.iOS.IosBackgroundTaskBridge",
        };

        [TestCaseSource(nameof(AndroidTypes))]
        public void AndroidType_ExistsOnlyForAndroidAndTheEditor(string name)
        {
            var type = typeof(IBackgroundExecutionBridge).Assembly.GetType(name);
#if UNITY_EDITOR
            Assert.IsNotNull(type, name);
#elif UNITY_ANDROID
            Assert.Pass("a stripped Android player keeps only the types it uses");
#else
            Assert.IsNull(type, name + " must not be compiled for this platform");
#endif
        }

        [TestCaseSource(nameof(IosTypes))]
        public void IosType_ExistsOnlyForIosAndTheEditor(string name)
        {
            var type = typeof(IBackgroundExecutionBridge).Assembly.GetType(name);
#if UNITY_EDITOR
            Assert.IsNotNull(type, name);
#elif UNITY_IOS
            Assert.Pass("a stripped iOS player keeps only the types it uses");
#else
            Assert.IsNull(type, name + " must not be compiled for this platform");
#endif
        }

        [Test]
        public void BootstrapPolicyHook_ExistsOnlyForAndroidAndTheEditor()
        {
            var hook = typeof(TurboHttpBootstrap).GetMethod("RegisterPlatformPolicies", AnyStatic);
#if UNITY_ANDROID || UNITY_EDITOR
            Assert.IsNotNull(hook, "the bootstrap installs the Android cleartext policy (#875)");
#else
            Assert.IsNull(hook, "the bootstrap has no Android startup hook on this platform");
#endif
        }
    }
}
