using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #566: the Play Mode flag the client constructor reads is captured on the main thread by the Play Mode
    /// hooks and agrees with the engine. Kept apart from <see cref="MonitorAutoWiringTests"/> because it reads
    /// <c>UnityEngine</c>, which keeps a file out of the Unity-free unit job.
    /// </summary>
    [TestFixture]
    public class MonitorPlayModeFlagTests
    {
#if UNITY_EDITOR
        [Test]
        public void PlayModeFlag_MatchesApplicationIsPlaying_OnTheMainThread()
        {
            // Read on the test (main) thread, where the engine API is valid.
            Assert.AreEqual(UnityEngine.Application.isPlaying, UHttpClient.EditorPlayModeActive);
        }
#endif
    }
}
