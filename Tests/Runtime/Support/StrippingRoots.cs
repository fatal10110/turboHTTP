using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Transport;
using TurboHTTP.Unity.WebSocket;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.Scripting;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// Asserts that a startup hook or an assembly keeps its UnityLinker roots. The linker of Unity 6.7 removes
    /// <see cref="PreserveAttribute"/> and <see cref="AlwaysLinkAssemblyAttribute"/> themselves from an IL2CPP player
    /// (#1996), so there the attribute asserts do nothing and the tests assert what the hooks did at startup instead
    /// (<see cref="PlayerStartupState"/>).
    /// </summary>
    internal static class StrippingRoots
    {
        /// <summary>True where the linker removed the attributes, so only their effect can be checked.</summary>
        internal static bool AttributesAreRemoved =>
#if ENABLE_IL2CPP && !UNITY_EDITOR && UNITY_6000_7_OR_NEWER
            true;
#else
            false;
#endif

        internal static void AssertStartupHook(MethodInfo method, RuntimeInitializeLoadType loadType)
        {
            Assert.That(method, Is.Not.Null, "the startup hook");
            if (AttributesAreRemoved)
                return;

            var hook = method.GetCustomAttribute<RuntimeInitializeOnLoadMethodAttribute>();
            Assert.That(hook, Is.Not.Null, "[RuntimeInitializeOnLoadMethod] on " + method.Name);
            Assert.That(hook.loadType, Is.EqualTo(loadType), method.Name);
            AssertPreserved(method);
        }

        /// <summary>
        /// Explicit [Preserve]. RuntimeInitializeOnLoadMethodAttribute derives from PreserveAttribute, so this matches
        /// the exact type: GetCustomAttribute&lt;PreserveAttribute&gt;() would throw AmbiguousMatchException (#276).
        /// </summary>
        internal static void AssertPreserved(MemberInfo member)
        {
            Assert.That(member, Is.Not.Null);
            if (AttributesAreRemoved)
                return;

            Assert.That(member.GetCustomAttributes<PreserveAttribute>().Any(a => a.GetType() == typeof(PreserveAttribute)),
                Is.True, "explicit [Preserve] on " + member.Name);
        }

        /// <summary>UnityLinker skips an assembly nothing references unless it carries the attribute.</summary>
        internal static void AssertAlwaysLinked(Assembly assembly)
        {
            if (AttributesAreRemoved)
                return;

            Assert.That(assembly.GetCustomAttribute<AlwaysLinkAssemblyAttribute>(), Is.Not.Null,
                "[assembly: AlwaysLinkAssembly] on " + assembly.GetName().Name);
        }
    }

    /// <summary>
    /// What TurboHTTP's startup hooks had set up in a player before the first test ran. Tests reset the registrations
    /// and call the hooks themselves, so this cannot be read later. The probe's Start runs in the first frame, after
    /// every startup hook; the Test Framework waits two frames before its first test.
    /// </summary>
    internal static class PlayerStartupState
    {
        internal static bool Captured { get; private set; }
        internal static bool HttpTransport { get; private set; }
        internal static bool WebSocketTransport { get; private set; }
        internal static bool JsonBridge { get; private set; }
        internal static bool JsonUtilityDefault { get; private set; }
        internal static bool WebSocketResumeListenerInstalled { get; private set; }

        /// <summary>Asserts <paramref name="done"/>, a value of this class, in a player that removed the attributes.</summary>
        internal static void AssertDoneAtStartup(bool done, string what)
        {
            if (!StrippingRoots.AttributesAreRemoved)
                return;

            Assert.That(Captured, Is.True, "the startup probe of the test assembly did not run");
            Assert.That(done, Is.True, what + " before the first test");
        }

#if !UNITY_EDITOR
        [Preserve]
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void InstallProbe()
        {
            if (!StrippingRoots.AttributesAreRemoved)
                return;

            var go = new GameObject("[TurboHTTP startup probe]");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Probe>();
        }
#endif

        private static void Capture()
        {
            HttpTransport = Creates(() => HttpTransportFactory.CreateWithBackend(TlsBackend.Auto));
            WebSocketTransport = Creates(() => WebSocketTransportFactory.Create());
            JsonBridge = ProjectJsonBridge.IsRegistered;
            JsonUtilityDefault = JsonSerializer.Default is JsonUtilitySerializer;
            WebSocketResumeListenerInstalled = WebSocketResumeListener.Instance != null;
            Captured = true;
        }

        private static bool Creates(Func<IDisposable> create)
        {
            try
            {
                create().Dispose();
                return true;
            }
            catch (InvalidOperationException)
            {
                return false; // nothing registered
            }
        }

        [Preserve]
        private sealed class Probe : MonoBehaviour
        {
            [Preserve]
            private void Start()
            {
                Capture();
                Destroy(gameObject);
            }
        }
    }
}
