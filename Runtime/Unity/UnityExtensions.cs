using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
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
        /// The body is streamed to a temporary sibling file and promoted atomically, so it is not limited
        /// by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 or integrity mismatch
        /// throws <see cref="UHttpException"/> (<see cref="UHttpErrorType.Unknown"/>) and leaves the
        /// destination untouched. There is no resume; an interrupted download starts over.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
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
                Application.persistentDataPath,
                relativePath,
                writeOptions: null,
                cancellationToken);
        }

        /// <summary>
        /// Downloads content into Application.persistentDataPath using optional atomic-write options.
        /// </summary>
        /// <remarks>
        /// The body is streamed to a temporary sibling file and promoted atomically, so it is not limited
        /// by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 or integrity mismatch
        /// throws <see cref="UHttpException"/> (<see cref="UHttpErrorType.Unknown"/>) and leaves the
        /// destination untouched. There is no resume; an interrupted download starts over.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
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
                Application.persistentDataPath,
                relativePath,
                writeOptions,
                cancellationToken);
        }

        /// <summary>
        /// Downloads content into Application.temporaryCachePath using a validated relative path.
        /// </summary>
        /// <remarks>
        /// The body is streamed to a temporary sibling file and promoted atomically, so it is not limited
        /// by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 or integrity mismatch
        /// throws <see cref="UHttpException"/> (<see cref="UHttpErrorType.Unknown"/>) and leaves the
        /// destination untouched. There is no resume; an interrupted download starts over.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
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
                Application.temporaryCachePath,
                relativePath,
                writeOptions: null,
                cancellationToken);
        }

        /// <summary>
        /// Downloads content into Application.temporaryCachePath using optional atomic-write options.
        /// </summary>
        /// <remarks>
        /// The body is streamed to a temporary sibling file and promoted atomically, so it is not limited
        /// by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>. A SHA-256 or integrity mismatch
        /// throws <see cref="UHttpException"/> (<see cref="UHttpErrorType.Unknown"/>) and leaves the
        /// destination untouched. There is no resume; an interrupted download starts over.
        /// The client's request timeout covers only the time until the response headers arrive; the
        /// body is not bounded by it, so bound a long or possibly stalled body with
        /// <paramref name="cancellationToken"/>.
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
                Application.temporaryCachePath,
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
            string rootPath,
            string relativePath,
            UnityAtomicWriteOptions writeOptions,
            CancellationToken cancellationToken)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("URL cannot be null or empty.", nameof(url));
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new ArgumentException("Path cannot be null or empty.", nameof(relativePath));
            if (string.IsNullOrWhiteSpace(rootPath))
                throw new InvalidOperationException("Unity data path is unavailable.");

            var resolvedPath = PathSafety.ResolvePathWithinRoot(
                rootPath,
                relativePath,
                nameof(relativePath));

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
                    client.ClientOptions.MaxBufferedResponseBodySize,
                    cancellationToken)
                .ConfigureAwait(false);

            return resolvedPath;
        }

        private static string BuildDefaultUserAgent()
        {
            return "TurboHTTP/1.0 Unity/" + Application.unityVersion + " " + Application.platform;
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
