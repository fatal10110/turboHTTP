#pragma warning disable CS0618 // exercises the obsolete TextureOptions scheduler members (#997)
using System.Text.RegularExpressions;
using NUnit.Framework;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// The obsolete per-request <see cref="TextureOptions.MaxConcurrentDecodes"/> and
    /// <see cref="TextureOptions.MaxQueuedDecodes"/> keep seeding the shared scheduler while it has
    /// its defaults, and a later request with different values is no longer ignored silently (#997).
    /// </summary>
    public class TextureLegacySchedulerOptionsTests
    {
        [SetUp]
        public void SetUp()
        {
            TextureDecodeScheduler.ResetStaticState();
            Texture2DHandler.ResetStaticState();
        }

        [TearDown]
        public void TearDown()
        {
            TextureDecodeScheduler.ResetStaticState();
            Texture2DHandler.ResetStaticState();
        }

        [Test]
        public void ApplyLegacySchedulerOptions_SecondRequestWithDifferentValues_WarnsThatItIsNotApplied()
        {
            using var logged = new ErrorLogRecorder(includeWarnings: true);
            LogAssert.Expect(LogType.Warning, new Regex("legacy scheduler controls"));
            Texture2DHandler.ApplyLegacySchedulerOptions(new TextureOptions { MaxConcurrentDecodes = 3 });
            Assert.AreEqual(3, TextureDecodeScheduler.Shared.GetOptions().MaxConcurrentDecodes, "the first request seeds the scheduler");

            LogAssert.Expect(
                LogType.Warning,
                new Regex(@"MaxConcurrentDecodes=5 and MaxQueuedDecodes=128 were not applied.*MaxConcurrentDecodes=3"));
            Texture2DHandler.ApplyLegacySchedulerOptions(new TextureOptions { MaxConcurrentDecodes = 5 });

            Assert.AreEqual(3, TextureDecodeScheduler.Shared.GetOptions().MaxConcurrentDecodes, "behavior is kept: first caller wins");
            AssertOnlyTheTwoExpectedWarnings(logged);
        }

        [Test]
        public void ApplyLegacySchedulerOptions_SameIgnoredValuesRepeated_WarnsOnce()
        {
            using var logged = new ErrorLogRecorder(includeWarnings: true);
            LogAssert.Expect(LogType.Warning, new Regex("legacy scheduler controls"));
            Texture2DHandler.ApplyLegacySchedulerOptions(new TextureOptions { MaxConcurrentDecodes = 3 });

            LogAssert.Expect(LogType.Warning, new Regex("MaxConcurrentDecodes=5 and MaxQueuedDecodes=128 were not applied"));
            Texture2DHandler.ApplyLegacySchedulerOptions(new TextureOptions { MaxConcurrentDecodes = 5 });
            Texture2DHandler.ApplyLegacySchedulerOptions(new TextureOptions { MaxConcurrentDecodes = 5 });

            // Equal to the active configuration: applied already, nothing to warn about.
            Texture2DHandler.ApplyLegacySchedulerOptions(new TextureOptions { MaxConcurrentDecodes = 3 });

            AssertOnlyTheTwoExpectedWarnings(logged);
        }

        // Both tests expect the seeding warning and one "not applied" warning; a third message is the defect.
        private static void AssertOnlyTheTwoExpectedWarnings(ErrorLogRecorder logged)
        {
            var messages = logged.Errors;
            Assert.AreEqual(2, messages.Count, "no other warning or error: " + string.Join(" | ", messages));
        }
    }
}
