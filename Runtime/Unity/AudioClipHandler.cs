#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Unity.Decoders;
using UnityEngine;
using UnityEngine.Networking;

namespace TurboHTTP.Unity
{
    /// <summary>
    /// Supported audio formats for Unity decode interop.
    /// </summary>
    public enum AudioClipType
    {
        /// <summary>RIFF/WAVE audio.</summary>
        WAV,

        /// <summary>MPEG audio (MP3).</summary>
        MP3,

        /// <summary>Ogg Vorbis audio.</summary>
        OGG,

        /// <summary>AIFF or AIFF-C audio.</summary>
        AIFF
    }

    /// <summary>
    /// Runtime policy for audio clip decode and temp-file behavior.
    /// </summary>
    public sealed class AudioClipPipelineOptions
    {
        /// <summary> Maximum concurrent audio decoding operations. </summary>
        public int MaxConcurrentDecodes { get; set; } = 2;

        /// <summary> Maximum number of active temporary audio files. </summary>
        public int MaxActiveTempFiles { get; set; } = 128;

        /// <summary> Number of shards for temporary file manager. </summary>
        public int TempShardCount { get; set; } = 32;

        /// <summary> Maximum concurrent IO operations for temp files. </summary>
        public int TempMaxConcurrentIo { get; set; } = 2;

        /// <summary> Number of retries for temp file cleanup. </summary>
        public int CleanupRetryCount { get; set; } = 3;

        /// <summary> Delay between cleanup retries. </summary>
        public TimeSpan CleanupRetryDelay { get; set; } = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// Decodes on a thread-pool thread when a managed decoder accepts the payload: WAV and AIFF, or
        /// a custom decoder of <see cref="Decoders.DecoderRegistry"/>. Other formats use Unity's loader.
        /// </summary>
        public bool EnableThreadedDecode { get; set; }

        /// <summary> Minimum size in bytes to trigger threaded decode instead of Unity main thread. </summary>
        public int ThreadedDecodeMinBytes { get; set; } = 512 * 1024;

        /// <summary>
        /// Let Unity stream large downloaded clips instead of holding fully in heap memory. A streamed
        /// clip reads its temp file while it plays, so the file is kept (and counts toward
        /// <see cref="MaxActiveTempFiles"/>) until the clip is destroyed; it is deleted within about a
        /// second after that.
        /// </summary>
        public bool EnableStreamingForLargeClips { get; set; } = true;

        /// <summary> Above this size threshold in bytes, the audio will be streamed if enabled. </summary>
        public int StreamingThresholdBytes { get; set; } = 2 * 1024 * 1024;

        /// <summary> Default for <see cref="MaxSourceBytes"/>: 64 MiB. </summary>
        public const long DefaultMaxSourceBytes = 64L * 1024 * 1024;

        /// <summary>
        /// Default for <see cref="MaxDecodedSamples"/>: 32 Mi samples (about 5.8 minutes of
        /// 48 kHz stereo; 128 MiB as 32-bit float PCM).
        /// </summary>
        public const long DefaultMaxDecodedSamples = 32L * 1024 * 1024;

        /// <summary>
        /// Maximum encoded payload size in bytes. A larger body is rejected with
        /// <see cref="InvalidOperationException"/> before any decode, temp file or decode slot is
        /// used. Defaults to <see cref="DefaultMaxSourceBytes"/>; <c>null</c> removes the limit (the
        /// client's buffered-body limit still applies).
        /// </summary>
        public long? MaxSourceBytes { get; set; } = DefaultMaxSourceBytes;

