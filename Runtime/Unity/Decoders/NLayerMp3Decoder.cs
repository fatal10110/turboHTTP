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

        public string Id => "nlayer";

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

        public Task WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
