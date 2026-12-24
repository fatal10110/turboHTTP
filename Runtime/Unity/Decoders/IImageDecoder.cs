using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Worker-thread image decoder contract.
    /// </summary>
    /// <remarks>
    /// <see cref="TextureOptions.MaxPixels"/> (on by default) reads the pixel count from a PNG or
    /// JPEG header before any decoder runs and rejects payloads whose header it cannot read. A
    /// decoder for another format therefore only receives payloads when the caller sets
    /// <c>MaxPixels = null</c>; it should then bound the decoded size itself.
    /// </remarks>
    public interface IImageDecoder
    {
        /// <summary>Short, stable name of the decoder. TurboHTTP uses it in log messages.</summary>
        string Id { get; }

        /// <summary>
        /// Whether this decoder accepts a payload. Called under the registry lock on the resolving thread, so
        /// return quickly and do not block.
        /// </summary>
        /// <param name="contentType">The <c>Content-Type</c> value, parameters included; may be null.</param>
        /// <param name="fileExtension">The extension with its leading dot, or an empty string when unknown.</param>
        /// <returns>
        /// <see langword="true"/> to receive the payload; the first registered decoder that accepts it wins.
        /// </returns>
        bool CanDecode(string contentType, string fileExtension);

        /// <summary>
        /// Decodes one payload. TurboHTTP calls this on a thread-pool thread, so it must not use Unity
        /// APIs that need the main thread. <paramref name="encodedBytes"/> may alias a pooled buffer:
        /// do not read it after the returned task has completed.
        /// </summary>
        Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken);

        /// <summary>
        /// Prepares the decoder ahead of its first decode, for example by building tables. Called only by
        /// <see cref="DecoderRegistry.WarmupImageDecodersAsync"/>; a failure is logged and the decoder stays
        /// registered.
        /// </summary>
        /// <param name="cancellationToken">Cancels the warmup.</param>
        Task WarmupAsync(CancellationToken cancellationToken = default);
    }
}