        /// <summary>
        /// Maximum number of samples (sample frames x channels) a clip may decode into memory.
        /// Defaults to <see cref="DefaultMaxDecodedSamples"/>; <c>null</c> removes the limit.
        /// </summary>
        /// <remarks>
        /// While a limit is set:
        /// <list type="bullet">
        /// <item><description>WAV and AIFF clips that are not streamed are checked against the
        /// sample count their header declares before decoding; a larger or unreadable header is
        /// rejected with <see cref="InvalidOperationException"/>. Managed threaded decode is skipped
        /// for such clips, so a streamed load can still take them.</description></item>
        /// <item><description>MP3 and OGG clips declare no reliable decoded size, so they are never
        /// decoded to PCM up front: clips streamed by <see cref="StreamingThresholdBytes"/> stream
        /// as before, and every other clip is loaded compressed in memory
        /// (<c>DownloadHandlerAudioClip.compressed</c>), so its memory stays proportional to
        /// <see cref="MaxSourceBytes"/> and its temp file is released once loading
        /// ends.</description></item>
        /// </list>
        /// Set <c>null</c> to restore full PCM decoding of compressed clips below
        /// <see cref="StreamingThresholdBytes"/>.
        /// </remarks>
        public long? MaxDecodedSamples { get; set; } = DefaultMaxDecodedSamples;

        /// <summary>Returns an independent copy of these options.</summary>
        public AudioClipPipelineOptions Clone()
        {
            return new AudioClipPipelineOptions
            {
                MaxConcurrentDecodes = MaxConcurrentDecodes,
                MaxActiveTempFiles = MaxActiveTempFiles,
                TempShardCount = TempShardCount,
                TempMaxConcurrentIo = TempMaxConcurrentIo,
                CleanupRetryCount = CleanupRetryCount,
                CleanupRetryDelay = CleanupRetryDelay,
                EnableThreadedDecode = EnableThreadedDecode,
                ThreadedDecodeMinBytes = ThreadedDecodeMinBytes,
                EnableStreamingForLargeClips = EnableStreamingForLargeClips,
                StreamingThresholdBytes = StreamingThresholdBytes,
                MaxSourceBytes = MaxSourceBytes,
                MaxDecodedSamples = MaxDecodedSamples
            };
        }

