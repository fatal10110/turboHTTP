using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The Core reflection self-check reads type metadata without a by-name lookup (Type.GetType is banned, #876)
    /// and still passes. Unity-free, so the .NET harness (Tools~/unit-tests/run.sh) runs it too.
    /// </summary>
    public sealed class IL2CPPCompatibilityReflectionTests
    {
        [Test]
        public void CoreReflectionCheck_Passes()
        {
            // The check itself, not Validate: Validate's report header calls into UnityEngine (PlatformInfo), which
            // the .NET harness cannot run. PlatformTests.IL2CPP_Compatibility_Check_Passes covers Validate in Unity.
            Assert.IsTrue(IL2CPPCompatibility.CheckCoreReflection());
        }
    }
}
