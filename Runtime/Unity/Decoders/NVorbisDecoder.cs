using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Placeholder for an OGG/Vorbis managed decoder based on NVorbis. It cannot decode:
    /// <see cref="DecodeAsync"/> always throws <see cref="NotSupportedException"/>, with or without the
    /// TURBOHTTP_NVORBIS scripting define, so <see cref="DecoderRegistry"/> does not register it (#158).
    /// The working adapter is tracked in #1778.
    /// </summary>
    public sealed class NVorbisDecoder : IAudioDecoder
    {
#if TURBOHTTP_NVORBIS
        private static readonly bool ProviderAvailable = true;
#else
        private static readonly bool ProviderAvailable = false;
#endif

        /// <summary>Always <c>"nvorbis"</c>.</summary>
        public string Id => "nvorbis";

        /// <summary>
        /// Always <see langword="false"/> without the TURBOHTTP_NVORBIS define; with it, whether the payload is OGG
        /// by content type or extension.
        /// </summary>
        /// <param name="contentType">The <c>Content-Type</c> value, parameters included; may be null.</param>
        /// <param name="fileExtension">The extension with its leading dot, or an empty string when unknown.</param>
        public bool CanDecode(string contentType, string fileExtension)
        {
            if (!ProviderAvailable)
                return false;

            if (!string.IsNullOrWhiteSpace(contentType) &&
                (contentType.IndexOf("audio/ogg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 contentType.IndexOf("application/ogg", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return true;
            }

            return string.Equals(fileExtension, ".ogg", StringComparison.OrdinalIgnoreCase);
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
                    "Managed OGG decode requires NVorbis provider, which is not installed in this build.");
            }

            throw new NotSupportedException(
                "Managed OGG decoder adapter is not wired in this build.");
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
