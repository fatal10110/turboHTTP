#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Scripting;
#endif
using TurboHTTP.Core;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Registers the Editor HTTP Monitor with TurboHTTP.Core so that <see cref="UHttpClient"/> can
    /// attach a <see cref="MonitorInterceptor"/> in the Editor without reflection.
    /// </summary>
    /// <remarks>
    /// Runs automatically on entering Play Mode (<c>RuntimeInitializeOnLoadMethod</c>). Without this
    /// module the client appends no monitor. The interceptor is appended to every client built in Play Mode
    /// that has none configured, whatever <see cref="MonitorInterceptor.CaptureEnabled"/> is at
    /// construction, so enabling the monitor during play applies to existing clients (#1061). Per request it
    /// captures only while <see cref="MonitorInterceptor.IsCapturing"/>; otherwise it adds no work beyond
    /// that check.
    /// <para>
    /// The registration is compiled only in the Editor (#1060). A player has no startup hook and appends no
    /// monitor; to capture there, add a <see cref="MonitorInterceptor"/> to
    /// <see cref="UHttpClientOptions.Interceptors"/>.
    /// </para>
    /// </remarks>
    public static class ObservabilityModuleRegistration
    {
        /// <summary>
        /// Registers the monitor hook. Idempotent. Does nothing in a player, where no client reads the hook.
        /// </summary>
#if UNITY_EDITOR
        [Preserve]
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
#endif
        public static void EnsureRegistered()
        {
            // Player builds keep only the empty method: a reference to the factory, or a linker root on this
            // method, would keep MonitorInterceptor and what it reaches in every stripped player (#1060).
#if UNITY_EDITOR
            EditorMonitorHook.Register(CreateMonitorInterceptor);
#endif
        }

#if UNITY_EDITOR
        internal static IHttpInterceptor CreateMonitorInterceptor(IReadOnlyList<IHttpInterceptor> configured)
        {
            // No CaptureEnabled check here (#1061): it is read per request (MonitorInterceptor.IsCapturing),
            // so a client built while the monitor is off is captured once it is turned on.
            if (configured != null)
            {
                for (int i = 0; i < configured.Count; i++)
                {
                    if (configured[i] is MonitorInterceptor)
                        return null;
                }
            }

            return new MonitorInterceptor();
        }
#endif
    }
}