        /// <summary>
        /// Checks every value. <see cref="AudioClipHandler.Configure"/> calls it on its own copy.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// A count, size or limit is less than 1, or <see cref="CleanupRetryCount"/> or
        /// <see cref="CleanupRetryDelay"/> is negative.
        /// </exception>
        public void Validate()
        {
            if (MaxConcurrentDecodes < 1) throw new ArgumentOutOfRangeException(nameof(MaxConcurrentDecodes));
            if (MaxActiveTempFiles < 1) throw new ArgumentOutOfRangeException(nameof(MaxActiveTempFiles));
            if (TempShardCount < 1) throw new ArgumentOutOfRangeException(nameof(TempShardCount));
            if (TempMaxConcurrentIo < 1) throw new ArgumentOutOfRangeException(nameof(TempMaxConcurrentIo));
            if (CleanupRetryCount < 0) throw new ArgumentOutOfRangeException(nameof(CleanupRetryCount));
            if (CleanupRetryDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(CleanupRetryDelay));
            if (ThreadedDecodeMinBytes < 1) throw new ArgumentOutOfRangeException(nameof(ThreadedDecodeMinBytes));
            if (StreamingThresholdBytes < 1) throw new ArgumentOutOfRangeException(nameof(StreamingThresholdBytes));
            if (MaxSourceBytes.HasValue && MaxSourceBytes.Value < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxSourceBytes));
            if (MaxDecodedSamples.HasValue && MaxDecodedSamples.Value < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxDecodedSamples));
        }
    }

    /// <summary>
    /// Unity AudioClip helpers for <see cref="UHttpResponse"/> and <see cref="UHttpClient"/>.
    /// </summary>
    /// <remarks>
    /// Unity format support can vary by platform/build target. Unsupported combinations
    /// fail during decode and surface as deterministic exceptions.
    /// </remarks>
    public static class AudioClipHandler
    {
        // Taken before the temp-file manager's own lock, never the other way around.
        private static readonly object OptionsLock = new object();

        // The temp-file values in here are never read: UnityTempFileManager.Shared owns them (#1004).
        private static AudioClipPipelineOptions _options = new AudioClipPipelineOptions();
        private static SemaphoreSlim _decodeLimiter = new SemaphoreSlim(
            _options.MaxConcurrentDecodes,
            _options.MaxConcurrentDecodes);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            lock (OptionsLock)
            {
                _options = new AudioClipPipelineOptions();
                // Never disposed: a load from before the reset may still hold or wait on it (#1006).
                _decodeLimiter = new SemaphoreSlim(
                    _options.MaxConcurrentDecodes,
                    _options.MaxConcurrentDecodes);
            }
        }

        /// <summary>
        /// Returns a copy of the options in use. Changing it has no effect until it is passed to
        /// <see cref="Configure"/>. Callable from any thread.
        /// </summary>
        /// <remarks>
        /// The temp-file values (<see cref="AudioClipPipelineOptions.MaxActiveTempFiles"/>,
        /// <see cref="AudioClipPipelineOptions.TempShardCount"/>,
        /// <see cref="AudioClipPipelineOptions.TempMaxConcurrentIo"/>,
        /// <see cref="AudioClipPipelineOptions.CleanupRetryCount"/> and
        /// <see cref="AudioClipPipelineOptions.CleanupRetryDelay"/>) are read from
        /// <see cref="UnityTempFileManager.Shared"/>, which owns them, so they are current also after a direct
        /// <see cref="UnityTempFileManager.Configure"/>.
        /// </remarks>
        /// <returns>A new copy of the current options.</returns>
        public static AudioClipPipelineOptions GetOptions()
        {
            lock (OptionsLock)
            {
                var options = _options.Clone();
                var temp = UnityTempFileManager.Shared.GetOptions();
                options.TempShardCount = temp.ShardCount;
                options.MaxActiveTempFiles = temp.MaxActiveFiles;
                options.TempMaxConcurrentIo = temp.MaxConcurrentIo;
                options.CleanupRetryCount = temp.CleanupRetryCount;
                options.CleanupRetryDelay = temp.CleanupRetryDelay;
                return options;
            }
        }

        /// <summary>
        /// Replaces the audio options of the process, including the temp-file options of
        /// <see cref="UnityTempFileManager.Shared"/>. This is the entry point for all audio settings. Callable
        /// from any thread.
        /// </summary>
        /// <remarks>
        /// The options are copied, so later changes to <paramref name="options"/> have no effect. They apply to
        /// loads that start afterwards: a load in flight keeps the options and the decode slot it started with,
        /// so after a change of <see cref="AudioClipPipelineOptions.MaxConcurrentDecodes"/> old and new loads
        /// can briefly exceed the new limit together. The temp-file options apply at once, also to the files a
        /// load in flight still writes or deletes. In the Editor each Play session starts from the defaults.
        /// </remarks>
        /// <param name="options">The new options; every value is applied, not only the changed ones.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// A value is out of range (<see cref="AudioClipPipelineOptions.Validate"/>); nothing is changed.
        /// </exception>
        public static void Configure(AudioClipPipelineOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var clone = options.Clone();
            clone.Validate();

            lock (OptionsLock)
            {
                var previousMax = _options.MaxConcurrentDecodes;
                _options = clone;

                if (clone.MaxConcurrentDecodes != previousMax)
                {
                    // The replaced limiter is left to the GC, never disposed: in-flight loads captured
                    // it and still wait on or release it (#1006). Until they finish, old and new
                    // limiters admit loads side by side.
                    _decodeLimiter = new SemaphoreSlim(
                        clone.MaxConcurrentDecodes,
                        clone.MaxConcurrentDecodes);
                }

                // Inside the lock, so concurrent calls cannot mix their audio and temp-file values.
                UnityTempFileManager.Shared.Configure(new UnityTempFileManagerOptions
                {
                    ShardCount = clone.TempShardCount,
                    MaxActiveFiles = clone.MaxActiveTempFiles,
                    MaxConcurrentIo = clone.TempMaxConcurrentIo,
                    CleanupRetryCount = clone.CleanupRetryCount,
                    CleanupRetryDelay = clone.CleanupRetryDelay
                });
            }
        }

        /// <summary>
        /// Converts response bytes into an AudioClip by decoding through managed decoder or Unity's audio loader fallback.
        /// The response must not be disposed before the returned task completes: its body is read until then.
        /// </summary>
        public static async Task<AudioClip> AsAudioClipAsync(
            this UHttpResponse response,
            AudioClipType audioType,
            string clipName = "clip",
            CancellationToken cancellationToken = default)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            if (string.IsNullOrWhiteSpace(clipName))
                throw new ArgumentException("Clip name cannot be null or empty.", nameof(clipName));
            if (response.Body.IsEmpty)
            {
                throw new InvalidOperationException(
                    "Cannot decode AudioClip because response body is empty.");
            }

            EnsureStartupCleanup();
            cancellationToken.ThrowIfCancellationRequested();

            // The first dispatch may come from a worker thread, after the decode limiter or a managed decode (#965).
            MainThreadDispatcher.EnsureCreatedByMainThreadCaller();

            var options = GetOptions();

            // Bounds run before the decode slot and the temp file are taken, so rejected input
            // writes nothing to disk.
            var plan = AudioDecodeBounds.Plan(response.Body, audioType, options);

            var limiter = GetDecodeLimiter();

            await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (plan.AllowInMemoryDecode &&
                    options.EnableThreadedDecode &&
                    response.Body.Length >= options.ThreadedDecodeMinBytes)
                {
                    var managedClip = await TryManagedDecodeAsync(
                        response,
                        audioType,
                        clipName,
                        cancellationToken).ConfigureAwait(false);

                    if (managedClip != null)
                        return managedClip;
                }

                return await DecodeViaUnityTempPathAsync(
                        response,
                        audioType,
                        clipName,
                        plan.Stream,
                        plan.KeepCompressed,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                limiter.Release();
            }
        }

        /// <summary>
        /// Downloads audio and converts it into an AudioClip.
        /// </summary>
        public static async Task<AudioClip> GetAudioClipAsync(
            this UHttpClient client,
            string url,
            AudioClipType audioType,
            string clipName = "clip",
            CancellationToken cancellationToken = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("URL cannot be null or empty.", nameof(url));

            // The clip is created from the thread that completes the download (#965).
            MainThreadDispatcher.EnsureCreatedByMainThreadCaller();

            using var response = await client
                .Get(url)
                .WithHeader("Accept", BuildAcceptHeader(audioType))
                .SendBufferedAsync(cancellationToken).ConfigureAwait(false);

            response.EnsureSuccessStatusCode();
            cancellationToken.ThrowIfCancellationRequested();

            return await response
                .AsAudioClipAsync(audioType, clipName, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Returns a snapshot of the audio temp-file counters, the same as
        /// <see cref="UnityTempFileManager.GetMetrics"/> of <see cref="UnityTempFileManager.Shared"/>.
        /// Callable from any thread.
        /// </summary>
        public static UnityTempFileManagerMetrics GetTempFileMetrics()
        {
            return UnityTempFileManager.Shared.GetMetrics();
        }

        // Each load waits on and releases the instance returned here, so a Configure in between
        // cannot make it release a different semaphore.
        internal static SemaphoreSlim GetDecodeLimiter()
        {
            lock (OptionsLock)
            {
                return _decodeLimiter;
            }
        }

        private static async Task<AudioClip> TryManagedDecodeAsync(
            UHttpResponse response,
            AudioClipType audioType,
            string clipName,
            CancellationToken cancellationToken)
        {
            var contentType = response.Headers?.Get("Content-Type");
            var sourcePath = response.Request?.Uri?.AbsolutePath ?? GetExtension(audioType);

            if (!DecoderRegistry.TryResolveAudioDecoder(
                    contentType,
                    sourcePath,
                    out var decoder,
                    out var reason))
            {
                Debug.LogWarning(
                    "[TurboHTTP] Managed audio decode unavailable (" + reason + "). " +
                    "Falling back to Unity decode temp-file path.");
                return null;
            }

            try
            {
                // The registry's audio decode limiter enforces the routing policy's
                // MaxAudioDecodeConcurrency inside the decode slot (#960); the decode runs on a
                // thread-pool thread (#961).
                var decoded = await DecoderRegistry
                    .DecodeAudioAsync(decoder, response.Body, cancellationToken)
                    .ConfigureAwait(false);

                // Control lane: a full user lane must not fail a clip that is already decoded; the
                // decode limiter bounds how many finalizations are in flight (#994).
                return await MainThreadDispatcher.ExecuteFinalizationAsync(
                    () => CreateAudioClip(decoded, clipName),
                    UnityObjects.Destroy,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    "[TurboHTTP] Managed audio decode failed and will fall back to Unity decode path. " +
                    "Error: " + ex.Message);
                return null;
            }
        }

        private static AudioClip CreateAudioClip(DecodedAudio decoded, string clipName)
        {
            if (decoded == null) throw new ArgumentNullException(nameof(decoded));

            var clip = AudioClip.Create(
                clipName,
                decoded.SampleFrames,
                decoded.Channels,
                decoded.SampleRate,
                stream: false);

            if (!clip.SetData(decoded.Samples, 0))
            {
                UnityObjects.Destroy(clip);
                throw new InvalidOperationException("Failed to push decoded PCM data into AudioClip.");
            }

            clip.name = clipName;
            return clip;
        }

        private static async Task<AudioClip> DecodeViaUnityTempPathAsync(
            UHttpResponse response,
            AudioClipType audioType,
            string clipName,
            bool shouldStream,
            bool keepCompressed,
            CancellationToken cancellationToken)
        {
            if (!UnityTempFileManager.Shared.TryReservePath(GetExtension(audioType), out var tempPath))
            {
                throw new InvalidOperationException(
                    "Audio temp-file manager reached MaxActiveTempFiles limit.");
            }

            // A streamed clip reads the file while it plays, so the loading coroutine claims the
            // file for the clip's lifetime (#96); otherwise it is released here once loading ends.
            var lease = new TempFileLease(tempPath);
            try
            {
                await UnityTempFileManager.Shared
                    .WriteBytesAsync(tempPath, response.Body, cancellationToken)
                    .ConfigureAwait(false);

                return await LoadAudioClipFromFileAsync(
                        lease,
                        audioType,
                        clipName,
                        shouldStream,
                        keepCompressed,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (lease.TryClaim())
                    UnityTempFileManager.Shared.ReleaseAndScheduleDelete(tempPath);
            }
        }

        private static async Task<AudioClip> LoadAudioClipFromFileAsync(
            TempFileLease lease,
            AudioClipType audioType,
            string clipName,
            bool streamAudio,
            bool keepCompressed,
            CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<AudioClip>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken))
                : default;

            try
            {
                await MainThreadDispatcher.ExecuteControlAsync(() =>
                {
                    var fileUri = new Uri(lease.Path).AbsoluteUri;
                    var unityAudioType = ToUnityAudioType(audioType);

                    MainThreadDispatcher.Instance.StartCoroutine(
                        LoadAudioClipCoroutine(
                            lease,
                            fileUri,
                            unityAudioType,
                            clipName,
                            streamAudio,
                            keepCompressed,
                            cancellationToken,
                            tcs));
                }, cancellationToken).ConfigureAwait(false);

                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                registration.Dispose();
            }
        }

        private static IEnumerator LoadAudioClipCoroutine(
            TempFileLease lease,
            string fileUri,
            UnityEngine.AudioType unityAudioType,
            string clipName,
            bool streamAudio,
            bool keepCompressed,
            CancellationToken cancellationToken,
            TaskCompletionSource<AudioClip> tcs)
        {
            using (var request = UnityWebRequestMultimedia.GetAudioClip(fileUri, unityAudioType))
            {
                if (request.downloadHandler is DownloadHandlerAudioClip downloadHandler)
                {
                    downloadHandler.streamAudio = streamAudio;
                    downloadHandler.compressed = keepCompressed && !streamAudio;
                }

                var operation = request.SendWebRequest();

                while (!operation.isDone)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        request.Abort();
                        tcs.TrySetCanceled(cancellationToken);
                        yield break;
                    }

                    yield return null;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    yield break;
                }

                if (request.result != UnityWebRequest.Result.Success)
                {
                    tcs.TrySetException(new InvalidOperationException(
                        "Failed to decode audio clip from temp file '" +
                        fileUri +
                        "'. Error: " +
                        request.error));
                    yield break;
                }

                AudioClip clip = null;
                var claimedFile = false;
                var trackedFile = false;
                try
                {
                    clip = DownloadHandlerAudioClip.GetContent(request);
                    if (clip == null)
                    {
                        tcs.TrySetException(new InvalidOperationException(
                            "Audio decoding returned a null AudioClip."));
                        yield break;
                    }

                    clip.name = clipName;
                    if (streamAudio)
                    {
                        if (!lease.TryClaim())
                        {
                            // The load was cancelled and its file already released: the clip
                            // cannot stream and nobody receives it.
                            UnityObjects.Destroy(clip);
                            tcs.TrySetCanceled(cancellationToken);
                            yield break;
                        }

                        claimedFile = true;
                        StreamedAudioTempFiles.Track(clip, lease.Path);
                        trackedFile = true;
                    }

                    // Cancellation can complete the task while the clip is created; the clip is
                    // then nobody's and is destroyed instead of leaked (#94). A tracked clip's file
                    // is released by the next sweep.
                    if (!tcs.TrySetResult(clip))
                        UnityObjects.Destroy(clip);
                }
                catch (Exception ex)
                {
                    UnityObjects.Destroy(clip);
                    if (claimedFile && !trackedFile)
                        UnityTempFileManager.Shared.ReleaseAndScheduleDelete(lease.Path);
                    tcs.TrySetException(new InvalidOperationException(
                        "Failed to finalize decoded AudioClip.",
                        ex));
                }
            }
        }

        private static UnityEngine.AudioType ToUnityAudioType(AudioClipType audioType)
        {
            switch (audioType)
            {
                case AudioClipType.WAV:
                    return UnityEngine.AudioType.WAV;
                case AudioClipType.MP3:
                    return UnityEngine.AudioType.MPEG;
                case AudioClipType.OGG:
                    return UnityEngine.AudioType.OGGVORBIS;
                case AudioClipType.AIFF:
                    return UnityEngine.AudioType.AIFF;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(audioType),
                        audioType,
                        "Unsupported audio format. Supported values: WAV, MP3, OGG, AIFF.");
            }
        }

        private static string BuildAcceptHeader(AudioClipType audioType)
        {
            switch (audioType)
            {
                case AudioClipType.WAV:
                    return "audio/wav, audio/x-wav";
                case AudioClipType.MP3:
                    return "audio/mpeg, audio/mp3";
                case AudioClipType.OGG:
                    return "audio/ogg, application/ogg";
                case AudioClipType.AIFF:
                    return "audio/aiff, audio/x-aiff";
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(audioType),
                        audioType,
                        "Unsupported audio format. Supported values: WAV, MP3, OGG, AIFF.");
            }
        }

        private static string GetExtension(AudioClipType audioType)
        {
            switch (audioType)
            {
                case AudioClipType.WAV:
                    return ".wav";
                case AudioClipType.MP3:
                    return ".mp3";
                case AudioClipType.OGG:
                    return ".ogg";
                case AudioClipType.AIFF:
                    return ".aiff";
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(audioType),
                        audioType,
                        "Unsupported audio format. Supported values: WAV, MP3, OGG, AIFF.");
            }
        }

        // Called by the first audio use, never at startup (#965).
        private static void EnsureStartupCleanup()
        {
            UnityTempFileManager.Shared.EnsureStartupSweep();
        }
    }
}
