using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Placeholder for a PNG/JPEG managed decoder based on StbImageSharp. It cannot decode:
    /// <see cref="DecodeAsync"/> always throws <see cref="NotSupportedException"/>, with or without the
    /// TURBOHTTP_STBIMAGESHARP scripting define, so <see cref="DecoderRegistry"/> does not register it (#158).
    /// The working adapter is tracked in #1777.
    /// </summary>
    public sealed class StbImageSharpDecoder : IImageDecoder
    {
#if TURBOHTTP_STBIMAGESHARP
        private static readonly bool ProviderAvailable = true;
#else
        private static readonly bool ProviderAvailable = false;
#endif

        /// <summary>Always <c>"stbimagesharp"</c>.</summary>
        public string Id => "stbimagesharp";

        /// <summary>
        /// Always <see langword="false"/> without the TURBOHTTP_STBIMAGESHARP define; with it, whether the payload
        /// is PNG or JPEG by content type or extension.
        /// </summary>
        /// <param name="contentType">The <c>Content-Type</c> value, parameters included; may be null.</param>
        /// <param name="fileExtension">The extension with its leading dot, or an empty string when unknown.</param>
        public bool CanDecode(string contentType, string fileExtension)
        {
            if (!ProviderAvailable)
                return false;

            if (!string.IsNullOrWhiteSpace(contentType))
            {
                if (contentType.IndexOf("image/png", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    contentType.IndexOf("image/jpeg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    contentType.IndexOf("image/jpg", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            if (string.IsNullOrWhiteSpace(fileExtension))
                return false;

            return string.Equals(fileExtension, ".png", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(fileExtension, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(fileExtension, ".jpeg", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Always throws: the adapter is not implemented.
        /// </summary>
        /// <param name="encodedBytes">Not read.</param>
        /// <param name="cancellationToken">Checked before the method throws.</param>
        /// <returns>Never returns.</returns>
        /// <exception cref="NotSupportedException">Always, unless the token is canceled.</exception>
        /// <exception cref="OperationCanceledException">The token is already canceled.</exception>
        public Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ProviderAvailable)
            {
                throw new NotSupportedException(
                    "Managed image decode requires StbImageSharp provider, which is not installed in this build.");
            }

            throw new NotSupportedException(
                "Managed image decode provider adapter is not wired in this build.");
        }

        /// <summary>
        /// Nothing to warm up: returns a completed task.
        /// </summary>
        /// <param name="cancellationToken">Checked once.</param>
        /// <exception cref="OperationCanceledException">The token is already canceled.</exception>
        public Task WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
