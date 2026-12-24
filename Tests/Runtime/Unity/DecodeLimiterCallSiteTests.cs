using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// The texture and audio handlers run their managed decodes through the registry's decode
    /// limiters, so the routing policy's MaxImageDecodeConcurrency and MaxAudioDecodeConcurrency
    /// bound the handlers themselves, not only direct registry calls (#960). Every decode here
    /// ends cancelled, so no Unity object is created and no main-thread finalization runs.
    /// </summary>
    public class DecodeLimiterCallSiteTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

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

        [Test]
        public void TextureDecodeAsync_MaxImageDecodeConcurrencyOne_SecondManagedDecodeWaitsForTheSlot()
        {
            DecoderRegistry.Initialize(builder => builder.SetMaxImageDecodeConcurrency(1));
            var decoder = new CancellableImageDecoder();
            using var firstCts = new CancellationTokenSource();
            using var waiterCts = new CancellationTokenSource();

            var first = Texture2DHandler.DecodeAsync(decoder, "image/x-test", NewDecodeInput(), firstCts.Token);
            Assert.IsTrue(SpinWait.SpinUntil(() => decoder.Entered == 1 || first.IsCompleted, Bound));
            Assert.IsFalse(first.IsCompleted, "the first decode is inside the managed decoder: " + first.Exception);
            Assert.AreEqual(0, DecoderRegistry.GetImageDecodeLimiter().CurrentCount, "the first decode holds the only slot");

            var waiter = Texture2DHandler.DecodeAsync(decoder, "image/x-test", NewDecodeInput(), waiterCts.Token);

            Assert.AreEqual(1, decoder.Entered, "the second managed decode waits for the only image slot");
            Assert.IsFalse(waiter.IsCompleted);

            waiterCts.Cancel();
            Assert.IsTrue(SpinWait.SpinUntil(() => waiter.IsCompleted, Bound));
            Assert.IsTrue(waiter.IsCanceled, "a cancelled waiter never runs the decoder: " + waiter.Exception);
            Assert.AreEqual(1, decoder.Entered);

            firstCts.Cancel();
            Assert.IsTrue(SpinWait.SpinUntil(() => first.IsCompleted, Bound));
            Assert.IsTrue(first.IsCanceled, "the in-flight decode observes cancellation: " + first.Exception);
            Assert.AreEqual(1, DecoderRegistry.GetImageDecodeLimiter().CurrentCount, "the slot was returned");
        }

        [Test]
        public void AsAudioClipAsync_MaxAudioDecodeConcurrencyOne_SecondManagedDecodeWaitsForTheSlot()
        {
            var decoder = new CancellableAudioDecoder();
            DecoderRegistry.Initialize(builder => builder
                .AddAudioDecoder(decoder)
                .SetMaxAudioDecodeConcurrency(1));

            // Two handler slots, so only the registry limiter can hold the second load back.
            AudioClipHandler.Configure(new AudioClipPipelineOptions
            {
                MaxConcurrentDecodes = 2,
                EnableThreadedDecode = true,
                ThreadedDecodeMinBytes = 1
            });

            using var firstCts = new CancellationTokenSource();
            using var waiterCts = new CancellationTokenSource();

            var first = CreateWavResponse().AsAudioClipAsync(AudioClipType.WAV, "first", firstCts.Token);
            Assert.IsTrue(SpinWait.SpinUntil(() => decoder.Entered == 1 || first.IsCompleted, Bound));
            Assert.IsFalse(first.IsCompleted, "the first load is inside the managed decoder: " + first.Exception);
            Assert.AreEqual(0, DecoderRegistry.GetAudioDecodeLimiter().CurrentCount, "the first decode holds the only slot");

            var waiter = CreateWavResponse().AsAudioClipAsync(AudioClipType.WAV, "waiter", waiterCts.Token);
            Assert.AreEqual(1, decoder.Entered, "the second managed decode waits for the only audio slot");
            Assert.IsFalse(waiter.IsCompleted, "the second load is waiting: " + waiter.Exception);

            waiterCts.Cancel();
            Assert.IsTrue(SpinWait.SpinUntil(() => waiter.IsCompleted, Bound));
            Assert.IsTrue(waiter.IsCanceled, "a cancelled waiter never runs the decoder: " + waiter.Exception);
            Assert.AreEqual(1, decoder.Entered);

            firstCts.Cancel();
            Assert.IsTrue(SpinWait.SpinUntil(() => first.IsCompleted, Bound));
            Assert.IsTrue(first.IsCanceled, "the in-flight decode observes cancellation: " + first.Exception);
            Assert.AreEqual(1, DecoderRegistry.GetAudioDecodeLimiter().CurrentCount, "the slot was returned");
        }

        private static Texture2DHandler.DecodeInput NewDecodeInput()
        {
            return new Texture2DHandler.DecodeInput(new byte[] { 0x01, 0x02, 0x03, 0x04 }, new TextureOptions());
        }

        private static UHttpResponse CreateWavResponse()
        {
            // 16-bit mono PCM WAV with 100 samples: small enough to decode in memory.
            const int dataBytes = 200;
            var bytes = new byte[44 + dataBytes];
            WriteAscii(bytes, 0, "RIFF");
            WriteInt32LittleEndian(bytes, 4, 36 + dataBytes);
            WriteAscii(bytes, 8, "WAVE");
            WriteAscii(bytes, 12, "fmt ");
            WriteInt32LittleEndian(bytes, 16, 16);
            bytes[20] = 1; // PCM
            bytes[22] = 1; // channels
            WriteInt32LittleEndian(bytes, 24, 22050);
            WriteInt32LittleEndian(bytes, 28, 22050 * 2);
            bytes[32] = 2; // block align
            bytes[34] = 16; // bits per sample
            WriteAscii(bytes, 36, "data");
            WriteInt32LittleEndian(bytes, 40, dataBytes);

            var headers = new HttpHeaders();
            headers.Set("Content-Type", "audio/wav");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/clip.wav"));
            return new UHttpResponse(HttpStatusCode.OK, headers, bytes, TimeSpan.Zero, request);
        }

        private static void WriteAscii(byte[] bytes, int offset, string value)
        {
            for (var i = 0; i < value.Length; i++)
                bytes[offset + i] = (byte)value[i];
        }

        private static void WriteInt32LittleEndian(byte[] bytes, int offset, int value)
        {
            bytes[offset] = (byte)value;
            bytes[offset + 1] = (byte)(value >> 8);
            bytes[offset + 2] = (byte)(value >> 16);
            bytes[offset + 3] = (byte)(value >> 24);
        }

        // Stays in DecodeAsync until its call's token is cancelled.
        private sealed class CancellableImageDecoder : IImageDecoder
        {
            private int _entered;

            public int Entered => Volatile.Read(ref _entered);

            public string Id => "test-cancellable-image";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _entered);
                var pending = new TaskCompletionSource<DecodedImage>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
                return pending.Task;
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        private sealed class CancellableAudioDecoder : IAudioDecoder
        {
            private int _entered;

            public int Entered => Volatile.Read(ref _entered);

            public string Id => "test-cancellable-audio";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _entered);
                var pending = new TaskCompletionSource<DecodedAudio>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
                return pending.Task;
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
