using System;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// The temp audio root resolves through an injected platform (#1007): Android players write to
    /// the app-internal Context.getCacheDir(), never to Application.temporaryCachePath (the external
    /// app cache that other apps can read and replace on API 29 and lower); a failed lookup falls
    /// back to temporaryCachePath; other platforms keep temporaryCachePath.
    /// </summary>
    [TestFixture]
    public class UnityTempRootTests
    {
        private const string InternalCache = "/data/user/0/com.example.game/cache";
        private const string ExternalCache = "/storage/emulated/0/Android/data/com.example.game/cache";

        [Test]
        public void ResolveRootPath_AndroidPlayer_UsesAppInternalCacheDirectory()
        {
            var platform = new FakePlatform(isAndroid: true, internalCache: InternalCache, temporaryCache: ExternalCache);

            var root = UnityTempFileManager.ResolveRootPath(platform);

            Assert.AreEqual(Path.Combine(InternalCache, "TurboHTTP", "audio"), root);
            Assert.AreEqual(1, platform.InternalCacheQueries);
            Assert.AreEqual(0, platform.TemporaryCacheQueries, "the external cache must not be consulted");
        }

        [Test]
        public void ResolveRootPath_AndroidLookupThrows_FallsBackToTemporaryCachePath()
        {
            var platform = new FakePlatform(isAndroid: true, internalCache: null, temporaryCache: ExternalCache)
            {
                Failure = new InvalidOperationException("JNI attach failed"),
            };

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("app-internal cache directory"));
            var root = UnityTempFileManager.ResolveRootPath(platform);

            Assert.AreEqual(Path.Combine(ExternalCache, "TurboHTTP", "audio"), root);
            Assert.AreEqual(1, platform.TemporaryCacheQueries);
        }

        [Test]
        public void ResolveRootPath_AndroidLookupReturnsNothing_FallsBackToTemporaryCachePath()
        {
            var platform = new FakePlatform(isAndroid: true, internalCache: string.Empty, temporaryCache: ExternalCache);

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("app-internal cache directory"));
            var root = UnityTempFileManager.ResolveRootPath(platform);

            Assert.AreEqual(Path.Combine(ExternalCache, "TurboHTTP", "audio"), root);
        }

        [Test]
        public void ResolveRootPath_OtherPlatforms_UseTemporaryCachePathWithoutJni()
        {
            var temporaryCache = Path.Combine("cache", "game");
            var platform = new FakePlatform(isAndroid: false, internalCache: InternalCache, temporaryCache: temporaryCache);

            var root = UnityTempFileManager.ResolveRootPath(platform);

            Assert.AreEqual(Path.Combine(temporaryCache, "TurboHTTP", "audio"), root);
            Assert.AreEqual(0, platform.InternalCacheQueries, "JNI is only queried in Android players");
        }

        [Test]
        public void ResolveRootPath_DefaultPlatform_IsInternalCacheOnAndroidPlayersElseTemporaryCachePath()
        {
            var platform = UnityTempRootPlatform.Instance;
            var isAndroidPlayer = Application.platform == RuntimePlatform.Android;
            Assert.AreEqual(isAndroidPlayer, platform.IsAndroidPlayer);
            var expected = isAndroidPlayer
                ? platform.GetAndroidInternalCacheDirectory()
                : Application.temporaryCachePath;
            Assert.IsFalse(string.IsNullOrEmpty(expected), "the platform returned no cache directory");

            var root = UnityTempFileManager.ResolveRootPath(platform);

            Assert.AreEqual(Path.Combine(expected, "TurboHTTP", "audio"), root);
        }

        private sealed class FakePlatform : ITempRootPlatform
        {
            private readonly string _internalCache;
            private readonly string _temporaryCache;

            public FakePlatform(bool isAndroid, string internalCache, string temporaryCache)
            {
                IsAndroidPlayer = isAndroid;
                _internalCache = internalCache;
                _temporaryCache = temporaryCache;
            }

            public bool IsAndroidPlayer { get; }
            public Exception Failure { get; set; }
            public int InternalCacheQueries { get; private set; }
            public int TemporaryCacheQueries { get; private set; }

            public string GetAndroidInternalCacheDirectory()
            {
                InternalCacheQueries++;
                if (Failure != null)
                    throw Failure;
                return _internalCache;
            }

            public string GetTemporaryCachePath()
            {
                TemporaryCacheQueries++;
                return _temporaryCache;
            }
        }
    }
}
