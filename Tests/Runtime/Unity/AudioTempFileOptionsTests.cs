using System;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="UnityTempFileManager"/> owns the audio temp-file options: <see cref="AudioClipHandler.GetOptions"/>
    /// reports the values in use, whichever Configure set them (#1004). Calls no engine API, so it also runs in the
    /// Unity-free harness.
    /// </summary>
    public class AudioTempFileOptionsTests
    {
        private AudioClipPipelineOptions _originalAudio;
        private UnityTempFileManagerOptions _originalTemp;

        [SetUp]
        public void SetUp()
        {
            _originalAudio = AudioClipHandler.GetOptions();
            _originalTemp = UnityTempFileManager.Shared.GetOptions();
        }

        [TearDown]
        public void TearDown()
        {
            AudioClipHandler.Configure(_originalAudio);
            UnityTempFileManager.Shared.Configure(_originalTemp);
        }

        [Test]
        public void GetOptions_AfterTheManagerWasConfiguredDirectly_ReportsTheManagersValues()
        {
            UnityTempFileManager.Shared.Configure(CreateTempOptions());

            AssertTempValues(AudioClipHandler.GetOptions());
        }

        [Test]
        public void Configure_AppliesTempValuesToTheManager_AndGetOptionsReportsThem()
        {
            var expected = CreateTempOptions();
            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                TempShardCount = expected.ShardCount,
                MaxActiveTempFiles = expected.MaxActiveFiles,
                TempMaxConcurrentIo = expected.MaxConcurrentIo,
                CleanupRetryCount = expected.CleanupRetryCount,
                CleanupRetryDelay = expected.CleanupRetryDelay
            });

            AssertTempValues(AudioClipHandler.GetOptions());
            var manager = UnityTempFileManager.Shared.GetOptions();
            Assert.AreEqual(expected.ShardCount, manager.ShardCount);
            Assert.AreEqual(expected.MaxActiveFiles, manager.MaxActiveFiles);
            Assert.AreEqual(expected.MaxConcurrentIo, manager.MaxConcurrentIo);
            Assert.AreEqual(expected.CleanupRetryCount, manager.CleanupRetryCount);
            Assert.AreEqual(expected.CleanupRetryDelay, manager.CleanupRetryDelay);
        }

        [Test]
        public void Configure_WithOptionsReadBack_KeepsValuesSetOnTheManagerDirectly()
        {
            UnityTempFileManager.Shared.Configure(CreateTempOptions());

            // The usual way to change one option: read, change, apply.
            var options = AudioClipHandler.GetOptions();
            options.ThreadedDecodeMinBytes = 4321;
            AudioClipHandler.Configure(options);

            Assert.AreEqual(4321, AudioClipHandler.GetOptions().ThreadedDecodeMinBytes);
            AssertTempValues(AudioClipHandler.GetOptions());
            Assert.AreEqual(CreateTempOptions().MaxActiveFiles, UnityTempFileManager.Shared.GetOptions().MaxActiveFiles);
        }

        // No value equals its default.
        private static UnityTempFileManagerOptions CreateTempOptions()
        {
            return new UnityTempFileManagerOptions
            {
                ShardCount = 5,
                MaxActiveFiles = 17,
                MaxConcurrentIo = 4,
                CleanupRetryCount = 9,
                CleanupRetryDelay = TimeSpan.FromMilliseconds(35)
            };
        }

        private static void AssertTempValues(AudioClipPipelineOptions actual)
        {
            var expected = CreateTempOptions();
            Assert.AreEqual(expected.ShardCount, actual.TempShardCount);
            Assert.AreEqual(expected.MaxActiveFiles, actual.MaxActiveTempFiles);
            Assert.AreEqual(expected.MaxConcurrentIo, actual.TempMaxConcurrentIo);
            Assert.AreEqual(expected.CleanupRetryCount, actual.CleanupRetryCount);
            Assert.AreEqual(expected.CleanupRetryDelay, actual.CleanupRetryDelay);
        }
    }
}
