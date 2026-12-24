#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

#pragma warning disable IDE0051 // Remove unused private members — called by Unity via attribute

namespace TurboHTTP.Unity.Decoders
{
    /// <summary>
    /// Platform policy and concurrency profile for managed decoder routing.
    /// </summary>
    public sealed class DecoderRoutingPolicy
    {
        /// <summary>
        /// Whether managed image decoders are used on this platform. Off in a new instance; the registry turns it
        /// on for iOS, Android, desktop players and the Editor.
        /// </summary>
        public bool EnableManagedImageDecode { get; set; }

        /// <summary>
        /// Whether managed audio decoders are used on this platform. Off in a new instance; the registry turns it
        /// on for iOS, Android, desktop players and the Editor.
        /// </summary>
        public bool EnableManagedAudioDecode { get; set; }

        /// <summary>
        /// Maximum number of managed image decodes (<see cref="IImageDecoder.DecodeAsync"/>) that
        /// run at the same time. <see cref="DecoderRegistry"/> enforces the value of the active
        /// profile (#960); set it with <see cref="DecoderRegistryBuilder.SetMaxImageDecodeConcurrency"/>.
        /// Changing an instance returned by <see cref="DecoderRegistry.GetRoutingPolicy"/> has no effect.
        /// </summary>
        public int MaxImageDecodeConcurrency { get; set; } = 2;

        /// <summary>
        /// Maximum number of managed audio decodes (<see cref="IAudioDecoder.DecodeAsync"/>) that
        /// run at the same time. <see cref="DecoderRegistry"/> enforces the value of the active
        /// profile (#960); set it with <see cref="DecoderRegistryBuilder.SetMaxAudioDecodeConcurrency"/>.
        /// Changing an instance returned by <see cref="DecoderRegistry.GetRoutingPolicy"/> has no effect.
        /// </summary>
        public int MaxAudioDecodeConcurrency { get; set; } = 2;

        /// <summary>
        /// Name of the platform profile, for logs: <c>editor-standalone</c>, <c>mobile-il2cpp</c>,
        /// <c>webgl-fallback</c>, <c>unknown-fallback</c> or <c>fallback</c>.
        /// </summary>
        public string PolicyName { get; set; } = "fallback";

        /// <summary>Returns an independent copy of this policy.</summary>
        public DecoderRoutingPolicy Clone()
        {
            return new DecoderRoutingPolicy
            {
                EnableManagedImageDecode = EnableManagedImageDecode,
                EnableManagedAudioDecode = EnableManagedAudioDecode,
                MaxImageDecodeConcurrency = MaxImageDecodeConcurrency,
                MaxAudioDecodeConcurrency = MaxAudioDecodeConcurrency,
                PolicyName = PolicyName
            };
        }
    }

    /// <summary>
    /// Builder used by <see cref="DecoderRegistry.Initialize"/> for pre-bootstrap registration.
    /// </summary>
    /// <remarks>
    /// Decoders added here (and earlier <see cref="DecoderRegistry.RegisterImageDecoder"/> /
    /// <see cref="DecoderRegistry.RegisterAudioDecoder"/> calls) are consulted before the built-in
    /// decoders, in registration order, so a custom decoder replaces a built-in one for every
    /// payload its <c>CanDecode</c> accepts (#960).
    /// </remarks>
    public sealed class DecoderRegistryBuilder
    {
        private readonly List<IImageDecoder> _imageDecoders = new List<IImageDecoder>();
        private readonly List<IAudioDecoder> _audioDecoders = new List<IAudioDecoder>();

        internal IReadOnlyList<IImageDecoder> ImageDecoders => _imageDecoders;
        internal IReadOnlyList<IAudioDecoder> AudioDecoders => _audioDecoders;
        internal int? MaxImageDecodeConcurrency { get; private set; }
        internal int? MaxAudioDecodeConcurrency { get; private set; }

