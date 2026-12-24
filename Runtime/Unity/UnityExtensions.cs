using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using UnityEngine;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Unity-specific convenience APIs for client setup and file download targets.
    /// </summary>
    public static class UnityExtensions
    {
        /// <summary>
        /// Downloads content into Application.persistentDataPath using a validated relative path.
        /// </summary>
        /// <remarks>
        /// The body is streamed to a temporary sibling file and then promoted (an atomic replace where the
        /// platform supports one, see <see cref="UnityAtomicWriteOptions.RequireAtomicReplace"/>), so it is
        /// not limited by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 mismatch
        /// throws <see cref="UHttpChecksumException"/>, a payload rejected by a custom validator throws
        /// <see cref="UHttpException"/> (both <see cref="UHttpErrorType.Unknown"/>), and the destination
        /// stays untouched. There is no resume; an interrupted download starts over. For a download that
        /// resumes, use <c>FileDownloader</c> in the <c>TurboHTTP.Files</c> module.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
        /// The Unity data directory is read on the main thread at startup (BeforeSceneLoad), so the
        /// helper may be called from any thread. Called off the main thread before that (or in Edit Mode
        /// before any main-thread call), it fails through the returned task with
        /// <see cref="InvalidOperationException"/>. An invalid <paramref name="relativePath"/> throws
        /// <see cref="ArgumentException"/> synchronously.
        /// </remarks>
        public static Task<string> DownloadToPersistentDataAsync(
            this UHttpClient client,
            string url,
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            PathSafety.ValidateRelativePath(relativePath, nameof(relativePath));
            return DownloadToUnityPathAsync(
                client,
                url,
                UnityDataRoot.PersistentData,
                relativePath,
                writeOptions: null,
                cancellationToken);
        }

        /// <summary>
        /// Downloads content into Application.persistentDataPath using optional atomic-write options.
        /// </summary>
        /// <remarks>
        /// The body is streamed to a temporary sibling file and then promoted (an atomic replace where the
        /// platform supports one, see <see cref="UnityAtomicWriteOptions.RequireAtomicReplace"/>), so it is
        /// not limited by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 mismatch
        /// throws <see cref="UHttpChecksumException"/>, a payload rejected by a custom validator throws
        /// <see cref="UHttpException"/> (both <see cref="UHttpErrorType.Unknown"/>), and the destination
        /// stays untouched. There is no resume; an interrupted download starts over. For a download that
        /// resumes, use <c>FileDownloader</c> in the <c>TurboHTTP.Files</c> module.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
        /// The Unity data directory is read on the main thread at startup (BeforeSceneLoad), so the
        /// helper may be called from any thread. Called off the main thread before that (or in Edit Mode
        /// before any main-thread call), it fails through the returned task with
        /// <see cref="InvalidOperationException"/>. An invalid <paramref name="relativePath"/> throws
        /// <see cref="ArgumentException"/> synchronously.
        /// </remarks>
        public static Task<string> DownloadToPersistentDataAsync(
            this UHttpClient client,
            string url,
            string relativePath,
            UnityAtomicWriteOptions writeOptions,
            CancellationToken cancellationToken = default)
        {
            PathSafety.ValidateRelativePath(relativePath, nameof(relativePath));
            return DownloadToUnityPathAsync(
                client,
                url,
                UnityDataRoot.PersistentData,
                relativePath,
                writeOptions,
                cancellationToken);
        }

        /// <summary>
        /// Downloads content into Application.temporaryCachePath using a validated relative path.
        /// </summary>
        /// <remarks>
        /// The body is streamed to a temporary sibling file and then promoted (an atomic replace where the
        /// platform supports one, see <see cref="UnityAtomicWriteOptions.RequireAtomicReplace"/>), so it is
        /// not limited by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 mismatch
        /// throws <see cref="UHttpChecksumException"/>, a payload rejected by a custom validator throws
        /// <see cref="UHttpException"/> (both <see cref="UHttpErrorType.Unknown"/>), and the destination
        /// stays untouched. There is no resume; an interrupted download starts over. For a download that
        /// resumes, use <c>FileDownloader</c> in the <c>TurboHTTP.Files</c> module.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
        /// The Unity data directory is read on the main thread at startup (BeforeSceneLoad), so the
        /// helper may be called from any thread. Called off the main thread before that (or in Edit Mode
        /// before any main-thread call), it fails through the returned task with
        /// <see cref="InvalidOperationException"/>. An invalid <paramref name="relativePath"/> throws
        /// <see cref="ArgumentException"/> synchronously.
        /// </remarks>
        public static Task<string> DownloadToTempCacheAsync(
            this UHttpClient client,
            string url,
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            PathSafety.ValidateRelativePath(relativePath, nameof(relativePath));
            return DownloadToUnityPathAsync(
                client,
                url,
                UnityDataRoot.TemporaryCache,
                relativePath,
                writeOptions: null,
                cancellationToken);
        }

        /// <summary>
        /// Downloads content into Application.temporaryCachePath using optional atomic-write options.
        /// </summary>
        /// <remarks>
        /// The body is streamed to a temporary sibling file and then promoted (an atomic replace where the
        /// platform supports one, see <see cref="UnityAtomicWriteOptions.RequireAtomicReplace"/>), so it is
        /// not limited by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 mismatch
        /// throws <see cref="UHttpChecksumException"/>, a payload rejected by a custom validator throws
        /// <see cref="UHttpException"/> (both <see cref="UHttpErrorType.Unknown"/>), and the destination
        /// stays untouched. There is no resume; an interrupted download starts over. For a download that
        /// resumes, use <c>FileDownloader</c> in the <c>TurboHTTP.Files</c> module.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
        /// The Unity data directory is read on the main thread at startup (BeforeSceneLoad), so the
        /// helper may be called from any thread. Called off the main thread before that (or in Edit Mode
        /// before any main-thread call), it fails through the returned task with
        /// <see cref="InvalidOperationException"/>. An invalid <paramref name="relativePath"/> throws
        /// <see cref="ArgumentException"/> synchronously.
        /// </remarks>
        public static Task<string> DownloadToTempCacheAsync(
            this UHttpClient client,
            string url,
            string relativePath,
            UnityAtomicWriteOptions writeOptions,
            CancellationToken cancellationToken = default)
        {
            PathSafety.ValidateRelativePath(relativePath, nameof(relativePath));
            return DownloadToUnityPathAsync(
                client,
                url,
                UnityDataRoot.TemporaryCache,
                relativePath,
                writeOptions,
                cancellationToken);
        }

        /// <summary>
        /// Creates a UHttpClient with Unity-friendly defaults and optional overrides.
        /// </summary>
        public static UHttpClient CreateUnityClient(Action<UHttpClientOptions> configure = null)
        {
            var options = new UHttpClientOptions();
            options.DefaultHeaders.Set("User-Agent", BuildDefaultUserAgent());

            configure?.Invoke(options);

            return new UHttpClient(options);
        }

        private static async Task<string> DownloadToUnityPathAsync(
            UHttpClient client,
            string url,
            UnityDataRoot root,
            string relativePath,
            UnityAtomicWriteOptions writeOptions,
            CancellationToken cancellationToken)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("URL cannot be null or empty.", nameof(url));
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new ArgumentException("Path cannot be null or empty.", nameof(relativePath));

            // Resolved inside the task (#1002): a failure here faults the returned task.
            var rootPath = ResolveDataRoot(root);
            if (string.IsNullOrWhiteSpace(rootPath))
                throw new InvalidOperationException("Unity data path is unavailable.");

            var resolvedPath = PathSafety.ResolvePathWithinRoot(
                rootPath,
                relativePath,
                nameof(relativePath));

            // Read before the send: GetOptionsSnapshot() throws once the client is disposed, and a client
            // disposed while the response arrives must not turn into a different failure here.
            var maxValidatorBytes = client.GetOptionsSnapshot().MaxBufferedResponseBodySize;

            // Stream the body to disk (#1003): no buffered collection, so the download is not
            // capped by MaxBufferedResponseBodySize and never holds the whole body in memory.
            using var response = await client.Get(url).SendStreamingAsync(cancellationToken).ConfigureAwait(false);
            EnsureSuccessStatusCode(response);
            cancellationToken.ThrowIfCancellationRequested();

            await PathSafety.WriteAtomicFromStreamAsync(
                    rootPath,
                    resolvedPath,
                    response.Body,
                    writeOptions,
                    maxValidatorBytes,
                    cancellationToken)
                .ConfigureAwait(false);

            return resolvedPath;
        }

        private enum UnityDataRoot
        {
            PersistentData,
            TemporaryCache
        }

        // Application.persistentDataPath and temporaryCachePath are main-thread only (#1002); the
        // helpers may run on any thread, so both are read once on the main thread at startup.
        // Volatile: written on the main thread, read on any thread (ARM64 / IL2CPP memory model).
        private static string s_persistentDataPath;
        private static string s_temporaryCachePath;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void CacheDataPaths()
        {
            Volatile.Write(ref s_persistentDataPath, Application.persistentDataPath);
            Volatile.Write(ref s_temporaryCachePath, Application.temporaryCachePath);
        }

        // Test seams: the cached roots (null = not cached yet).
        internal static string CachedPersistentDataPath
        {
            get => Volatile.Read(ref s_persistentDataPath);
            set => Volatile.Write(ref s_persistentDataPath, value);
        }

        internal static string CachedTemporaryCachePath
        {
            get => Volatile.Read(ref s_temporaryCachePath);
            set => Volatile.Write(ref s_temporaryCachePath, value);
        }

        // Before the startup cache (Edit Mode, or a call ahead of BeforeSceneLoad) the root is read
        // lazily on the main thread; off it, nothing is read and the caller gets a clear error.
        private static string ResolveDataRoot(UnityDataRoot root)
        {
            var persistent = root == UnityDataRoot.PersistentData;
            var cached = persistent ? CachedPersistentDataPath : CachedTemporaryCachePath;
            if (cached != null)
                return cached;

            if (!MainThreadDispatcher.IsMainThread())
            {
                throw new InvalidOperationException(
                    "The Unity " + (persistent ? "persistentDataPath" : "temporaryCachePath") +
                    " is not cached yet and can only be read on the Unity main thread. It is cached at " +
                    "startup (BeforeSceneLoad); call this helper from the main thread before then.");
            }

            if (persistent)
            {
                cached = Application.persistentDataPath;
                CachedPersistentDataPath = cached;
            }
            else
            {
                cached = Application.temporaryCachePath;
                CachedTemporaryCachePath = cached;
            }

            return cached;
        }

        private static string BuildDefaultUserAgent()
        {
            return ProtocolDefaults.UserAgentProduct + " Unity/" + Application.unityVersion + " " + Application.platform;
        }

        private static void EnsureSuccessStatusCode(UHttpStreamingResponse response)
        {
            var status = (int)response.StatusCode;
            if (status >= 200 && status < 300)
                return;

            // Same error as UHttpResponse.EnsureSuccessStatusCode on the buffered path.
            throw new UHttpException(new UHttpError(
                UHttpErrorType.HttpError,
                $"HTTP request failed with status {status} {response.StatusCode}",
                statusCode: response.StatusCode));
        }
    }
}
