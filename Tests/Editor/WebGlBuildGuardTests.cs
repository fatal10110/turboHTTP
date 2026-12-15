using NUnit.Framework;
using TurboHTTP.Editor;
using UnityEditor;
using UnityEditor.Build;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// WebGL is unsupported in v1.0, so a WebGL build must fail at build time with an actionable
    /// message instead of compiling and failing every request at runtime (#9), unless the WebGL
    /// scripting defines contain the documented opt-out <c>TURBOHTTP_ALLOW_WEBGL_BUILD</c> (#864).
    /// </summary>
    [TestFixture]
    public class WebGlBuildGuardTests
    {
        [Test]
        public void Guard_IsAPreprocessBuildCallback()
        {
            Assert.That(new TurboHttpWebGlBuildGuard(), Is.InstanceOf<IPreprocessBuildWithReport>());
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("UNITY_POST_PROCESSING;TURBOHTTP_BOUNCYCASTLE")]
        [TestCase("TURBOHTTP_ALLOW_WEBGL_BUILD_EXTRA;turbohttp_allow_webgl_build")]
        public void WebGl_WithoutOptOut_FailsTheBuildWithAnActionableMessage(string defines)
        {
            var ex = Assert.Throws<BuildFailedException>(
                () => TurboHttpWebGlBuildGuard.ThrowIfUnsupported(BuildTarget.WebGL, defines));

            StringAssert.Contains("does not support WebGL in v1.0", ex.Message);
            StringAssert.Contains("PlatformNotes", ex.Message);
            StringAssert.Contains("TURBOHTTP_ALLOW_WEBGL_BUILD", ex.Message);
        }

        [TestCase("TURBOHTTP_ALLOW_WEBGL_BUILD")]
        [TestCase("UNITY_POST_PROCESSING;TURBOHTTP_ALLOW_WEBGL_BUILD")]
        [TestCase("A; TURBOHTTP_ALLOW_WEBGL_BUILD ;B")]
        public void WebGl_WithOptOutDefine_BuildsNormally(string defines)
        {
            Assert.DoesNotThrow(() => TurboHttpWebGlBuildGuard.ThrowIfUnsupported(BuildTarget.WebGL, defines));
        }

        [Test]
        public void OptOutDefine_IsTheDocumentedSymbol()
        {
            Assert.AreEqual("TURBOHTTP_ALLOW_WEBGL_BUILD", TurboHttpWebGlBuildGuard.OptOutDefine);
            StringAssert.Contains("TURBOHTTP_ALLOW_WEBGL_BUILD", TurboHttpWebGlBuildGuard.OptedOutWarning);
        }

        [TestCase(BuildTarget.iOS)]
        [TestCase(BuildTarget.Android)]
        [TestCase(BuildTarget.StandaloneWindows64)]
        [TestCase(BuildTarget.StandaloneOSX)]
        [TestCase(BuildTarget.StandaloneLinux64)]
        public void SupportedTargets_BuildNormally(BuildTarget target)
        {
            Assert.DoesNotThrow(() => TurboHttpWebGlBuildGuard.ThrowIfUnsupported(target, null));
        }
    }
}
