using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;

namespace TurboHTTP.Editor
{
    /// <summary>
    /// Keeps the experimental background networking plugins (the Android
    /// <c>TurboHttpBackground.androidlib</c> with its WorkManager dependency, and the iOS
    /// <c>TurboHttpBackgroundTaskBridge.mm</c>) out of player builds whose managed bridges compile
    /// without <see cref="Define"/> (#89, #106). The bridges compile their native calls under that
    /// define, so the gate keys inclusion on the defines the build compiles with: the build target's
    /// Player Settings symbols plus the build's <c>BuildPlayerOptions.extraScriptingDefines</c>
    /// (#939, #1016).
    /// </summary>
    /// <remarks>
    /// Unity 2021.3 did not apply an importer's define constraints to native plugins (an Android build
    /// without the define still packaged the .androidlib), so the gate uses
    /// <see cref="PluginImporter.SetIncludeInBuildDelegate"/>; the plugins' .meta files keep the same
    /// define as a constraint (it marks them as gated for <c>Tools~/ci/check_repo.py</c>). The delegate
    /// is registered after every domain reload, on the package's own importers looked up by path, and
    /// again before each build, on every matching importer in the project. <see cref="BuildOptionsCapture"/>, a
    /// <see cref="BuildPlayerProcessor"/>, records the extra defines Unity passes with each player
    /// build. Before the build, <see cref="OnPreprocessBuild"/> asks each gated importer whether it
    /// will be included and fails the build with a <see cref="BuildFailedException"/> naming the define
    /// and the plugin when that disagrees with the defines the bridges compile with.
    /// </remarks>
    [InitializeOnLoad]
    internal sealed class TurboHttpBackgroundPluginGate : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        /// <summary>Scripting define that opts a player build into background networking.</summary>
        internal const string Define = "TURBOHTTP_BACKGROUND_NETWORKING";

        /// <summary>Package-relative paths of the gated plugins.</summary>
        internal static readonly string[] GatedPluginPaths =
        {
            "Plugins/Android/TurboHttpBackground.androidlib",
            "Plugins/iOS/TurboHttpBackgroundTaskBridge.mm",
        };

        // Owned by the Editor main thread: Unity calls PrepareForBuild, the build callbacks and the
        // include delegate there. Set at the start of each player build, cleared after it.
        private static BuildTargetGroup s_buildGroup = BuildTargetGroup.Unknown;
        private static string[] s_buildExtraDefines;

        static TurboHttpBackgroundPluginGate()
        {
            RegisterPackagePlugins(FindPackageAssetRoot(), Register);
        }

        // Run before Unity collects plugins, and before other TurboHTTP preprocessors except the WebGL guard.
        public int callbackOrder => -900;

        public void OnPreprocessBuild(BuildReport report)
        {
            Register();

            var summary = report.summary;
            var bridgesCompileWithDefine = BridgesCompileWithDefine(summary.platformGroup, building: true);
            foreach (var importer in PluginImporter.GetAllImporters())
            {
                if (importer == null || !IsGatedPlugin(importer.assetPath) || !importer.GetCompatibleWithPlatform(summary.platform))
                    continue;

                var mismatch = DescribeMismatch(bridgesCompileWithDefine, importer.ShouldIncludeInBuild(), importer.assetPath);
                if (mismatch != null)
                    throw new BuildFailedException(mismatch);
            }
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            ClearBuild();
        }

        /// <summary>
        /// Installs the include delegate on the gated plugins below <paramref name="packageAssetRoot"/>
        /// without enumerating the project's plugins (#1015). Runs <paramref name="fullScan"/> and returns
        /// its count when the root is unknown or a gated plugin has no importer there, for example because
        /// it was moved out of the package folder or is not imported yet.
        /// </summary>
        internal static int RegisterPackagePlugins(string packageAssetRoot, Func<int> fullScan)
        {
            if (string.IsNullOrEmpty(packageAssetRoot))
                return fullScan();

            foreach (var gated in GatedPluginPaths)
            {
                if (!(AssetImporter.GetAtPath(packageAssetRoot + "/" + gated) is PluginImporter importer))
                    return fullScan();

                importer.SetIncludeInBuildDelegate(ShouldIncludeInBuild);
            }

            return GatedPluginPaths.Length;
        }

        /// <summary>
        /// Project-relative folder the package lives in, below <c>Packages/</c> or <c>Assets/</c>, or
        /// <see langword="null"/> when Unity does not know this assembly's definition file.
        /// </summary>
        internal static string FindPackageAssetRoot()
        {
            return PackageRootFromAsmdef(CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(
                typeof(TurboHttpBackgroundPluginGate).Assembly.GetName().Name));
        }

        /// <summary>
        /// The folder above the one holding <paramref name="asmdefPath"/> (<c>Editor/TurboHTTP.Editor.asmdef</c>
        /// sits one level below the package root), or <see langword="null"/> when there is none.
        /// </summary>
        internal static string PackageRootFromAsmdef(string asmdefPath)
        {
            if (string.IsNullOrEmpty(asmdefPath))
                return null;

            var normalized = asmdefPath.Replace('\\', '/');
            var file = normalized.LastIndexOf('/');
            var folder = file > 0 ? normalized.LastIndexOf('/', file - 1) : -1;
            return folder > 0 ? normalized.Substring(0, folder) : null;
        }

