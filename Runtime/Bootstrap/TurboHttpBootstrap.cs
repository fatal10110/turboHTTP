using System;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Transport;
#if UNITY_ANDROID || UNITY_EDITOR
using TurboHTTP.Unity.Mobile.Android;
#endif
using TurboHTTP.WebSocket.Transport;
using UnityEngine;
using UnityEngine.Scripting;

namespace TurboHTTP
{
    /// <summary>
    /// Registers the default HTTP and WebSocket transports when the player (or Editor play mode)
    /// starts, so <c>new UHttpClient()</c> and <c>WebSocketTransportFactory.Create()</c> work without
    /// any startup code.
    /// </summary>
    /// <remarks>
    /// Unity 2021.3 does not run <c>[ModuleInitializer]</c> methods reliably, and nothing else
    /// references TurboHTTP.Transport or TurboHTTP.WebSocket.Transport statically, so the module
    /// initializers in those assemblies are only a secondary path. This class lives in the
    /// TurboHTTP.Complete assembly, the one TurboHTTP assembly that references UnityEngine and both
    /// transport assemblies; Unity calls <see cref="RegisterDefaultTransports"/> at
    /// <see cref="RuntimeInitializeLoadType.SubsystemRegistration"/>, before any scene loads or
    /// <c>BeforeSceneLoad</c>/<c>Awake</c> code runs. The assembly carries
    /// <see cref="AlwaysLinkAssemblyAttribute"/> so UnityLinker processes it although no other
    /// assembly references it, and <see cref="PreserveAttribute"/> then keeps this type and method
    /// under every managed stripping level. A transport registered later (for example from
    /// <c>BeforeSceneLoad</c>) replaces this default.
    /// <para>
    /// The scripting define <c>TURBOHTTP_NO_BOOTSTRAP</c> (Player Settings, per build target) leaves this
    /// assembly out (#874). Such a project calls what it needs itself, from its own
    /// <c>[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]</c> method
    /// (and <c>[InitializeOnLoadMethod]</c> for Editor code outside play mode):
    /// </para>
    /// <list type="bullet">
    /// <item><description><see cref="RawSocketTransport.EnsureRegistered"/>: always, or
    /// <c>new UHttpClient()</c> has no transport.</description></item>
    /// <item><description><c>AndroidCleartextTrafficPolicy.EnsureRegistered</c>: always when the
    /// project builds for Android, under <c>#if UNITY_ANDROID || UNITY_EDITOR</c> (the type exists only
    /// there, #982). Without it <c>AllowCleartext = true</c> can permit cleartext to every
    /// host, whatever the app's network security configuration says.</description></item>
    /// <item><description><see cref="RawSocketWebSocketTransport.EnsureRegistered"/>: only with
    /// WebSockets.</description></item>
    /// <item><description><see cref="JsonModuleRegistration.EnsureRegistered"/>: only with OAuth, JSON in
    /// the TurboHTTP.Testing mocks, record/replay, <c>GetJsonCoroutine&lt;T&gt;</c> or WebSocket JSON
    /// messages.</description></item>
    /// <item><description><see cref="JsonSerializer.SetDefault"/>: for custom types.
    /// <see cref="JsonUtilitySerializer"/> is part of this assembly and is left out with it, so the
    /// default stays the built-in LiteJson serializer.</description></item>
    /// </list>
    /// </remarks>
    [Preserve]
    internal static class TurboHttpBootstrap
    {
        /// <summary>
        /// Registers <see cref="RawSocketTransport"/> and <see cref="RawSocketWebSocketTransport"/> as
        /// the default transports. Runs once per player start and once per Editor play-mode entry
        /// (also when domain reload is disabled), so each session starts from the default
        /// registration. In the Editor it also runs after every domain reload, so editor tools and
        /// EditMode code outside play mode get the same defaults. With Enter Play Mode without a
        /// domain reload, static state survives from the previous session: the default HTTP
        /// transport that session created is disposed after the new registration, so its sockets
        /// and HTTP/2 read loops do not leak. A <c>UHttpClient</c> on the shared default transport
        /// (kept in a static field from that session) resolves the default per request, so it follows
        /// the new one; a client with its own transport keeps it (#1328). WebSocket transports are
        /// created per call and owned by their callers, so there is no WebSocket singleton to dispose.
        /// </summary>
        [Preserve]
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        internal static void RegisterDefaultTransports()
        {
            var previous = HttpTransportFactory.DetachCreatedDefault();
            RawSocketTransport.EnsureRegistered();
            RawSocketWebSocketTransport.EnsureRegistered();
            if (previous == null)
                return;

            try
            {
                previous.Dispose();
            }
            catch (Exception ex)
            {
                // Registration already succeeded; a failing Dispose of the old session's
                // transport must not break startup. Log the type only (no message text).
                Debug.LogWarning("TurboHTTP: disposing the previous session's default transport failed ("
                    + ex.GetType().Name + ").");
            }
        }

        /// <summary>
        /// Registers TurboHTTP.JSON with <see cref="ProjectJsonBridge"/>, so OAuth token parsing, the
        /// mocks, <c>GetJsonCoroutine&lt;T&gt;</c> and WebSocket JSON messages reach JSON through
        /// registration instead of a by-name type lookup that managed stripping can break, and
        /// installs <see cref="JsonUtilitySerializer"/> as <see cref="JsonSerializer.Default"/> unless
        /// the project registered its own serializer first (so <c>AsJson&lt;T&gt;()</c> works for
        /// <c>[Serializable]</c> classes out of the box). Same hooks as
        /// <see cref="RegisterDefaultTransports"/>; projects that exclude this assembly call
        /// <see cref="JsonModuleRegistration.EnsureRegistered"/> at startup instead and register a
        /// serializer for custom types with <see cref="JsonSerializer.SetDefault"/>.
        /// </summary>
        [Preserve]
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        internal static void RegisterJsonBridge()
        {
            JsonModuleRegistration.EnsureRegistered();
            JsonUtilitySerializer.RegisterAsDefaultIfBuiltIn();
        }

#if UNITY_ANDROID || UNITY_EDITOR
        /// <summary>
        /// Installs the Android cleartext platform policy through
        /// <see cref="AndroidCleartextTrafficPolicy.EnsureRegistered"/> (a no-op in the Editor).
        /// Compiled only for Android and the Editor, like the policy (#982).
        /// This call is the policy's stripping root: the startup hook inside TurboHTTP.Unity only
        /// runs while something else keeps that assembly in the player, and without the policy
        /// <c>AllowCleartext = true</c> would permit cleartext to every host (#875). Projects that
        /// exclude this assembly call <see cref="AndroidCleartextTrafficPolicy.EnsureRegistered"/>
        /// at startup instead.
        /// </summary>
        [Preserve]
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void RegisterPlatformPolicies()
        {
            AndroidCleartextTrafficPolicy.EnsureRegistered();
        }
#endif
    }
}
