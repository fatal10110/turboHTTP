using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Placeholder for an MP3 managed decoder based on NLayer. It cannot decode:
    /// <see cref="DecodeAsync"/> always throws <see cref="NotSupportedException"/>, with or without the
    /// TURBOHTTP_NLAYER scripting define, so <see cref="DecoderRegistry"/> does not register it (#158).
    /// The working adapter is tracked in #1779.
    /// </summary>
    public sealed class NLayerMp3Decoder : IAudioDecoder
    {
#if TURBOHTTP_NLAYER
        private static readonly bool ProviderAvailable = true;
#else
        private static readonly bool ProviderAvailable = false;
#endif

        /// <summary>Always <c>"nlayer"</c>.</summary>
        public string Id => "nlayer";

        /// <summary>
        /// Always <see langword="false"/> without the TURBOHTTP_NLAYER define; with it, whether the payload is MP3
        /// by content type or extension.
        /// </summary>
        /// <param name="contentType">The <c>Content-Type</c> value, parameters included; may be null.</param>
        /// <param name="fileExtension">The extension with its leading dot, or an empty string when unknown.</param>
        public bool CanDecode(string contentType, string fileExtension)
        {
            if (!ProviderAvailable)
                return false;

            if (!string.IsNullOrWhiteSpace(contentType) &&
                (contentType.IndexOf("audio/mpeg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 contentType.IndexOf("audio/mp3", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            return string.Equals(fileExtension, ".mp3", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Always throws: the adapter is not implemented.
        /// </summary>
        /// <param name="encodedBytes">Not read.</param>
        /// <param name="cancellationToken">Checked before the method throws.</param>
        /// <returns>Never returns.</returns>
        /// <exception cref="NotSupportedException">Always, unless the token is canceled.</exception>
        /// <exception cref="OperationCanceledException">The token is already canceled.</exception>
        public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ProviderAvailable)
            {
                throw new NotSupportedException(
                    "Managed MP3 decode requires NLayer provider, which is not installed in this build.");
            }

            throw new NotSupportedException(
                "Managed MP3 decoder adapter is not wired in this build.");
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
