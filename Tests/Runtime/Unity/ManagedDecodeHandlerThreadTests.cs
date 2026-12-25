using System;
using System.Collections;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Core;
using TurboHTTP.Tests.Decoders;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Decoders;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #961: a managed audio load started on the main thread decodes on a thread-pool thread and
    /// creates its clip on the main thread. The texture handler's counterpart needs no engine and is
    /// in <see cref="ManagedDecodeThreadTests"/>.
    /// </summary>
    public class ManagedDecodeHandlerThreadTests
    {
        private const float WaitBoundSeconds = 30f;

        private AudioClipPipelineOptions _originalAudioOptions;

        [SetUp]
        public void SetUp()
        {
            DecoderRegistry.ResetStaticState();
            _originalAudioOptions = AudioClipHandler.GetOptions();
        }

        [TearDown]
        public void TearDown()
        {
            AudioClipHandler.Configure(_originalAudioOptions);
            DecoderRegistry.ResetStaticState();
        }

        [UnityTest]
        public IEnumerator AsAudioClipAsync_FromTheMainThread_DecodesOnAPoolThread()
        {
            using var logged = new ErrorLogRecorder(includeWarnings: true);
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var decoder = new ProbingWavDecoder();
            DecoderRegistry.Initialize(builder => builder.AddAudioDecoder(decoder));
            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                EnableThreadedDecode = true,
                ThreadedDecodeMinBytes = 1
            });

            var headers = new HttpHeaders();
            headers.Set("Content-Type", "audio/wav");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/clip.wav"));
            // The second cut splits a sample.
            var body = SegmentedBody.Cut(AudioFixtures.Wav(), 20, 45);
            using (var response = new UHttpResponse(HttpStatusCode.OK, headers, body, null, TimeSpan.Zero, request))
            {
                Assert.IsFalse(Thread.CurrentThread.IsThreadPoolThread, "the caller is the main thread");
                var task = response.AsAudioClipAsync(AudioClipType.WAV, "threaded");
                var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
                while (!task.IsCompleted && Time.realtimeSinceStartup < deadline)
                    yield return null;

                Assert.AreEqual(TaskStatus.RanToCompletion, task.Status, "load: " + task.Exception);
                var clip = task.Result;
                try
                {
                    Assert.AreEqual(1, decoder.Calls);
                    Assert.IsTrue(decoder.RanOnPoolThread, "the decoder ran on the main thread");
                    Assert.AreEqual(2, clip.samples);
                    Assert.AreEqual(44100, clip.frequency);
                    logged.AssertNone("a threaded audio load logs no warning or error");
                }
                finally
                {
                    UnityEngine.Object.Destroy(clip);
                }
            }
        }

        private sealed class ProbingWavDecoder : IAudioDecoder
        {
            private readonly WavPcmDecoder _inner = new WavPcmDecoder();
            private int _calls;
            private volatile bool _ranOnPoolThread;

            public int Calls => Volatile.Read(ref _calls);

            public bool RanOnPoolThread => _ranOnPoolThread;

            public string Id => "test-probing-wav";

            public bool CanDecode(string contentType, string fileExtension) => _inner.CanDecode(contentType, fileExtension);

            public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
            {
                _ranOnPoolThread = Thread.CurrentThread.IsThreadPoolThread;
                Interlocked.Increment(ref _calls);
                return _inner.DecodeAsync(encodedBytes, cancellationToken);
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
