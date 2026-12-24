using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Worker-thread audio decoder contract.
    /// </summary>
    public interface IAudioDecoder
    {
        string Id { get; }

        bool CanDecode(string contentType, string fileExtension);

        /// <summary>
        /// Decodes one payload. TurboHTTP calls this on a thread-pool thread, so it must not use Unity
        /// APIs that need the main thread. <paramref name="encodedBytes"/> may alias a pooled buffer:
        /// do not read it after the returned task has completed.
        /// </summary>
        Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken);

        Task WarmupAsync(CancellationToken cancellationToken = default);
    }
}
