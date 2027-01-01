using System;
using System.Buffers;
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Decoders;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #961: measures the main thread's time while a large WAV is decoded by the managed decoder. The decoder waits
    /// at two gates, so the frames of the decode and the frames that create the clip are timed apart. Times are
    /// recorded, not gated: a single host frame can be long for reasons of its own.
    /// </summary>
    public class WavDecodeMainThreadTimeTests
    {
        private const int DataBytes = 10 * 1024 * 1024;
        private const int Channels = 2;
        private const int BytesPerFrame = Channels * sizeof(short);
        private const int SampleRate = 44100;
        private const int IdleFrames = 30;
        private const float WaitBoundSeconds = 30f;

        private AudioClipPipelineOptions _originalAudioOptions;
        private int _vSyncCount;
        private int _targetFrameRate;

        [SetUp]
        public void SetUp()
        {
            DecoderRegistry.ResetStaticState();
            _originalAudioOptions = AudioClipHandler.GetOptions();

            // Under a vsync or frame-rate cap, main-thread work fits in a frame's wait and no frame gets longer.
            _vSyncCount = QualitySettings.vSyncCount;
            _targetFrameRate = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = Application.isMobilePlatform ? 120 : -1;
        }

        [TearDown]
        public void TearDown()
        {
            QualitySettings.vSyncCount = _vSyncCount;
            Application.targetFrameRate = _targetFrameRate;
            AudioClipHandler.Configure(_originalAudioOptions);
            DecoderRegistry.ResetStaticState();
        }

        [UnityTest]
        public IEnumerator LargeWav_ManagedDecode_RecordsMainThreadTime()
        {
            using var logged = new ErrorLogRecorder(includeWarnings: true);
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var decoder = new GatedWavDecoder();
            DecoderRegistry.Initialize(builder => builder.AddAudioDecoder(decoder));
            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                EnableThreadedDecode = true,
                ThreadedDecodeMinBytes = 1,
                // By default a clip this large streams from a temp file and no managed decode runs.
                EnableStreamingForLargeClips = false
            });

            var wav = BuildPcm16Wav();
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "audio/wav");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/large.wav"));

            var body = new ReadOnlySequence<byte>(wav);

            using (var response = new UHttpResponse(HttpStatusCode.OK, headers, body, null, TimeSpan.Zero, request))
            {
                AudioClip clip = null;
                try
                {
                    GC.Collect();
                    var idle = new FrameTimes();
                    for (var i = 0; i < IdleFrames; i++)
                    {
                        yield return null;
                        idle.Tick();
                    }

                    var callStart = Stopwatch.GetTimestamp();
                    var task = response.AsAudioClipAsync(AudioClipType.WAV, "large");
                    var callMs = MillisecondsSince(callStart);
                    Assert.IsFalse(task.IsCompleted, "the call returned before the decode: " + task.Exception);

                    var decoding = new FrameTimes();
                    var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                    decoder.Start.Set();
                    do
                    {
                        yield return null;
                        decoding.Tick();
                    }
                    while (!decoder.HasDecoded && !task.IsCompleted && Time.realtimeSinceStartup < deadline);

                    Assert.IsTrue(decoder.HasDecoded, "the managed decoder finished: " + task.Exception);

                    var finishing = new FrameTimes();
                    deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                    decoder.Finish.Set();
                    do
                    {
                        yield return null;
                        finishing.Tick();
                    }
                    while (!task.IsCompleted && Time.realtimeSinceStartup < deadline);

                    Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, "load: " + task.Exception);
                    clip = task.Result;
                    Assert.IsTrue(decoder.RanOnPoolThread, "the decoder ran on the main thread");
                    Assert.AreEqual(DataBytes / BytesPerFrame, clip.samples);
                    Assert.AreEqual(Channels, clip.channels);
                    logged.AssertNone("the managed path ran, with no fallback to Unity's loader");

                    // For comparison: the same decode run on the main thread, which is what the fix removed.
                    var inlineStart = Stopwatch.GetTimestamp();
                    var inline = new WavPcmDecoder().DecodeAsync(wav, CancellationToken.None);
                    var inlineMs = MillisecondsSince(inlineStart);
                    Assert.IsTrue(inline.IsCompleted, "the WAV decoder is synchronous");

                    var budgets = ReliabilityBudgets.Current;
                    budgets.Record("unity_wav_decode_source_bytes", wav.Length, "bytes");
                    budgets.Record("unity_wav_decode_main_call_ms", callMs, "ms");
                    budgets.Record("unity_wav_decode_idle_frame_max_ms", idle.MaxMs, "ms");
                    budgets.Record("unity_wav_decode_frame_max_ms", decoding.MaxMs, "ms");
                    budgets.Record("unity_wav_decode_frames", decoding.Count, "frames");
                    budgets.Record("unity_wav_decode_worker_ms", decoder.DecodeMs, "ms");
                    budgets.Record("unity_wav_decode_clip_create_frame_max_ms", finishing.MaxMs, "ms");
                    budgets.Record("unity_wav_decode_inline_main_ms", inlineMs, "ms");
                }
                finally
                {
                    // A failed assertion must not leave a pool thread at a gate.
                    decoder.Start.Set();
                    decoder.Finish.Set();
                    if (clip != null)
                        UnityEngine.Object.Destroy(clip);
                }
            }
        }

        private static double MillisecondsSince(long start) =>
            (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

        private static byte[] BuildPcm16Wav()
        {
            var wav = new byte[44 + DataBytes];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
            WriteInt32(wav, 4, 36 + DataBytes);
            Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
            WriteInt32(wav, 16, 16);
            wav[20] = 1; // PCM
            wav[22] = Channels;
            WriteInt32(wav, 24, SampleRate);
            WriteInt32(wav, 28, SampleRate * BytesPerFrame);
            wav[32] = BytesPerFrame;
            wav[34] = 16;
            Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
            WriteInt32(wav, 40, DataBytes);
            for (var i = 44; i < wav.Length; i++)
                wav[i] = (byte)(i * 31);
            return wav;
        }

        private static void WriteInt32(byte[] target, int offset, int value)
        {
            for (var i = 0; i < 4; i++)
                target[offset + i] = (byte)(value >> (8 * i));
        }

        /// <summary>The time between one frame's resume and the next, on the main thread.</summary>
        private sealed class FrameTimes
        {
            private long _last = Stopwatch.GetTimestamp();

            internal int Count { get; private set; }
            internal double MaxMs { get; private set; }

            internal void Tick()
            {
                var now = Stopwatch.GetTimestamp();
                MaxMs = Math.Max(MaxMs, (now - _last) * 1000d / Stopwatch.Frequency);
                _last = now;
                Count++;
            }
        }

        /// <summary>
        /// The WAV decoder held at <see cref="Start"/> until the test releases it, and holding its result at
        /// <see cref="Finish"/>, so no clip is created while the decode's frames are timed.
        /// </summary>
        private sealed class GatedWavDecoder : IAudioDecoder
        {
            private const int GateBoundMs = 10000;

            internal readonly ManualResetEventSlim Start = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Finish = new ManualResetEventSlim();

            private readonly WavPcmDecoder _inner = new WavPcmDecoder();
            private double _decodeMs;
            private volatile bool _hasDecoded;
            private volatile bool _ranOnPoolThread;

            public bool HasDecoded => _hasDecoded;

            public bool RanOnPoolThread => _ranOnPoolThread;

            /// <summary>Read it once <see cref="HasDecoded"/> is true.</summary>
            public double DecodeMs => _decodeMs;

            public string Id => "test-gated-wav";

            public bool CanDecode(string contentType, string fileExtension) => _inner.CanDecode(contentType, fileExtension);

            public async Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
            {
                _ranOnPoolThread = Thread.CurrentThread.IsThreadPoolThread;
                if (!Start.Wait(GateBoundMs, cancellationToken))
                    throw new TimeoutException("The decode was not released: is the caller's thread blocked in it?");

                var start = Stopwatch.GetTimestamp();
                var decoded = await _inner.DecodeAsync(encodedBytes, cancellationToken).ConfigureAwait(false);
                _decodeMs = MillisecondsSince(start);
                _hasDecoded = true;

                if (!Finish.Wait(GateBoundMs, cancellationToken))
                    throw new TimeoutException("The decoded audio was not released.");
                return decoded;
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
