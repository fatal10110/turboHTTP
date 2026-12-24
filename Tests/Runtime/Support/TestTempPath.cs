using System;
using System.IO;
using TurboHTTP.Unity;
using UnityEngine;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// Root for the files tests write (#321). In the Editor it is <see cref="Path.GetTempPath"/>;
    /// in a player it is <see cref="Application.temporaryCachePath"/>, because an IL2CPP Android
    /// player's <see cref="Path.GetTempPath"/> is <c>/data/local/tmp</c>, which an app cannot write.
    /// Use it instead of <see cref="Path.GetTempPath"/> in every runtime test.
    /// </summary>
    /// <remarks>
    /// <see cref="Application.temporaryCachePath"/> may only be read on the Unity main thread. A
    /// player reads it once at startup (<see cref="Prime"/>); a first read from a worker thread
    /// before that falls back to <see cref="Path.GetTempPath"/>, which the device runner points at
    /// the same cache directory (<c>TMPDIR</c>).
    /// The root is a full path in the platform's own form (<see cref="Path.GetFullPath"/>): a Windows
    /// player's <see cref="Application.temporaryCachePath"/> uses '/' separators, while the paths
    /// <c>FileDownloader</c> and other code under test return are normalized to '\' (#1219).
    /// </remarks>
    internal static class TestTempPath
    {
        private static string _root;

        /// <summary>The directory test files go under; it exists.</summary>
        public static string Root
        {
            get
            {
                var root = System.Threading.Volatile.Read(ref _root);
                if (root != null)
                    return root;

                root = Resolve();
                System.Threading.Interlocked.CompareExchange(ref _root, root, null);
                return System.Threading.Volatile.Read(ref _root);
            }
        }

        /// <summary>Creates and returns a new, empty, uniquely named directory under <see cref="Root"/>.</summary>
        public static string NewDirectory(string prefix)
        {
            var path = Path.Combine(Root, prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        /// <summary>
        /// Creates and returns a new, empty, uniquely named directory for tests that create symbolic links:
        /// in the app-internal cache on Android players, under <see cref="Root"/> everywhere else. On Android
        /// <see cref="Root"/> is external storage, where symlink(2) is refused (#1519).
        /// </summary>
        public static string NewLinkDirectory(string prefix)
        {
            var path = Path.Combine(
                ResolveLinkRoot(UnityTempRootPlatform.Instance), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        /// <summary>
        /// The parent of <see cref="NewLinkDirectory"/>. A failed Android lookup throws instead of falling
        /// back to <see cref="Root"/>, where the link tests would fail with an errno that hides the cause.
        /// </summary>
        internal static string ResolveLinkRoot(ITempRootPlatform platform)
        {
            if (!platform.IsAndroidPlayer)
                return Root;

            var cache = platform.GetAndroidInternalCacheDirectory();
            if (string.IsNullOrEmpty(cache))
                throw new InvalidOperationException("The Android app-internal cache directory (getCacheDir) is unavailable.");

            return Path.GetFullPath(cache);
        }

#if !UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Prime()
        {
            _ = Root;
        }
#endif

        private static string Resolve()
        {
#if UNITY_EDITOR
            return Path.GetTempPath();
#else
            string cache = null;
            try
            {
                cache = Application.temporaryCachePath;
            }
            catch (Exception)
            {
                // Read off the main thread before Prime ran: use the process temp directory.
            }

            if (string.IsNullOrEmpty(cache))
                return Path.GetTempPath();

            Directory.CreateDirectory(cache);
            return Path.GetFullPath(cache);
#endif
        }
    }
}
