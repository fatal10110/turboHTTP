using NUnit.Framework;
using TurboHTTP.Editor;
using UnityEditor;
using UnityEditor.Build;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// The background plugin gate keys native plugin inclusion on the defines the managed bridges
    /// compile with: the target's Player Settings symbols plus the build's
    /// <c>BuildPlayerOptions.extraScriptingDefines</c> (#939, #1016). A build whose bridges and plugins
    /// still disagree fails before it starts, naming the define and the plugin.
    /// </summary>
    [TestFixture]
    public class BackgroundPluginGateMismatchTests
    {
        private const string Define = TurboHttpBackgroundPluginGate.Define;
        private const string AndroidLib = "Packages/com.turbohttp.complete/Plugins/Android/TurboHttpBackground.androidlib";

        [TearDown]
        public void TearDown()
        {
            TurboHttpBackgroundPluginGate.ClearBuild();
        }

        [Test]
        public void Gate_IncludesThePluginsWhenTheBuildDefinesItOnlyInExtraScriptingDefines()
        {
            Assume.That(
                TurboHttpBackgroundPluginGate.IsDefined(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android)),
                Is.False,
                "[env] the test project does not define it in the Android Player Settings");

            // A CI build passing the define only through BuildPlayerOptions.extraScriptingDefines.
            TurboHttpBackgroundPluginGate.CaptureBuild(BuildTargetGroup.Android, new[] { "CI_BUILD", Define });

            Assert.IsTrue(TurboHttpBackgroundPluginGate.BridgesCompileWithDefine(BuildTargetGroup.Android, building: true));
            Assert.IsFalse(TurboHttpBackgroundPluginGate.BridgesCompileWithDefine(BuildTargetGroup.Android, building: false),
                "outside a build only the Player Settings symbols count");
            Assert.IsFalse(TurboHttpBackgroundPluginGate.BridgesCompileWithDefine(BuildTargetGroup.iOS, building: true),
                "extra defines belong to the target of the build that passed them");
        }

        [Test]
        public void Gate_KeepsTheExtraDefinesOfTheBuildAsCapturedAndForgetsThemAfterIt()
        {
            var extra = new[] { Define };
            TurboHttpBackgroundPluginGate.CaptureBuild(BuildTargetGroup.iOS, extra);
            extra[0] = "SOMETHING_ELSE";
            CollectionAssert.AreEqual(new[] { Define }, TurboHttpBackgroundPluginGate.ExtraDefinesFor(BuildTargetGroup.iOS, building: true));

            TurboHttpBackgroundPluginGate.ClearBuild();
            Assert.IsNull(TurboHttpBackgroundPluginGate.ExtraDefinesFor(BuildTargetGroup.iOS, building: true));
        }

        [TestCase("TURBOHTTP_BACKGROUND_NETWORKING", null, true)]
        [TestCase("", new[] { "TURBOHTTP_BACKGROUND_NETWORKING" }, true)]
        [TestCase(null, new[] { "CI_BUILD", " TURBOHTTP_BACKGROUND_NETWORKING " }, true)]
        [TestCase("TURBOHTTP_BOUNCYCASTLE", new[] { "TURBOHTTP_BACKGROUND_NETWORKING_OFF", null }, false)]
        [TestCase(null, new string[0], false)]
        [TestCase(null, null, false)]
        public void Gate_CombinesPlayerSettingsWithTheBuildsExtraDefines(string playerSettings, string[] extra, bool expected)
        {
            Assert.AreEqual(expected, TurboHttpBackgroundPluginGate.IsEnabled(playerSettings, extra));
        }

        [Test]
        public void Mismatch_DefineCompiledButPluginExcluded_NamesTheDefineAndThePlugin()
        {
            var message = TurboHttpBackgroundPluginGate.DescribeMismatch(bridgesCompileWithDefine: true, pluginIncluded: false, AndroidLib);

            Assert.IsNotNull(message);
            StringAssert.Contains(Define, message);
            StringAssert.Contains(AndroidLib, message);
            StringAssert.Contains("is excluded", message);
        }

        [Test]
        public void Mismatch_PluginIncludedWithoutTheDefine_NamesTheDefineAndThePlugin()
        {
            var message = TurboHttpBackgroundPluginGate.DescribeMismatch(bridgesCompileWithDefine: false, pluginIncluded: true, AndroidLib);

            Assert.IsNotNull(message);
            StringAssert.Contains(Define, message);
            StringAssert.Contains(AndroidLib, message);
            StringAssert.Contains("compile without", message);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Mismatch_IsNullWhenBothSidesAgree(bool enabled)
        {
            Assert.IsNull(TurboHttpBackgroundPluginGate.DescribeMismatch(enabled, enabled, AndroidLib));
        }

        [Test]
        public void Gate_IsABuildProcessorThatSeesTheBuildOptionsAndForgetsThemAfterTheBuild()
        {
            Assert.IsTrue(typeof(BuildPlayerProcessor).IsAssignableFrom(typeof(TurboHttpBackgroundPluginGate.BuildOptionsCapture)));
            Assert.IsInstanceOf<IPostprocessBuildWithReport>(new TurboHttpBackgroundPluginGate());
        }

        [Test]
        public void GatedImporters_AgreeWithTheBridgesOutsideABuild()
        {
            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            var compiled = TurboHttpBackgroundPluginGate.BridgesCompileWithDefine(group, building: false);
            Assume.That(compiled, Is.False, "[env] the test project does not define it, so neither plugin is included");

            Assert.AreEqual(2, TurboHttpBackgroundPluginGate.Register());
            foreach (var importer in PluginImporter.GetAllImporters())
            {
                if (importer == null || !TurboHttpBackgroundPluginGate.IsGatedPlugin(importer.assetPath))
                    continue;

                Assert.AreEqual(compiled, importer.ShouldIncludeInBuild(), importer.assetPath);
            }
        }
    }
}