        /// <summary>
        /// Adds a custom image decoder. Custom decoders resolve before the built-in ones.
        /// </summary>
        /// <param name="decoder">The decoder to add.</param>
        /// <returns>This builder.</returns>
        public DecoderRegistryBuilder AddImageDecoder(IImageDecoder decoder)
        {
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));
            _imageDecoders.Add(decoder);
            return this;
        }

        /// <summary>
        /// Adds a custom audio decoder. Custom decoders resolve before the built-in ones.
        /// </summary>
        /// <param name="decoder">The decoder to add.</param>
        /// <returns>This builder.</returns>
        public DecoderRegistryBuilder AddAudioDecoder(IAudioDecoder decoder)
        {
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));
            _audioDecoders.Add(decoder);
            return this;
        }

        /// <summary>
        /// Overrides <see cref="DecoderRoutingPolicy.MaxImageDecodeConcurrency"/> of the platform
        /// profile: at most <paramref name="maxConcurrency"/> managed image decodes run at once.
        /// </summary>
        /// <param name="maxConcurrency">The limit; at least 1.</param>
        /// <returns>This builder.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConcurrency"/> is less than 1.</exception>
        public DecoderRegistryBuilder SetMaxImageDecodeConcurrency(int maxConcurrency)
        {
            MaxImageDecodeConcurrency = ValidateConcurrency(maxConcurrency);
            return this;
        }

        /// <summary>
        /// Overrides <see cref="DecoderRoutingPolicy.MaxAudioDecodeConcurrency"/> of the platform
        /// profile: at most <paramref name="maxConcurrency"/> managed audio decodes run at once.
        /// </summary>
        /// <param name="maxConcurrency">The limit; at least 1.</param>
        /// <returns>This builder.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConcurrency"/> is less than 1.</exception>
        public DecoderRegistryBuilder SetMaxAudioDecodeConcurrency(int maxConcurrency)
        {
            MaxAudioDecodeConcurrency = ValidateConcurrency(maxConcurrency);
            return this;
        }

        private static int ValidateConcurrency(int maxConcurrency)
        {
            if (maxConcurrency < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxConcurrency),
                    maxConcurrency,
                    "Decode concurrency must be at least 1.");
            }

            return maxConcurrency;
        }
    }

    /// <summary>
    /// Managed decoder registration and policy-driven resolution.
    /// </summary>
    /// <remarks>
    /// The built-in managed decoders are WAV (<see cref="WavPcmDecoder"/>) and AIFF
    /// (<see cref="AiffPcmDecoder"/>). There is no built-in managed decoder for images, OGG or MP3:
    /// those use Unity's own decoders unless a custom decoder is registered (#158).
    /// </remarks>
    public static class DecoderRegistry
    {
        private static readonly object Gate = new object();
        private static readonly List<IImageDecoder> ImageDecoders = new List<IImageDecoder>();
        private static readonly List<IAudioDecoder> AudioDecoders = new List<IAudioDecoder>();
        private static readonly HashSet<string> SessionWarnings = new HashSet<string>(StringComparer.Ordinal);

        // Set once Initialize has run: the registry is bootstrapped and registration is sealed (#960).
        private static bool _sealed;

        // Concurrency overrides from the builder; null keeps the platform profile's value.
        private static int? _maxImageDecodeConcurrency;
        private static int? _maxAudioDecodeConcurrency;

        // Created by Initialize from the effective routing policy. Never disposed: a decode from
        // before a reset may still hold or wait on it (same rule as #1006).
        private static SemaphoreSlim _imageDecodeLimiter;
        private static SemaphoreSlim _audioDecodeLimiter;

        /// <summary>Clears registrations, overrides and the sealed flag. Internal for tests.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStaticState()
        {
            lock (Gate)
            {
                ImageDecoders.Clear();
                AudioDecoders.Clear();
                SessionWarnings.Clear();
                _sealed = false;
                _maxImageDecodeConcurrency = null;
                _maxAudioDecodeConcurrency = null;
                _imageDecodeLimiter = null;
                _audioDecodeLimiter = null;
            }
        }

        /// <summary>
        /// Initializes registry defaults and optional custom registrations.
        /// </summary>
        /// <remarks>
        /// Call this early at app startup if you need to register custom decoders.
        /// Once initialized, registration is sealed for deterministic runtime behavior.
        /// The registry also bootstraps itself (without a callback) on the first decoder
        /// resolution or warmup, so a callback has to run before any managed decode.
        /// After bootstrap, a call without <paramref name="configure"/> is a no-op, and a call
        /// with one throws <see cref="InvalidOperationException"/> instead of silently dropping
        /// its registrations (#959).
        /// </remarks>
        /// <param name="configure">
        /// Optional callback that adds custom decoders (resolved before the built-in ones) and
        /// decode concurrency limits.
        /// </param>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="configure"/> is not <c>null</c> and the registry is already bootstrapped.
        /// </exception>
        public static void Initialize(Action<DecoderRegistryBuilder> configure = null)
        {
            lock (Gate)
            {
                Initialize_NoLock(configure);
            }
        }

        private static void Initialize_NoLock(Action<DecoderRegistryBuilder> configure)
        {
            if (_sealed)
            {
                if (configure != null)
                {
                    throw new InvalidOperationException(
                        "DecoderRegistry is already initialized; the configure callback was not applied. " +
                        "Call DecoderRegistry.Initialize(builder => ...) once at startup, before any managed decode.");
                }

                return;
            }

            // Custom decoders first, defaults last: resolution takes the first CanDecode
            // match, so a custom decoder can replace a built-in one (#960). The defaults are
            // built before any state changes, as before, so a failing constructor leaves the
            // registry as it was.
            var defaults = new DecoderRegistryBuilder();
            AddDefaultDecoders(defaults);

            var builder = new DecoderRegistryBuilder();
            for (var i = 0; i < ImageDecoders.Count; i++)
            {
                builder.AddImageDecoder(ImageDecoders[i]);
            }

            for (var i = 0; i < AudioDecoders.Count; i++)
            {
                builder.AddAudioDecoder(AudioDecoders[i]);
            }

            // Initialization is startup-only; keep configure under lock to avoid
            // duplicate configure callback invocation in concurrent bootstrap races.
            configure?.Invoke(builder);

            ImageDecoders.Clear();
            AudioDecoders.Clear();

            for (var i = 0; i < builder.ImageDecoders.Count; i++)
            {
                var decoder = builder.ImageDecoders[i];
                if (decoder != null)
                    ImageDecoders.Add(decoder);
            }

            for (var i = 0; i < builder.AudioDecoders.Count; i++)
            {
                var decoder = builder.AudioDecoders[i];
                if (decoder != null)
                    AudioDecoders.Add(decoder);
            }

            for (var i = 0; i < defaults.ImageDecoders.Count; i++)
                ImageDecoders.Add(defaults.ImageDecoders[i]);

            for (var i = 0; i < defaults.AudioDecoders.Count; i++)
                AudioDecoders.Add(defaults.AudioDecoders[i]);

            _maxImageDecodeConcurrency = builder.MaxImageDecodeConcurrency;
            _maxAudioDecodeConcurrency = builder.MaxAudioDecodeConcurrency;
            var policy = GetRoutingPolicy();
            _imageDecodeLimiter = new SemaphoreSlim(
                policy.MaxImageDecodeConcurrency,
                policy.MaxImageDecodeConcurrency);
            _audioDecodeLimiter = new SemaphoreSlim(
                policy.MaxAudioDecodeConcurrency,
                policy.MaxAudioDecodeConcurrency);

            _sealed = true;
        }

        /// <summary>
        /// Bootstraps the registry with the built-in decoders and those registered so far, and seals registration;
        /// the same as <see cref="Initialize"/> without a callback. A no-op once it has run.
        /// </summary>
        public static void BootstrapDefaults()
        {
            Initialize();
        }

        /// <summary>
        /// Registers a managed image decoder for threaded texture decode.
        /// </summary>
        /// <remarks>
        /// While <see cref="TextureOptions.MaxPixels"/> is set (the default), payloads whose
        /// dimensions cannot be read from a PNG or JPEG header are rejected before any decoder
        /// runs, so a decoder for another format needs <c>MaxPixels = null</c>.
        /// </remarks>
        /// <param name="decoder">The decoder to register.</param>
        public static void RegisterImageDecoder(IImageDecoder decoder)
        {
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));

            lock (Gate)
            {
                ThrowIfSealed();
                ImageDecoders.Add(decoder);
            }
        }

        /// <summary>
        /// Registers a managed audio decoder for threaded audio decode. It is consulted before the built-in ones.
        /// Call it at startup, before the registry is bootstrapped.
        /// </summary>
        /// <param name="decoder">The decoder to register.</param>
        /// <exception cref="ArgumentNullException"><paramref name="decoder"/> is null.</exception>
        /// <exception cref="InvalidOperationException">The registry is already bootstrapped.</exception>
        public static void RegisterAudioDecoder(IAudioDecoder decoder)
        {
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));

            lock (Gate)
            {
                ThrowIfSealed();
                AudioDecoders.Add(decoder);
            }
        }

        /// <summary>
        /// Returns a new copy of the routing policy for the current platform, with the decode
        /// concurrency overrides of <see cref="Initialize"/> applied.
        /// </summary>
        /// <returns>A copy; changing it has no effect on the registry.</returns>
        public static DecoderRoutingPolicy GetRoutingPolicy()
        {
            var policy = GetPlatformPolicy();
            lock (Gate)
            {
                if (_maxImageDecodeConcurrency.HasValue)
                    policy.MaxImageDecodeConcurrency = _maxImageDecodeConcurrency.Value;
                if (_maxAudioDecodeConcurrency.HasValue)
                    policy.MaxAudioDecodeConcurrency = _maxAudioDecodeConcurrency.Value;
            }

            return policy;
        }

        /// <summary>
        /// Runs <paramref name="decoder"/> inside the image decode limiter, which admits
        /// <see cref="DecoderRoutingPolicy.MaxImageDecodeConcurrency"/> decodes at once (#960).
        /// The decoder is called on a thread-pool thread, never on the caller's (#961).
        /// </summary>
        /// <remarks>
        /// <paramref name="encodedBytes"/> may alias a pooled response body. The returned task completes
        /// only after the decoder has ended, also when the call is canceled, so the caller can release
        /// the body then.
        /// </remarks>
        internal static async Task<DecodedImage> DecodeImageAsync(
            IImageDecoder decoder,
            ReadOnlyMemory<byte> encodedBytes,
            CancellationToken cancellationToken)
        {
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));

            var limiter = GetImageDecodeLimiter();
            await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // The lambda awaits, so a decoder that returns a null task fails the decode. Task.Run's
                // own unwrapping would report it as canceled, and the handlers would not fall back.
                return await Task.Run(
                    async () => await decoder.DecodeAsync(encodedBytes, cancellationToken).ConfigureAwait(false),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                limiter.Release();
            }
        }

        /// <summary>
        /// Runs <paramref name="decoder"/> inside the audio decode limiter, which admits
        /// <see cref="DecoderRoutingPolicy.MaxAudioDecodeConcurrency"/> decodes at once (#960).
        /// The decoder is called on a thread-pool thread, never on the caller's (#961); a body in
        /// several segments is joined there too.
        /// </summary>
        /// <remarks>
        /// <paramref name="encodedBody"/> may alias a pooled response body. The returned task completes
        /// only after the decoder has ended, also when the call is canceled, so the caller can release
        /// the body then.
        /// </remarks>
        internal static async Task<DecodedAudio> DecodeAudioAsync(
            IAudioDecoder decoder,
            ReadOnlySequence<byte> encodedBody,
            CancellationToken cancellationToken)
        {
            if (decoder == null) throw new ArgumentNullException(nameof(decoder));

            var limiter = GetAudioDecodeLimiter();
            await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await Task.Run(
                    async () =>
                    {
                        var encodedBytes = encodedBody.IsSingleSegment
                            ? encodedBody.First
                            : encodedBody.ToArray();
                        return await decoder.DecodeAsync(encodedBytes, cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                limiter.Release();
            }
        }

        // Each decode waits on and releases the instance returned here (internal for tests).
        internal static SemaphoreSlim GetImageDecodeLimiter()
        {
            lock (Gate)
            {
                Initialize_NoLock(null);
                return _imageDecodeLimiter;
            }
        }

        internal static SemaphoreSlim GetAudioDecodeLimiter()
        {
            lock (Gate)
            {
                Initialize_NoLock(null);
                return _audioDecodeLimiter;
            }
        }

        // Its own method, so that without the engine runtime (the Unity-free test harness) the failure
        // is thrown at the call, inside the caller's try, and not when the caller is compiled.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static RuntimePlatform ReadPlatform() => Application.platform;

        private static DecoderRoutingPolicy GetPlatformPolicy()
        {
            RuntimePlatform platform;
            try
            {
                platform = ReadPlatform();
            }
            catch
            {
                return new DecoderRoutingPolicy
                {
                    EnableManagedImageDecode = false,
                    EnableManagedAudioDecode = false,
                    MaxImageDecodeConcurrency = 1,
                    MaxAudioDecodeConcurrency = 1,
                    PolicyName = "fallback"
                };
            }

            switch (platform)
            {
                case RuntimePlatform.WebGLPlayer:
                    return new DecoderRoutingPolicy
                    {
                        EnableManagedImageDecode = false,
                        EnableManagedAudioDecode = false,
                        MaxImageDecodeConcurrency = 1,
                        MaxAudioDecodeConcurrency = 1,
                        PolicyName = "webgl-fallback"
                    };

                case RuntimePlatform.IPhonePlayer:
                case RuntimePlatform.Android:
                    return new DecoderRoutingPolicy
                    {
                        EnableManagedImageDecode = true,
                        EnableManagedAudioDecode = true,
                        MaxImageDecodeConcurrency = 2,
                        MaxAudioDecodeConcurrency = 2,
                        PolicyName = "mobile-il2cpp"
                    };

                case RuntimePlatform.WindowsPlayer:
                case RuntimePlatform.OSXPlayer:
                case RuntimePlatform.LinuxPlayer:
                case RuntimePlatform.WindowsEditor:
                case RuntimePlatform.OSXEditor:
                case RuntimePlatform.LinuxEditor:
                    return new DecoderRoutingPolicy
                    {
                        EnableManagedImageDecode = true,
                        EnableManagedAudioDecode = true,
                        MaxImageDecodeConcurrency = 4,
                        MaxAudioDecodeConcurrency = 4,
                        PolicyName = "editor-standalone"
                    };

                default:
                    return new DecoderRoutingPolicy
                    {
                        EnableManagedImageDecode = false,
                        EnableManagedAudioDecode = false,
                        MaxImageDecodeConcurrency = 1,
                        MaxAudioDecodeConcurrency = 1,
                        PolicyName = "unknown-fallback"
                    };
            }
        }

        /// <summary>
        /// Finds the managed decoder for an image by content type and file extension.
        /// </summary>
        /// <remarks>
        /// Bootstraps the registry when <see cref="Initialize"/> has not run, which seals registration. Callable
        /// from any thread.
        /// </remarks>
        /// <param name="contentType">The <c>Content-Type</c> value; may be null.</param>
        /// <param name="fileNameOrPath">A file name or path to take the extension from; may be null.</param>
        /// <param name="decoder">The first registered decoder that accepts the payload, or null.</param>
        /// <param name="reason">
        /// Null on success; otherwise <c>"policy-disabled"</c> (managed decoding is off on this platform) or
        /// <c>"no-decoder"</c>.
        /// </param>
        /// <returns>Whether a decoder was found. Without one, TurboHTTP decodes with Unity.</returns>
        public static bool TryResolveImageDecoder(
            string contentType,
            string fileNameOrPath,
            out IImageDecoder decoder,
            out string reason)
        {
            Initialize();

            var policy = GetRoutingPolicy();
            if (!policy.EnableManagedImageDecode)
            {
                WarnPolicyDisabledOnce(
                    "image-policy-disabled-" + policy.PolicyName,
                    "Managed image decoding is policy-disabled for platform profile '" +
                    policy.PolicyName +
                    "'. Falling back to Texture2D.LoadImage.");

                decoder = null;
                reason = "policy-disabled";
                return false;
            }

            var extension = NormalizeExtension(fileNameOrPath);
            lock (Gate)
            {
                for (var i = 0; i < ImageDecoders.Count; i++)
                {
                    var candidate = ImageDecoders[i];
                    if (candidate != null && candidate.CanDecode(contentType, extension))
                    {
                        decoder = candidate;
                        reason = null;
                        return true;
                    }
                }
            }

            decoder = null;
            reason = "no-decoder";
            return false;
        }

        /// <summary>
        /// Finds the managed decoder for an audio payload by content type and file extension.
        /// </summary>
        /// <remarks>
        /// Bootstraps the registry when <see cref="Initialize"/> has not run, which seals registration. Callable
        /// from any thread.
        /// </remarks>
        /// <param name="contentType">The <c>Content-Type</c> value; may be null.</param>
        /// <param name="fileNameOrPath">A file name or path to take the extension from; may be null.</param>
        /// <param name="decoder">The first registered decoder that accepts the payload, or null.</param>
        /// <param name="reason">
        /// Null on success; otherwise <c>"policy-disabled"</c> (managed decoding is off on this platform) or
        /// <c>"no-decoder"</c>.
        /// </param>
        /// <returns>Whether a decoder was found. Without one, TurboHTTP decodes with Unity.</returns>
        public static bool TryResolveAudioDecoder(
            string contentType,
            string fileNameOrPath,
            out IAudioDecoder decoder,
            out string reason)
        {
            Initialize();

            var policy = GetRoutingPolicy();
            if (!policy.EnableManagedAudioDecode)
            {
                WarnPolicyDisabledOnce(
                    "audio-policy-disabled-" + policy.PolicyName,
                    "Managed audio decoding is policy-disabled for platform profile '" +
                    policy.PolicyName +
                    "'. Falling back to Unity decode path.");

                decoder = null;
                reason = "policy-disabled";
                return false;
            }

            var extension = NormalizeExtension(fileNameOrPath);
            lock (Gate)
            {
                for (var i = 0; i < AudioDecoders.Count; i++)
                {
                    var candidate = AudioDecoders[i];
                    if (candidate != null && candidate.CanDecode(contentType, extension))
                    {
                        decoder = candidate;
                        reason = null;
                        return true;
                    }
                }
            }

            decoder = null;
            reason = "no-decoder";
            return false;
        }

        /// <summary>
        /// Calls <see cref="IImageDecoder.WarmupAsync"/> on every registered image decoder, one after the
        /// other, also on platforms whose policy turns managed decoding off.
        /// </summary>
        /// <remarks>
        /// Bootstraps the registry when <see cref="Initialize"/> has not run, which seals registration. A decoder
        /// that fails is logged as a warning and does not fail the returned task. A cancellation counts as such a
        /// failure unless <paramref name="cancellationToken"/> is canceled: then it cancels the returned task and
        /// is not logged.
        /// </remarks>
        /// <param name="cancellationToken">
        /// Passed to every decoder, and checked before each one. Once it is canceled, the warmup ends as canceled
        /// when the running decoder reports the cancellation, or before the next decoder.
        /// </param>
        public static async Task WarmupImageDecodersAsync(CancellationToken cancellationToken = default)
        {
            Initialize();

            IImageDecoder[] snapshot;
            lock (Gate)
            {
                snapshot = ImageDecoders.ToArray();
            }

            for (var i = 0; i < snapshot.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var decoder = snapshot[i];
                if (decoder == null)
                    continue;

                try
                {
                    await decoder.WarmupAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    WarnPolicyDisabledOnce(
                        "image-warmup-" + decoder.Id,
                        "Image decoder warmup failed for '" + decoder.Id + "': " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Calls <see cref="IAudioDecoder.WarmupAsync"/> on every registered audio decoder, one after the
        /// other, also on platforms whose policy turns managed decoding off.
        /// </summary>
        /// <remarks>
        /// Bootstraps the registry when <see cref="Initialize"/> has not run, which seals registration. A decoder
        /// that fails is logged as a warning and does not fail the returned task. A cancellation counts as such a
        /// failure unless <paramref name="cancellationToken"/> is canceled: then it cancels the returned task and
        /// is not logged.
        /// </remarks>
        /// <param name="cancellationToken">
        /// Passed to every decoder, and checked before each one. Once it is canceled, the warmup ends as canceled
        /// when the running decoder reports the cancellation, or before the next decoder.
        /// </param>
        public static async Task WarmupAudioDecodersAsync(CancellationToken cancellationToken = default)
        {
            Initialize();

            IAudioDecoder[] snapshot;
            lock (Gate)
            {
                snapshot = AudioDecoders.ToArray();
            }

            for (var i = 0; i < snapshot.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var decoder = snapshot[i];
                if (decoder == null)
                    continue;

                try
                {
                    await decoder.WarmupAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    WarnPolicyDisabledOnce(
                        "audio-warmup-" + decoder.Id,
                        "Audio decoder warmup failed for '" + decoder.Id + "': " + ex.Message);
                }
            }
        }

        private static string NormalizeExtension(string fileNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(fileNameOrPath))
                return string.Empty;

            try
            {
                return Path.GetExtension(fileNameOrPath) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void ThrowIfSealed()
        {
            if (_sealed)
            {
                throw new InvalidOperationException(
                    "Decoder registration is sealed after bootstrap. " +
                    "Use DecoderRegistry.Initialize(builder => ...) at startup for custom decoders.");
            }
        }

        private static void WarnPolicyDisabledOnce(string key, string message)
        {
            lock (Gate)
            {
                if (!SessionWarnings.Add(key))
                    return;
            }

            Debug.LogWarning("[TurboHTTP] " + message);
        }

        /// <summary>
        /// Adds the built-in decoders. StbImageSharpDecoder, NVorbisDecoder and NLayerMp3Decoder are
        /// placeholders that cannot decode, so they are not added (#158). Internal for tests.
        /// </summary>
        internal static void AddDefaultDecoders(DecoderRegistryBuilder builder)
        {
            builder.AddAudioDecoder(new WavPcmDecoder());
            builder.AddAudioDecoder(new AiffPcmDecoder());
        }
    }
}
