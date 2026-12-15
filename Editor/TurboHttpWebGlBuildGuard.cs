using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace TurboHTTP.Editor
{
    /// <summary>
    /// Fails WebGL player builds at build time unless the WebGL scripting define symbols contain
    /// <see cref="OptOutDefine"/>. TurboHTTP's transport runs on raw <c>System.Net.Sockets</c>, which
    /// browsers do not provide, so a WebGL build would compile and then fail every request at runtime.
    /// The opt-out is for multi-target projects that keep TurboHTTP out of their WebGL code path: such a
    /// build compiles without TurboHTTP.Transport, TurboHTTP.WebSocket.Transport and TurboHTTP.Complete,
    /// so no default transport is registered there.
    /// </summary>
    internal sealed class TurboHttpWebGlBuildGuard : IPreprocessBuildWithReport
    {
        /// <summary>Scripting define that lets a WebGL player build proceed (#864).</summary>
        internal const string OptOutDefine = "TURBOHTTP_ALLOW_WEBGL_BUILD";

        internal const string UnsupportedMessage =
            "TurboHTTP does not support WebGL in v1.0: its transport uses raw sockets, which browsers " +
            "do not provide, so every request would fail at runtime. Build for Standalone, iOS or " +
            "Android, or remove the TurboHTTP package (com.turbohttp.complete) from WebGL projects. " +
            "A multi-target project that keeps TurboHTTP out of its WebGL code path can build WebGL " +
            "anyway by adding the scripting define " + OptOutDefine + " to the WebGL Player Settings " +
            "(Other Settings > Scripting Define Symbols). See Documentation~/PlatformNotes.md.";

        internal const string OptedOutWarning =
            "TurboHTTP: WebGL build allowed by the scripting define " + OptOutDefine + ". TurboHTTP has " +
            "no WebGL transport: TurboHTTP.Transport, TurboHTTP.WebSocket.Transport and TurboHTTP.Complete " +
            "are not compiled for WebGL, so no default transport is registered and creating a UHttpClient " +
            "without its own transport throws InvalidOperationException. Keep TurboHTTP calls out of " +
            "the WebGL code path.";

        // Run before other preprocessors so the build stops before any expensive step.
        public int callbackOrder => -1000;

        public void OnPreprocessBuild(BuildReport report)
        {
            var target = report.summary.platform;
            if (target != BuildTarget.WebGL)
                return;

            ThrowIfUnsupported(target, PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.WebGL));
            Debug.LogWarning(OptedOutWarning);
        }

        /// <summary>
        /// Throws <see cref="BuildFailedException"/> when <paramref name="target"/> is WebGL and the
        /// target's ';'-separated <paramref name="scriptingDefines"/> do not contain <see cref="OptOutDefine"/>.
        /// </summary>
        internal static void ThrowIfUnsupported(BuildTarget target, string scriptingDefines)
        {
            if (target == BuildTarget.WebGL && !IsOptedOut(scriptingDefines))
                throw new BuildFailedException(UnsupportedMessage);
        }

        /// <summary><see langword="true"/> when the ';'-separated <paramref name="scriptingDefines"/> contain <see cref="OptOutDefine"/>.</summary>
        internal static bool IsOptedOut(string scriptingDefines)
        {
            if (string.IsNullOrEmpty(scriptingDefines))
                return false;

            foreach (var symbol in scriptingDefines.Split(';'))
            {
                if (string.Equals(symbol.Trim(), OptOutDefine, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }
}
