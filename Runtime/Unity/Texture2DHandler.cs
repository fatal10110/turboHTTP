#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Unity.Decoders;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Options for texture decode behavior.
    /// </summary>
    public sealed class TextureOptions
    {
        /// <summary>
        /// Keeps the pixel data in CPU memory after the upload, so scripts can read it
        /// (<c>Texture2D.isReadable</c>). Default <see langword="false"/>, which frees that copy.
        /// </summary>
        public bool Readable { get; set; }

        /// <summary>
        /// Creates the texture with a full mip chain, which takes about a third more memory. Default
        /// <see langword="true"/>.
        /// </summary>
        public bool MipMaps { get; set; } = true;

        /// <summary>
        /// Treats the pixels as linear data, for example a normal map or mask. Default <see langword="false"/>:
        /// sRGB color.
        /// </summary>
        public bool Linear { get; set; }

        /// <summary>
        /// Initial Texture2D construction format. Unity's Texture2D.LoadImage may replace
        /// the underlying texture data format during decode.
        /// </summary>
        public TextureFormat Format { get; set; } = TextureFormat.RGBA32;

        /// <summary>
        /// When true, Content-Type must start with image/.
        /// Set false for non-compliant APIs.
        /// </summary>
        public bool ValidateImageContentType { get; set; } = true;

        /// <summary>
        /// Default for <see cref="MaxBodyBytes"/>: 64 MiB.
        /// </summary>
        public const long DefaultMaxSourceBytes = 64L * 1024 * 1024;

        /// <summary>
        /// Default for <see cref="MaxPixels"/>: 4096 x 4096 pixels (64 MiB as RGBA32).
        /// </summary>
        public const long DefaultMaxPixels = 4096L * 4096;

        private long? _maxSourceBytes = DefaultMaxSourceBytes;

        /// <summary>
        /// Maximum encoded payload size in bytes, checked against <c>Content-Length</c> and the
        /// body before decode. Defaults to <see cref="DefaultMaxSourceBytes"/>; <c>null</c> removes
        /// the limit (the client's buffered-body limit still applies). The obsolete
        /// <see cref="MaxSourceBytes"/> alias reads and writes the same value.
        /// </summary>
        public long? MaxBodyBytes
        {
            get => _maxSourceBytes;
            set => _maxSourceBytes = value;
        }

        /// <summary>
        /// Maximum encoded payload size in bytes, checked against <c>Content-Length</c> and the
        /// body before decode. Defaults to <see cref="DefaultMaxSourceBytes"/>; <c>null</c> removes
        /// the limit (the client's buffered-body limit still applies). Alias of
        /// <see cref="MaxBodyBytes"/>: both read and write the same value, so the last assignment
        /// wins. Obsolete (#997): use <see cref="MaxBodyBytes"/>.
        /// </summary>
        [Obsolete("Use MaxBodyBytes. MaxSourceBytes is an alias of the same limit and will be removed in a future release.")]
        public long? MaxSourceBytes
        {
            get => _maxSourceBytes;
            set => _maxSourceBytes = value;
        }

        /// <summary>
        /// Maximum decoded pixel count (width * height). Defaults to <see cref="DefaultMaxPixels"/>.
        /// The PNG or JPEG header dimensions are checked before any decode allocates the image;
        /// while a limit is set, a payload whose dimensions cannot be read from a PNG or JPEG
        /// header is rejected (fails closed). The decoded size is checked again after decode.
        /// <c>null</c> removes the limit and the header requirement.
        /// </summary>
        /// <remarks>
        /// A custom <see cref="Decoders.IImageDecoder"/> for a format other than PNG or JPEG
        /// (registered with <see cref="Decoders.DecoderRegistry.RegisterImageDecoder"/>) never
        /// receives its payload while a limit is set, because the header check rejects it first.
        /// Such a decoder needs <c>MaxPixels = null</c> and its own decoded-size bound.
        /// </remarks>
        public long? MaxPixels { get; set; } = DefaultMaxPixels;

        /// <summary>
        /// Legacy: max concurrent decode workers for scheduler configuration. A non-default value
        /// seeds <see cref="TextureDecodeScheduler.Shared"/> only while the scheduler still has its
        /// defaults; a request whose value differs from the active configuration is not applied
        /// and logs a warning. Obsolete (#997): configure the scheduler once at startup with
        /// <see cref="TextureDecodeScheduler.Configure(TextureDecodeSchedulerOptions)"/>.
        /// </summary>
        [Obsolete("Configure TextureDecodeScheduler.Shared at startup instead. A per-request value only seeds the shared scheduler while it has its defaults; this option will be removed in a future release.")]
        public int MaxConcurrentDecodes { get; set; } =
            Texture2DHandler.DefaultSchedulerMaxConcurrentDecodes;

        /// <summary>
        /// Legacy: max queued decode requests for scheduler configuration, applied like
        /// <see cref="MaxConcurrentDecodes"/>. Obsolete (#997): configure the scheduler once at
        /// startup with <see cref="TextureDecodeScheduler.Configure(TextureDecodeSchedulerOptions)"/>.
        /// </summary>
        [Obsolete("Configure TextureDecodeScheduler.Shared at startup instead. A per-request value only seeds the shared scheduler while it has its defaults; this option will be removed in a future release.")]
        public int MaxQueuedDecodes { get; set; } =
            Texture2DHandler.DefaultSchedulerMaxQueuedDecodes;

        /// <summary>
        /// Decodes on a thread-pool thread when a custom image decoder of
        /// <see cref="Decoders.DecoderRegistry"/> accepts the payload. There is no built-in managed
        /// image decoder: without a custom one the image is decoded by Unity on the main thread (#158).
        /// </summary>
        public bool EnableThreadedDecode { get; set; }

        /// <summary>
        /// Minimum payload size (bytes) before threaded decode is considered.
        /// </summary>
        public int ThreadedDecodeMinBytes { get; set; } = 256 * 1024;

        /// <summary>
        /// Minimum pixel count before threaded decode is considered.
        /// </summary>
        public int ThreadedDecodeMinPixels { get; set; } = 1024 * 1024;

        /// <summary>
        /// Optional warmup for managed image decoder providers.
        /// </summary>
        public bool WarmupManagedDecoders { get; set; }

        internal long? EffectiveMaxSourceBytes => _maxSourceBytes;
    }

    /// <summary>
    /// Unity image helpers for <see cref="UHttpResponse"/> and <see cref="UHttpClient"/>.
    /// </summary>
    /// <remarks>
    /// Decode uses synchronous Texture2D.LoadImage on the main thread by default.
    /// The async path uses a bounded scheduler and optional managed threaded decode fallback.
    /// Caller owns returned Texture2D/Sprite and must destroy it.
    /// </remarks>
    public static class Texture2DHandler
    {
        internal const int DefaultSchedulerMaxConcurrentDecodes = 2;
        internal const int DefaultSchedulerMaxQueuedDecodes = 128;

        // Signature(8), then the IHDR chunk up to its height: length(4) "IHDR" width(4) height(4).
        private const int PngHeaderLength = 24;

        private static int _legacySchedulerOptionWarningIssued;

        // Last legacy (MaxConcurrentDecodes, MaxQueuedDecodes) pair that was not applied and
        // warned about, packed into one long so a loop with the same options warns once (#997).
        private static long _lastIgnoredLegacySchedulerOptions = -1;

        // Internal for tests.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStaticState()
        {
            Interlocked.Exchange(ref _legacySchedulerOptionWarningIssued, 0);
            Interlocked.Exchange(ref _lastIgnoredLegacySchedulerOptions, -1);
        }

        /// <summary>
        /// Converts response bytes into a Texture2D.
        /// </summary>
        /// <remarks>
        /// This synchronous API is main-thread only and blocks until work completes.
        /// Prefer <see cref="GetTextureAsync(UHttpClient, string, TextureOptions, CancellationToken)"/>
        /// when calling from worker-thread contexts.
        /// </remarks>
        public static Texture2D AsTexture2D(this UHttpResponse response, TextureOptions options = null)
        {
            var decodeInput = PrepareDecodeInput(response, options);
            return MainThreadDispatcher.Execute(() => DecodeTexture(decodeInput));
        }

        /// <summary>
        /// Downloads an image and decodes it into Texture2D.
        /// </summary>
        public static Task<Texture2D> GetTextureAsync(
            this UHttpClient client,
            string url,
            TextureOptions options = null,
            CancellationToken cancellationToken = default)
        {
            return DownloadAndDecodeAsync(client, url, options, spriteCreation: null, cancellationToken);
        }

        /// <summary>
        /// Downloads and decodes an image through the decode scheduler. With
        /// <paramref name="spriteCreation"/>, the sprite is created inside the same scheduler slot,
        /// after the texture, and stored in <see cref="SpriteCreation.Sprite"/> (#1422).
        /// </summary>
        private static async Task<Texture2D> DownloadAndDecodeAsync(
            UHttpClient client,
            string url,
            TextureOptions options,
            SpriteCreation spriteCreation,
            CancellationToken cancellationToken)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("URL cannot be null or empty.", nameof(url));

            // Invalid options fail before the request is sent, not after the download (#993).
            options ??= new TextureOptions();
            ValidateOptions(options);

            // The first dispatch comes from the thread that completes the download (#965).
            MainThreadDispatcher.EnsureCreatedByMainThreadCaller();

            var response = await client
                .Get(url)
                .WithHeader("Accept", "image/*")
                .SendBufferedAsync(cancellationToken)
                .ConfigureAwait(false);

            return await DecodeAndReleaseAsync(response, options, spriteCreation, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Decodes <paramref name="response"/> through the decode scheduler and disposes it, on every
        /// path. The response is released before the decode is queued: a queued decode holds one array
        /// of the encoded size, not the pooled body as well (#998). Internal for tests.
        /// </summary>
        internal static async Task<Texture2D> DecodeAndReleaseAsync(
            UHttpResponse response,
            TextureOptions options,
            SpriteCreation spriteCreation,
            CancellationToken cancellationToken)
        {
            DecodeInput decodeInput;
            using (response)
            {
                response.EnsureSuccessStatusCode();
                cancellationToken.ThrowIfCancellationRequested();
                decodeInput = PrepareDecodeInput(response, options, outlivesResponse: true);
            }

            if (decodeInput.Options.WarmupManagedDecoders)
            {
                await TextureDecodeScheduler.Shared
                    .WarmupAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            var scheduled = await TextureDecodeScheduler.Shared
                .ScheduleAsync(
                    token => spriteCreation == null
                        ? DecodeScheduledAsync(decodeInput, token)
                        : DecodeScheduledWithSpriteAsync(decodeInput, spriteCreation, token),
                    cancellationToken)
                .ConfigureAwait(false);

            return scheduled.Texture;
        }

        /// <summary>
        /// Creates a sprite from a texture on the main thread.
        /// </summary>
        /// <remarks>
        /// This synchronous API is main-thread only and blocks until work completes.
        /// Prefer <see cref="GetSpriteAsync(UHttpClient, string, TextureOptions, Vector2?, float, CancellationToken)"/>
        /// when calling from worker-thread contexts.
        /// </remarks>
        public static Sprite AsSprite(this Texture2D texture, Vector2? pivot = null, float pixelsPerUnit = 100f)
        {
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            ValidatePixelsPerUnit(pixelsPerUnit);

            return MainThreadDispatcher.Execute(() => CreateSprite(texture, pivot, pixelsPerUnit));
        }

        /// <summary>
        /// Downloads an image and creates a sprite.
        /// </summary>
        /// <remarks>
        /// The sprite is created on the main thread inside the texture's decode scheduler slot, on the
        /// dispatcher's control lane: a full user lane does not fail a download that already decoded,
        /// and queued sprite creations stay within
        /// <see cref="TextureDecodeSchedulerOptions.MaxConcurrentDecodes"/> (#1422).
        /// </remarks>
        public static async Task<Sprite> GetSpriteAsync(
            this UHttpClient client,
            string url,
            TextureOptions options = null,
            Vector2? pivot = null,
            float pixelsPerUnit = 100f,
            CancellationToken cancellationToken = default)
        {
            // Before the download: GetTextureAsync validates the options the same way (#993).
            ValidatePixelsPerUnit(pixelsPerUnit);

            var spriteCreation = new SpriteCreation(t => CreateSprite(t, pivot, pixelsPerUnit));
            await DownloadAndDecodeAsync(client, url, options, spriteCreation, cancellationToken)
                .ConfigureAwait(false);

            // Written by the scheduled decode before it completed the awaited task.
            return spriteCreation.Sprite;
        }

        /// <summary>
        /// Creates a sprite over <paramref name="texture"/> on the main thread. The texture belongs to
        /// the sprite on success; on failure or cancellation nobody receives either object, so both
        /// are destroyed (#94). Queued work goes on the control lane, so the caller must bound how
        /// many are in flight: <see cref="GetSpriteAsync"/> calls it inside its decode scheduler slot (#1422).
        /// </summary>
        internal static async Task<Sprite> CreateSpriteOwningTextureAsync(
            Texture2D texture,
            Func<Texture2D, Sprite> createSprite,
            CancellationToken cancellationToken)
        {
            try
            {
                return await MainThreadDispatcher.ExecuteFinalizationAsync(
                    () => createSprite(texture),
                    UnityObjects.Destroy,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await DestroyOnMainThreadAsync(texture).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// The scheduled work of <see cref="GetSpriteAsync"/>: decodes the texture, then creates the
        /// sprite before the scheduler slot is released. On failure or cancellation of the sprite
        /// creation, <see cref="CreateSpriteOwningTextureAsync"/> destroys the texture and rethrows.
        /// </summary>
        private static async Task<Texture2D> DecodeScheduledWithSpriteAsync(
            DecodeInput decodeInput,
            SpriteCreation spriteCreation,
            CancellationToken cancellationToken)
        {
            var texture = await DecodeScheduledAsync(decodeInput, cancellationToken)
                .ConfigureAwait(false);

            spriteCreation.Sprite = await CreateSpriteOwningTextureAsync(
                texture,
                spriteCreation.Create,
                cancellationToken).ConfigureAwait(false);

            return texture;
        }

        private static Task<Texture2D> DecodeScheduledAsync(
            DecodeInput decodeInput,
            CancellationToken cancellationToken)
        {
            IImageDecoder managedDecoder = null;

            if (ShouldUseThreadedDecode(decodeInput))
            {
                if (!DecoderRegistry.TryResolveImageDecoder(
                        decodeInput.ContentType,
                        decodeInput.SourcePath,
                        out managedDecoder,
                        out var reason))
                {
                    Debug.LogWarning(
                        "[TurboHTTP] Threaded image decode unavailable (" + reason + "). " +
                        "Falling back to Unity Texture2D.LoadImage.");
                    managedDecoder = null;
                    decodeInput.LastDecodeFellBackToUnity = true;
                }
            }

            return DecodeAsync(managedDecoder, decodeInput.ContentType, decodeInput, cancellationToken);
        }

        /// <summary>
        /// Decodes through <paramref name="managedDecoder"/> when given, else (or when it fails with
        /// anything but a limit violation or cancellation) through <c>Texture2D.LoadImage</c>.
        /// Internal for tests.
        /// </summary>
        internal static async Task<Texture2D> DecodeAsync(
            IImageDecoder managedDecoder,
            string contentType,
            DecodeInput decodeInput,
            CancellationToken cancellationToken)
        {
            if (managedDecoder != null)
            {
                var threadedTexture = await TryThreadedDecodeAsync(
                    managedDecoder,
                    contentType,
                    decodeInput,
                    cancellationToken).ConfigureAwait(false);

                if (threadedTexture != null)
                {
                    decodeInput.LastDecodeUsedThreaded = true;
                    decodeInput.LastDecodeFellBackToUnity = false;
                    return threadedTexture;
                }

                decodeInput.LastDecodeFellBackToUnity = true;
            }

            decodeInput.LastDecodeUsedThreaded = false;

            // Control lane: a full user lane must not fail a download that already completed; the
            // decode scheduler bounds how many finalizations are in flight (#994).
            return await MainThreadDispatcher.ExecuteFinalizationAsync(
                () => DecodeTexture(decodeInput),
                UnityObjects.Destroy,
                cancellationToken).ConfigureAwait(false);
        }

        private static bool ShouldUseThreadedDecode(DecodeInput decodeInput)
        {
            var options = decodeInput.Options;
            if (!options.EnableThreadedDecode)
                return false;

            if (decodeInput.ImageBytes.Length < options.ThreadedDecodeMinBytes)
                return false;

            if (options.ThreadedDecodeMinPixels <= 0)
                return true;

            if (TryReadImageDimensions(decodeInput.ImageBytes, out var width, out var height))
            {
                var pixels = (long)width * height;
                return pixels >= options.ThreadedDecodeMinPixels;
            }

            return true;
        }

        private static async Task<Texture2D> TryThreadedDecodeAsync(
            IImageDecoder decoder,
            string contentType,
            DecodeInput decodeInput,
            CancellationToken cancellationToken)
        {
            try
            {
                // The registry's image decode limiter enforces the routing policy's
                // MaxImageDecodeConcurrency inside the scheduler slot (#960); the decode runs on a
                // thread-pool thread (#961).
                var decoded = await DecoderRegistry.DecodeImageAsync(
                        decoder,
                        decodeInput.ImageBytes,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (decodeInput.Options.MaxPixels.HasValue)
                {
                    var pixelCount = (long)decoded.Width * decoded.Height;
                    if (pixelCount > decodeInput.Options.MaxPixels.Value)
                    {
                        throw new TextureDecodeLimitException(
                            "Image exceeds configured MaxPixels limit after managed decode.");
                    }
                }

                return await MainThreadDispatcher.ExecuteFinalizationAsync(
                    () => CreateTextureFromDecodedImage(decoded, decodeInput.Options),
                    UnityObjects.Destroy,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (TextureDecodeLimitException)
            {
                // A limit violation is the image's, not the decoder's: a second decode through
                // LoadImage would allocate the same oversized image (#995).
                throw;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    "[TurboHTTP] Managed image decode failed and will fall back to Unity decode. " +
                    "ContentType='" +
                    contentType +
                    "', bytes=" +
                    decodeInput.ImageBytes.Length +
                    ". Error: " +
                    ex.Message);

                return null;
            }
        }

        private static Texture2D CreateTextureFromDecodedImage(DecodedImage decoded, TextureOptions options)
        {
            if (decoded == null) throw new ArgumentNullException(nameof(decoded));
            if (options == null) throw new ArgumentNullException(nameof(options));

            var texture = new Texture2D(
                width: decoded.Width,
                height: decoded.Height,
                textureFormat: TextureFormat.RGBA32,
                mipChain: options.MipMaps,
                linear: options.Linear);

            try
            {
                // Level 0 only: the decoder returns the base image, and Apply generates the other
                // levels. LoadRawTextureData expects the whole mip chain, so with MipMaps it threw
                // and every managed decode fell back to LoadImage (#996).
                texture.SetPixelData(decoded.Rgba32, 0);
                texture.Apply(
                    updateMipmaps: options.MipMaps,
                    makeNoLongerReadable: !options.Readable);
                return texture;
            }
            catch
            {
                UnityObjects.Destroy(texture);
                throw;
            }
        }

        /// <summary>
        /// Checks the response against <paramref name="options"/> and returns the encoded bytes to decode.
        /// Every size and pixel limit is checked on the body sequence, before the body is copied.
        /// </summary>
        /// <param name="response">The response; the caller keeps it and disposes it.</param>
        /// <param name="options">The decode options, or null for the defaults.</param>
        /// <param name="outlivesResponse">True when the input is used after <paramref name="response"/> is
        /// disposed: the bytes are then always a copy. False lets them alias a body that is already one
        /// exactly sized array, which may be pooled and is valid only while the response is.</param>
        internal static DecodeInput PrepareDecodeInput(
            UHttpResponse response,
            TextureOptions options,
            bool outlivesResponse = false)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            response.EnsureSuccessStatusCode();

            options ??= new TextureOptions();
            ValidateOptions(options);
            ApplyLegacySchedulerOptions(options);

            if (response.Body.IsEmpty)
            {
                throw new InvalidOperationException(
                    "Cannot decode Texture2D because response body is empty.");
            }

            ValidateContentType(response, options);
            ValidateBodyLength(response, options);

            var body = response.Body;
            ValidatePixelGuardFromHeader(body, options);

            var uri = response.Request.Uri;
            return new DecodeInput(
                outlivesResponse ? body.ToArray() : GetDecodeBytes(body),
                options,
                response.Headers.Get("Content-Type"),
                uri != null && uri.IsAbsoluteUri ? uri.AbsolutePath : string.Empty);
        }

        /// <summary>
        /// Range checks of every bounded <see cref="TextureOptions"/> value, run before a request is
        /// sent (#993) and again before decode (the options object is mutable).
        /// <see cref="TextureOptions.ThreadedDecodeMinBytes"/> and
        /// <see cref="TextureOptions.ThreadedDecodeMinPixels"/> have no invalid value: zero or less
        /// means no threshold.
        /// </summary>
        private static void ValidateOptions(TextureOptions options)
        {
#pragma warning disable CS0618 // the obsolete legacy scheduler options stay validated (#997)
            if (options.MaxConcurrentDecodes < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options.MaxConcurrentDecodes),
                    options.MaxConcurrentDecodes,
                    "MaxConcurrentDecodes must be greater than 0.");
            }

            if (options.MaxQueuedDecodes < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options.MaxQueuedDecodes),
                    options.MaxQueuedDecodes,
                    "MaxQueuedDecodes must be greater than 0.");
            }
#pragma warning restore CS0618

            var maxSource = options.EffectiveMaxSourceBytes;
            if (maxSource.HasValue && maxSource.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options.MaxBodyBytes),
                    maxSource.Value,
                    "MaxBodyBytes must be greater than 0 when set.");
            }

            if (options.MaxPixels.HasValue && options.MaxPixels.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options.MaxPixels),
                    options.MaxPixels.Value,
                    "MaxPixels must be greater than 0 when set.");
            }
        }

        private static void ValidatePixelsPerUnit(float pixelsPerUnit)
        {
            // Written so that NaN is rejected too.
            if (!(pixelsPerUnit > 0f))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(pixelsPerUnit),
                    pixelsPerUnit,
                    "pixelsPerUnit must be > 0.");
            }
        }

        // Internal for tests (#997).
        internal static void ApplyLegacySchedulerOptions(TextureOptions options)
        {
#pragma warning disable CS0618 // the obsolete legacy scheduler options keep their behavior (#997)
            var maxConcurrentDecodes = options.MaxConcurrentDecodes;
            var maxQueuedDecodes = options.MaxQueuedDecodes;
#pragma warning restore CS0618
            if (maxConcurrentDecodes == DefaultSchedulerMaxConcurrentDecodes &&
                maxQueuedDecodes == DefaultSchedulerMaxQueuedDecodes)
            {
                return;
            }

            var scheduler = TextureDecodeScheduler.Shared;
            var current = scheduler.GetOptions();
            var alreadyConfigured =
                current.MaxConcurrentDecodes != DefaultSchedulerMaxConcurrentDecodes ||
                current.MaxQueuedDecodes != DefaultSchedulerMaxQueuedDecodes;

            if (!alreadyConfigured)
            {
                scheduler.Configure(new TextureDecodeSchedulerOptions
                {
                    MaxConcurrentDecodes = maxConcurrentDecodes,
                    MaxQueuedDecodes = maxQueuedDecodes
                });
            }
            else if (current.MaxConcurrentDecodes != maxConcurrentDecodes ||
                     current.MaxQueuedDecodes != maxQueuedDecodes)
            {
                // Not applied: say so instead of ignoring it silently (#997). One warning per
                // distinct ignored pair in a row, so a loop with the same options does not flood.
                var packed = ((long)maxConcurrentDecodes << 32) | (uint)maxQueuedDecodes;
                if (Interlocked.Exchange(ref _lastIgnoredLegacySchedulerOptions, packed) != packed)
                {
                    Debug.LogWarning(
                        "[TurboHTTP] TextureOptions.MaxConcurrentDecodes=" + maxConcurrentDecodes +
                        " and MaxQueuedDecodes=" + maxQueuedDecodes + " were not applied: " +
                        "TextureDecodeScheduler.Shared already uses MaxConcurrentDecodes=" +
                        current.MaxConcurrentDecodes + " and MaxQueuedDecodes=" +
                        current.MaxQueuedDecodes + ". Configure the scheduler once at startup with " +
                        "TextureDecodeScheduler.Shared.Configure(...).");
                }
            }

            if (Interlocked.CompareExchange(ref _legacySchedulerOptionWarningIssued, 1, 0) == 0)
            {
                Debug.LogWarning(
                    "[TurboHTTP] TextureOptions.MaxConcurrentDecodes and MaxQueuedDecodes are legacy " +
                    "scheduler controls. They now seed global scheduler settings only when defaults " +
                    "are still active. Prefer TextureDecodeScheduler.Shared.Configure(...) at startup.");
            }
        }

        private static void ValidateContentType(UHttpResponse response, TextureOptions options)
        {
            if (!options.ValidateImageContentType)
                return;

            var contentType = response.Headers?.Get("Content-Type");
            if (string.IsNullOrWhiteSpace(contentType) ||
                !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Cannot decode Texture2D because Content-Type is not image/*; " +
                    "set TextureOptions.ValidateImageContentType = false to opt out " +
                    "for non-compliant APIs.");
            }
        }

        private static void ValidateBodyLength(UHttpResponse response, TextureOptions options)
        {
            var maxSource = options.EffectiveMaxSourceBytes;
            if (!maxSource.HasValue)
                return;

            var contentLengthHeader = response.Headers?.Get("Content-Length");
            if (!string.IsNullOrWhiteSpace(contentLengthHeader) &&
                // 1*DIGIT (RFC 9110 section 8.6), whatever the signs of the current culture are.
                long.TryParse(contentLengthHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var contentLength) &&
                contentLength > maxSource.Value)
            {
                throw new InvalidOperationException(
                    "Image Content-Length exceeds configured MaxBodyBytes limit.");
            }

            if (response.Body.Length > maxSource.Value)
            {
                throw new InvalidOperationException(
                    $"Image payload is {response.Body.Length} bytes, exceeding configured max " +
                    $"{maxSource.Value} bytes.");
            }
        }

        private static void ValidatePixelGuardFromHeader(
            in ReadOnlySequence<byte> body,
            TextureOptions options)
        {
            if (!options.MaxPixels.HasValue)
                return;

            // Fail closed: without dimensions from the header the decoder would allocate an image
            // of unknown size before the post-decode check could run.
            if (!TryReadImageDimensions(body, out var width, out var height))
            {
                throw new InvalidOperationException(
                    "Image dimensions could not be read from a PNG or JPEG header, so the " +
                    "configured MaxPixels limit cannot be enforced before decode. Set " +
                    "TextureOptions.MaxPixels = null to decode without a pixel limit.");
            }

            var pixels = (long)width * height;
            if (pixels > options.MaxPixels.Value)
            {
                throw new TextureDecodeLimitException(
                    "Image dimensions exceed configured MaxPixels limit.");
            }
        }

        private static Texture2D DecodeTexture(DecodeInput decodeInput)
        {
            var texture = new Texture2D(
                width: 2,
                height: 2,
                textureFormat: decodeInput.Options.Format,
                mipChain: decodeInput.Options.MipMaps,
                linear: decodeInput.Options.Linear);

            try
            {
                if (!texture.LoadImage(
                    decodeInput.ImageBytes,
                    markNonReadable: !decodeInput.Options.Readable))
                {
                    throw new InvalidOperationException(
                        "Texture2D.LoadImage returned false. The payload is not a supported image format.");
                }

                if (decodeInput.Options.MaxPixels.HasValue)
                {
                    var pixelCount = (long)texture.width * texture.height;
                    if (pixelCount > decodeInput.Options.MaxPixels.Value)
                    {
                        throw new TextureDecodeLimitException(
                            "Image exceeds configured MaxPixels limit.");
                    }
                }

                return texture;
            }
            catch (InvalidOperationException)
            {
                UnityObjects.Destroy(texture);
                throw;
            }
            catch (Exception ex)
            {
                UnityObjects.Destroy(texture);
                throw new InvalidOperationException(
                    "Failed to decode image bytes into Texture2D.",
                    ex);
            }
        }

        private static byte[] GetDecodeBytes(ReadOnlySequence<byte> body)
        {
            if (TryGetExactArray(body, out var existing))
                return existing;

            return body.ToArray();
        }

        private static bool TryGetExactArray(ReadOnlySequence<byte> sequence, out byte[] array)
        {
            if (sequence.IsSingleSegment &&
                MemoryMarshal.TryGetArray(sequence.First, out var segment) &&
                segment.Array != null &&
                segment.Offset == 0 &&
                segment.Count == segment.Array.Length)
            {
                array = segment.Array;
                return true;
            }

            array = null;
            return false;
        }

        internal static bool TryReadImageDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (TryReadPngDimensions(bytes, out width, out height))
                return true;

            if (TryReadJpegDimensions(bytes, out width, out height))
                return true;

            return false;
        }

        /// <summary>
        /// Reads the image size from the body as it is segmented, without joining it (#998). Same result
        /// as the span overload for the same bytes.
        /// </summary>
        internal static bool TryReadImageDimensions(
            in ReadOnlySequence<byte> body,
            out int width,
            out int height)
        {
            if (body.Length >= PngHeaderLength)
            {
                Span<byte> header = stackalloc byte[PngHeaderLength];
                body.Slice(0, PngHeaderLength).CopyTo(header);
                if (TryReadPngDimensions(header, out width, out height))
                    return true;
            }

            return TryReadJpegDimensions(new HeaderReader(body), out width, out height);
        }

        internal static bool TryReadPngDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (bytes.Length < PngHeaderLength)
                return false;

            // 8-byte signature, then the IHDR chunk: length(4) "IHDR" width(4) height(4).
            if (!(bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                  bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A))
                return false;

            if (!(bytes[12] == 0x49 && bytes[13] == 0x48 && bytes[14] == 0x44 && bytes[15] == 0x52))
                return false;

            width = ReadInt32BigEndian(bytes, 16);
            height = ReadInt32BigEndian(bytes, 20);
            return width > 0 && height > 0;
        }

        internal static bool TryReadJpegDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
        {
            return TryReadJpegDimensions(new HeaderReader(bytes), out width, out height);
        }

        private static bool TryReadJpegDimensions(HeaderReader reader, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (reader.Remaining < 4 ||
                !reader.TryReadUInt16BigEndian(out var startOfImage) ||
                startOfImage != 0xFFD8)
            {
                return false;
            }

            // ITU-T T.81 B.1.1.2: any marker may be preceded by fill bytes (0xFF); SOI, EOI, TEM
            // and RSTn carry no length field. Non-marker bytes between segments are skipped, as
            // libjpeg does.
            while (reader.TryRead(out var marker))
            {
                if (marker != 0xFF)
                    continue;

                while (marker == 0xFF)
                {
                    if (!reader.TryRead(out marker))
                        return false;
                }

                if (marker == 0x00 || marker == 0x01 || marker == 0xD8 ||
                    (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }

                // EOI or SOS before any SOF: no frame header to read.
                if (marker == 0xD9 || marker == 0xDA)
                    return false;

                // The length counts its own two bytes.
                if (!reader.TryReadUInt16BigEndian(out var segmentLength) ||
                    segmentLength < 2 ||
                    segmentLength - 2 > reader.Remaining)
                {
                    return false;
                }

                var isStartOfFrame =
                    marker == 0xC0 || marker == 0xC1 || marker == 0xC2 || marker == 0xC3 ||
                    marker == 0xC5 || marker == 0xC6 || marker == 0xC7 ||
                    marker == 0xC9 || marker == 0xCA || marker == 0xCB ||
                    marker == 0xCD || marker == 0xCE || marker == 0xCF;

                if (isStartOfFrame)
                {
                    // Lf(2) P(1) Y(2) X(2).
                    return segmentLength >= 7 &&
                        reader.TryRead(out _) &&
                        reader.TryReadUInt16BigEndian(out height) &&
                        reader.TryReadUInt16BigEndian(out width) &&
                        width > 0 &&
                        height > 0;
                }

                if (!reader.TrySkip(segmentLength - 2))
                    return false;
            }

            return false;
        }

        private static int ReadInt32BigEndian(ReadOnlySpan<byte> bytes, int offset)
        {
            return (bytes[offset] << 24)
                | (bytes[offset + 1] << 16)
                | (bytes[offset + 2] << 8)
                | bytes[offset + 3];
        }

        private static Sprite CreateSprite(Texture2D texture, Vector2? pivot, float pixelsPerUnit)
        {
            var rect = new Rect(0f, 0f, texture.width, texture.height);
            var spritePivot = pivot ?? new Vector2(0.5f, 0.5f);
            return Sprite.Create(texture, rect, spritePivot, pixelsPerUnit);
        }

        private static async Task DestroyOnMainThreadAsync(UnityEngine.Object unityObject)
        {
            if (ReferenceEquals(unityObject, null))
                return;

            try
            {
                await MainThreadDispatcher.ExecuteControlAsync(
                    () => UnityObjects.Destroy(unityObject),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Dispatcher shutting down: the object goes with the player; keep the original error.
                Debug.LogWarning("[TurboHTTP] Could not destroy an abandoned texture: " + ex.Message);
            }
        }

        /// <summary>Forward reader over a span or a segmented body; it copies nothing.</summary>
        private ref struct HeaderReader
        {
            private readonly ReadOnlySequence<byte> _sequence;
            private SequencePosition _nextSegment;
            private ReadOnlySpan<byte> _segment;
            private int _index;

            public HeaderReader(ReadOnlySpan<byte> bytes)
            {
                _sequence = default;
                _nextSegment = default;
                _segment = bytes;
                _index = 0;
                Remaining = bytes.Length;
            }

            public HeaderReader(in ReadOnlySequence<byte> sequence)
            {
                _sequence = sequence;
                _nextSegment = sequence.Start;
                _segment = default;
                _index = 0;
                Remaining = sequence.Length;
            }

            /// <summary>Bytes not read yet.</summary>
            public long Remaining { get; private set; }

            public bool TryRead(out byte value)
            {
                while (_index == _segment.Length)
                {
                    if (!TryMoveToNextSegment())
                    {
                        value = 0;
                        return false;
                    }
                }

                value = _segment[_index++];
                Remaining--;
                return true;
            }

            public bool TryReadUInt16BigEndian(out int value)
            {
                value = 0;
                if (!TryRead(out var high) || !TryRead(out var low))
                    return false;

                value = (high << 8) | low;
                return true;
            }

            public bool TrySkip(int count)
            {
                while (count > _segment.Length - _index)
                {
                    var available = _segment.Length - _index;
                    count -= available;
                    Remaining -= available;
                    _index = _segment.Length;
                    if (!TryMoveToNextSegment())
                        return false;
                }

                _index += count;
                Remaining -= count;
                return true;
            }

            private bool TryMoveToNextSegment()
            {
                if (!_sequence.TryGet(ref _nextSegment, out var memory))
                    return false;

                _segment = memory.Span;
                _index = 0;
                return true;
            }
        }

        /// <summary>
        /// Sprite factory of one <see cref="GetSpriteAsync"/> call and the sprite it created. The
        /// scheduled decode writes <see cref="Sprite"/> before it completes the scheduler task, and the
        /// caller reads it after awaiting that task.
        /// </summary>
        internal sealed class SpriteCreation
        {
            public SpriteCreation(Func<Texture2D, Sprite> create)
            {
                Create = create;
            }

            public Func<Texture2D, Sprite> Create { get; }

            public Sprite Sprite { get; set; }
        }

        internal sealed class DecodeInput
        {
            public DecodeInput(
                byte[] imageBytes,
                TextureOptions options,
                string contentType = null,
                string sourcePath = "")
            {
                ImageBytes = imageBytes ?? throw new ArgumentNullException(nameof(imageBytes));
                Options = options ?? throw new ArgumentNullException(nameof(options));
                ContentType = contentType;
                SourcePath = sourcePath;
            }

            public byte[] ImageBytes { get; }
            public TextureOptions Options { get; }

            /// <summary>Content-Type of the response, or null. Read here because the response is gone by the decode.</summary>
            public string ContentType { get; }

            /// <summary>Path of the request URI, or empty.</summary>
            public string SourcePath { get; }

            public bool LastDecodeUsedThreaded { get; set; }
            public bool LastDecodeFellBackToUnity { get; set; }
        }
    }

    /// <summary>
    /// A configured <see cref="TextureOptions"/> limit (<see cref="TextureOptions.MaxPixels"/>) was
    /// exceeded. Unlike a decoder failure it never falls back to a second decode (#995). Derives from
    /// <see cref="InvalidOperationException"/>, the type these limit failures had before.
    /// </summary>
    internal sealed class TextureDecodeLimitException : InvalidOperationException
    {
        public TextureDecodeLimitException(string message)
            : base(message)
        {
        }
    }
}
