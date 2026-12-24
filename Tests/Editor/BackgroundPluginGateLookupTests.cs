using NUnit.Framework;
using TurboHTTP.Editor;
using UnityEditor;
using UnityEditor.Build;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// After a domain reload the background plugin gate finds the package's own importers by path and
    /// enumerates every plugin in the project only when they are not there (#1015).
    /// </summary>
    [TestFixture]
    public class BackgroundPluginGateLookupTests
    {
        private int _scans;

        [SetUp]
        public void SetUp()
        {
            _scans = 0;
        }

        [TearDown]
        public void TearDown()
        {
            TurboHttpBackgroundPluginGate.Register();
        }

        [Test]
        public void PackagePlugins_AreRegisteredByPathWithoutAFullScan()
        {
            var root = TurboHttpBackgroundPluginGate.FindPackageAssetRoot();
            Assert.IsNotNull(root);

            // A delegate that answers the opposite of the gate shows that the lookup replaces it.
            var expected = GateIncludesPlugins();
            foreach (var gated in TurboHttpBackgroundPluginGate.GatedPluginPaths)
                Importer(root, gated).SetIncludeInBuildDelegate(_ => !expected);

            Assert.AreEqual(2, TurboHttpBackgroundPluginGate.RegisterPackagePlugins(root, CountedScan));

            Assert.AreEqual(0, _scans, "the project's plugins must not be enumerated");
            foreach (var gated in TurboHttpBackgroundPluginGate.GatedPluginPaths)
                Assert.AreEqual(expected, Importer(root, gated).ShouldIncludeInBuild(), gated);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("Assets/TurboHttpIsNotInThisFolder")]
        public void PluginsOutsideThePackageRoot_FallBackToOneFullScan(string root)
        {
            Assert.AreEqual(2, TurboHttpBackgroundPluginGate.RegisterPackagePlugins(root, CountedScan));
            Assert.AreEqual(1, _scans);
        }

        [TestCase("Packages/com.turbohttp.complete/Editor/TurboHTTP.Editor.asmdef", "Packages/com.turbohttp.complete")]
        [TestCase("Assets/ThirdParty/TurboHTTP/Editor/TurboHTTP.Editor.asmdef", "Assets/ThirdParty/TurboHTTP")]
        [TestCase("Assets/Editor/TurboHTTP.Editor.asmdef", "Assets")]
        [TestCase("Assets\\TurboHTTP\\Editor\\TurboHTTP.Editor.asmdef", "Assets/TurboHTTP")]
        [TestCase("Editor/TurboHTTP.Editor.asmdef", null)]
        [TestCase("TurboHTTP.Editor.asmdef", null)]
        [TestCase("", null)]
        [TestCase(null, null)]
        public void PackageRoot_IsTheFolderAboveTheEditorFolder(string asmdefPath, string expected)
        {
            Assert.AreEqual(expected, TurboHttpBackgroundPluginGate.PackageRootFromAsmdef(asmdefPath));
        }

        private int CountedScan()
        {
            _scans++;
            return TurboHttpBackgroundPluginGate.Register();
        }

        private static bool GateIncludesPlugins()
        {
            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            return TurboHttpBackgroundPluginGate.IsDefined(
                PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.FromBuildTargetGroup(group)));
        }

        private static PluginImporter Importer(string root, string gated)
        {
            var importer = AssetImporter.GetAtPath(root + "/" + gated) as PluginImporter;
            Assert.IsNotNull(importer, root + "/" + gated + " must import as a plugin");
            return importer;
        }
    }
}
