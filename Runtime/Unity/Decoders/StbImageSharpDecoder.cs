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

        public string Id => "stbimagesharp";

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

        public Task WarmupAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
