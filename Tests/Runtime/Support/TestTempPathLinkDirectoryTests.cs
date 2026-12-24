using System;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// #1519: tests that create symbolic links get an app-internal directory on Android players, whose
    /// default test root is external storage, where symlink(2) is refused.
    /// </summary>
    [TestFixture]
    public class TestTempPathLinkDirectoryTests
    {
        [Test]
        public void ResolveLinkRoot_AndroidPlayer_IsTheInternalCacheDirectory()
        {
            var internalCache = Path.Combine(TestTempPath.Root, "internal-cache");
            var platform = new FakePlatform(isAndroidPlayer: true, internalCache);

            Assert.AreEqual(Path.GetFullPath(internalCache), TestTempPath.ResolveLinkRoot(platform));
        }

        [TestCase(null)]
        [TestCase("")]
        public void ResolveLinkRoot_AndroidPlayerWithoutInternalCache_ThrowsInsteadOfUsingExternalStorage(string internalCache)
        {
            var platform = new FakePlatform(isAndroidPlayer: true, internalCache);

            Assert.Throws<InvalidOperationException>(() => TestTempPath.ResolveLinkRoot(platform));
        }

        [Test]
        public void ResolveLinkRoot_OtherPlatforms_IsRootWithoutAnAndroidLookup()
        {
            var platform = new FakePlatform(isAndroidPlayer: false, internalCache: "unused");

            Assert.AreEqual(TestTempPath.Root, TestTempPath.ResolveLinkRoot(platform));
            Assert.AreEqual(0, platform.InternalCacheQueries);
        }

        [Test]
        public void NewLinkDirectory_IsUniqueAndUnderTheLinkRootOfThisPlatform()
        {
            var first = TestTempPath.NewLinkDirectory("turbohttp_link_dir_");
            var second = TestTempPath.NewLinkDirectory("turbohttp_link_dir_");
            try
            {
                Assert.AreNotEqual(first, second);
                Assert.IsTrue(Directory.Exists(first));
                StringAssert.StartsWith(TestTempPath.ResolveLinkRoot(UnityTempRootPlatform.Instance), first);
            }
            finally
            {
                Directory.Delete(first, true);
                Directory.Delete(second, true);
            }
        }

        private sealed class FakePlatform : ITempRootPlatform
        {
            private readonly string _internalCache;

            public FakePlatform(bool isAndroidPlayer, string internalCache)
            {
                IsAndroidPlayer = isAndroidPlayer;
                _internalCache = internalCache;
            }

            public bool IsAndroidPlayer { get; }
            public int InternalCacheQueries { get; private set; }

            public string GetAndroidInternalCacheDirectory()
            {
                InternalCacheQueries++;
                return _internalCache;
            }

            public string GetTemporaryCachePath() =>
                throw new InvalidOperationException("The link root never asks for the external cache.");
        }
    }
}
