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

        public string Id => "nvorbis";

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

        public Task WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