        /// <summary>
        /// Installs the include delegate on every gated plugin importer in the project, copies outside the
        /// package folder included. Enumerates every plugin importer, so only builds and the fallback of
        /// <see cref="RegisterPackagePlugins"/> run it.
        /// </summary>
        internal static int Register()
        {
            var registered = 0;
            foreach (var importer in PluginImporter.GetAllImporters())
            {
                if (importer == null || !IsGatedPlugin(importer.assetPath))
                    continue;

                importer.SetIncludeInBuildDelegate(ShouldIncludeInBuild);
                registered++;
            }

            return registered;
        }

        /// <summary><see langword="true"/> when <paramref name="assetPath"/> is one of the gated plugins.</summary>
        internal static bool IsGatedPlugin(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;

            var normalized = assetPath.Replace('\\', '/');
            foreach (var gated in GatedPluginPaths)
            {
                if (normalized.EndsWith("/" + gated, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary><see langword="true"/> when the ';'-separated <paramref name="symbols"/> contain <see cref="Define"/>.</summary>
        internal static bool IsDefined(string symbols)
        {
            if (string.IsNullOrEmpty(symbols))
                return false;

            foreach (var symbol in symbols.Split(';'))
            {
                if (string.Equals(symbol.Trim(), Define, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// <see langword="true"/> when a build compiling with the ';'-separated Player Settings
        /// <paramref name="playerSettingsSymbols"/> and the build's <paramref name="extraScriptingDefines"/>
        /// (may be <see langword="null"/>) compiles the bridges with <see cref="Define"/>.
        /// </summary>
        internal static bool IsEnabled(string playerSettingsSymbols, string[] extraScriptingDefines)
        {
            if (IsDefined(playerSettingsSymbols))
                return true;

            if (extraScriptingDefines == null)
                return false;

            foreach (var symbol in extraScriptingDefines)
            {
                if (symbol != null && string.Equals(symbol.Trim(), Define, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// <see langword="null"/> when the bridges and the plugin at <paramref name="pluginPath"/> agree;
        /// otherwise the build error, naming <see cref="Define"/> and the plugin.
        /// </summary>
        internal static string DescribeMismatch(bool bridgesCompileWithDefine, bool pluginIncluded, string pluginPath)
        {
            if (bridgesCompileWithDefine == pluginIncluded)
                return null;

            return bridgesCompileWithDefine
                ? "TurboHTTP: this build compiles the managed background bridges with the scripting define " + Define +
                  ", but the native plugin " + pluginPath + " is excluded from it, so every background call would " +
                  "fail at runtime. Add " + Define + " to the target's Player Settings (Other Settings > Scripting " +
                  "Define Symbols) so the plugin's import settings see it too, check other build processors that " +
                  "exclude plugins, or remove " + Define + " from the build."
                : "TurboHTTP: the native plugin " + pluginPath + " is included in this build, but the managed " +
                  "background bridges compile without the scripting define " + Define + ", so nothing calls it. " +
                  "Add " + Define + " to the target's Player Settings or BuildPlayerOptions.extraScriptingDefines, " +
                  "or exclude the plugin.";
        }

        /// <summary>
        /// <see langword="true"/> when the bridges of a build for <paramref name="group"/> compile with
        /// <see cref="Define"/>; the extra defines of the build in progress count only while
        /// <paramref name="building"/>.
        /// </summary>
        internal static bool BridgesCompileWithDefine(BuildTargetGroup group, bool building)
        {
            if (group == BuildTargetGroup.Unknown)
                return false;

            var symbols = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.FromBuildTargetGroup(group));
            return IsEnabled(symbols, ExtraDefinesFor(group, building));
        }

        /// <summary>
        /// The extra scripting defines of the player build in progress for <paramref name="group"/>, or
        /// <see langword="null"/> when no build for that group is in progress.
        /// </summary>
        internal static string[] ExtraDefinesFor(BuildTargetGroup group, bool building)
        {
            return building && group != BuildTargetGroup.Unknown && group == s_buildGroup ? s_buildExtraDefines : null;
        }

        /// <summary>Records the target group and extra defines of the player build that is starting.</summary>
        internal static void CaptureBuild(BuildTargetGroup group, string[] extraScriptingDefines)
        {
            s_buildGroup = group;
            s_buildExtraDefines = extraScriptingDefines == null ? null : (string[])extraScriptingDefines.Clone();
        }

        /// <summary>Forgets the recorded build.</summary>
        internal static void ClearBuild()
        {
            s_buildGroup = BuildTargetGroup.Unknown;
            s_buildExtraDefines = null;
        }

        private static bool ShouldIncludeInBuild(string assetPath)
        {
            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            return BridgesCompileWithDefine(group, BuildPipeline.isBuildingPlayer);
        }

        /// <summary>
        /// Records each player build's <see cref="BuildPlayerOptions.extraScriptingDefines"/>: Unity
        /// passes the build's options to every <see cref="BuildPlayerProcessor"/> when the build starts,
        /// for builds from the Build Settings window and from <see cref="BuildPipeline.BuildPlayer(BuildPlayerOptions)"/>.
        /// </summary>
        internal sealed class BuildOptionsCapture : BuildPlayerProcessor
        {
            public override int callbackOrder => -900;

            public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
            {
                var options = buildPlayerContext.BuildPlayerOptions;
                var group = options.targetGroup != BuildTargetGroup.Unknown
                    ? options.targetGroup
                    : BuildPipeline.GetBuildTargetGroup(options.target);
                CaptureBuild(group, options.extraScriptingDefines);
            }
        }
    }
}
