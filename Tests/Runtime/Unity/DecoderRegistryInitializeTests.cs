using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="DecoderRegistry.Initialize"/> with a configure callback after the registry has
    /// bootstrapped throws instead of silently dropping the callback; a call without one stays a
    /// no-op (#959). Custom decoders resolve before the built-in ones, and the routing policy's
    /// decode concurrency is enforced (#960).
    /// </summary>
    public class DecoderRegistryInitializeTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [SetUp]
        public void SetUp() => DecoderRegistry.ResetStaticState();

        [TearDown]
        public void TearDown() => DecoderRegistry.ResetStaticState();

        [Test]
        public void Initialize_WithConfigureAfterBootstrap_ThrowsAndDoesNotInvokeCallback()
        {
            DecoderRegistry.BootstrapDefaults();
            var invoked = false;

            var ex = Assert.Throws<InvalidOperationException>(
                () => DecoderRegistry.Initialize(builder =>
                {
                    invoked = true;
                    builder.AddImageDecoder(new NoopImageDecoder());
                }));

            StringAssert.Contains("already initialized", ex.Message);
            Assert.IsFalse(invoked, "a late callback is rejected, not run against a sealed registry");
        }

        [Test]
        public void Initialize_WithConfigureCalledTwice_SecondCallThrows()
        {
            var calls = 0;
            DecoderRegistry.Initialize(_ => calls++);

            Assert.Throws<InvalidOperationException>(() => DecoderRegistry.Initialize(_ => calls++));
            Assert.AreEqual(1, calls);
        }

        [Test]
        public void Initialize_WithoutConfigureAfterBootstrap_IsNoOp()
        {
            var calls = 0;
            DecoderRegistry.Initialize(_ => calls++);

            Assert.DoesNotThrow(() => DecoderRegistry.Initialize());
            Assert.DoesNotThrow(DecoderRegistry.BootstrapDefaults);
            Assert.AreEqual(1, calls);
        }

        [Test]
        public void Initialize_WithConfigureBeforeBootstrap_InvokesCallback()
        {
            var calls = 0;

            DecoderRegistry.Initialize(_ => calls++);

            Assert.AreEqual(1, calls);
        }

        // #960: resolution takes the first CanDecode match, and the built-in WAV decoder used to be first.
        [Test]
        public void TryResolveAudioDecoder_CustomWavDecoder_WinsOverBuiltIn()
        {
            var custom = new AcceptAllAudioDecoder();
            DecoderRegistry.Initialize(builder => builder.AddAudioDecoder(custom));

            var resolved = DecoderRegistry.TryResolveAudioDecoder("audio/wav", "clip.wav", out var decoder, out var reason);

            Assert.IsTrue(resolved, reason);
            Assert.AreSame(custom, decoder, "the custom decoder precedes the built-in WavPcmDecoder");
        }

        [Test]
        public void TryResolveAudioDecoder_RegisteredBeforeBootstrap_WinsOverBuiltIn()
        {
            var custom = new AcceptAllAudioDecoder();
            DecoderRegistry.RegisterAudioDecoder(custom);

            Assert.IsTrue(DecoderRegistry.TryResolveAudioDecoder("audio/wav", "clip.wav", out var decoder, out var reason), reason);
            Assert.AreSame(custom, decoder);
        }

        [Test]
        public void TryResolveImageDecoder_CustomPngDecoder_WinsOverBuiltIn()
        {
            var custom = new GatedImageDecoder();
            DecoderRegistry.Initialize(builder => builder.AddImageDecoder(custom));

            Assert.IsTrue(DecoderRegistry.TryResolveImageDecoder("image/png", "image.png", out var decoder, out var reason), reason);
            Assert.AreSame(custom, decoder);
        }

        [Test]
        public void TryResolveAudioDecoder_CustomDecoderDeclines_BuiltInStillResolves()
        {
            DecoderRegistry.Initialize(builder => builder.AddAudioDecoder(new DecliningAudioDecoder()));

            Assert.IsTrue(DecoderRegistry.TryResolveAudioDecoder("audio/wav", "clip.wav", out var decoder, out var reason), reason);
            StringAssert.Contains("wav", decoder.Id.ToLowerInvariant());
        }

        [Test]
        public void SetDecodeConcurrency_BelowOne_Throws()
        {
            var builder = new DecoderRegistryBuilder();

            Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetMaxImageDecodeConcurrency(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.SetMaxAudioDecodeConcurrency(-1));
        }

        [Test]
        public void DecodeLimiters_WithoutOverride_UsePlatformPolicy()
        {
            var policy = DecoderRegistry.GetRoutingPolicy();

            Assert.AreEqual(policy.MaxImageDecodeConcurrency, DecoderRegistry.GetImageDecodeLimiter().CurrentCount);
            Assert.AreEqual(policy.MaxAudioDecodeConcurrency, DecoderRegistry.GetAudioDecodeLimiter().CurrentCount);
        }

        // #960: MaxImageDecodeConcurrency used to be assigned and never read.
        [Test]
        public void DecodeImageAsync_MaxImageDecodeConcurrencyOne_SecondDecodeWaitsForTheFirst()
        {
            DecoderRegistry.Initialize(builder => builder.SetMaxImageDecodeConcurrency(1));
            Assert.AreEqual(1, DecoderRegistry.GetRoutingPolicy().MaxImageDecodeConcurrency);
            var decoder = new GatedImageDecoder();

            var first = DecoderRegistry.DecodeImageAsync(decoder, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
            Assert.IsTrue(SpinWait.SpinUntil(() => decoder.Entered == 1, Bound), "the first decode runs");
            Assert.AreEqual(0, DecoderRegistry.GetImageDecodeLimiter().CurrentCount, "the first decode holds the only slot");
            var second = DecoderRegistry.DecodeImageAsync(decoder, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

            Assert.AreEqual(1, decoder.Entered, "the second decode waits for the only slot");
            Assert.IsFalse(second.IsCompleted);

            decoder.Open();

            // Release hands the slot to the second decode on another thread, so it can complete
            // before the first decode's own result is set: wait for both.
            Assert.IsTrue(
                SpinWait.SpinUntil(() => first.IsCompleted && second.IsCompleted, Bound),
                "the second decode gets the freed slot");
            Assert.AreEqual(TaskStatus.RanToCompletion, first.Status, first.Exception?.ToString());
            Assert.AreEqual(TaskStatus.RanToCompletion, second.Status, second.Exception?.ToString());
            Assert.AreEqual(2, decoder.Entered);
            Assert.AreEqual(1, DecoderRegistry.GetImageDecodeLimiter().CurrentCount, "both slots were returned");
        }

        [Test]
        public void DecodeAudioAsync_MaxAudioDecodeConcurrencyOne_CancelledWaiterReturnsNoSlot()
        {
            DecoderRegistry.Initialize(builder => builder.SetMaxAudioDecodeConcurrency(1));
            Assert.AreEqual(1, DecoderRegistry.GetRoutingPolicy().MaxAudioDecodeConcurrency);
            var decoder = new GatedAudioDecoder();
            using var cts = new CancellationTokenSource();

            var first = DecoderRegistry.DecodeAudioAsync(decoder, ReadOnlySequence<byte>.Empty, CancellationToken.None);
            Assert.IsTrue(SpinWait.SpinUntil(() => decoder.Entered == 1, Bound), "the first decode runs");
            Assert.AreEqual(0, DecoderRegistry.GetAudioDecodeLimiter().CurrentCount, "the first decode holds the only slot");
            var waiter = DecoderRegistry.DecodeAudioAsync(decoder, ReadOnlySequence<byte>.Empty, cts.Token);
            Assert.AreEqual(1, decoder.Entered, "the second decode waits for the only slot");

            cts.Cancel();
            Assert.IsTrue(SpinWait.SpinUntil(() => waiter.IsCompleted, Bound));
            Assert.IsTrue(waiter.IsCanceled, "a cancelled waiter never runs the decoder");

            decoder.Open();
            Assert.IsTrue(SpinWait.SpinUntil(() => first.IsCompleted, Bound));
            Assert.AreEqual(TaskStatus.RanToCompletion, first.Status, first.Exception?.ToString());
            Assert.AreEqual(1, decoder.Entered);
            Assert.AreEqual(1, DecoderRegistry.GetAudioDecodeLimiter().CurrentCount, "the slot count is intact");
        }

        private sealed class GatedImageDecoder : IImageDecoder
        {
            private readonly TaskCompletionSource<DecodedImage> _gate =
                new TaskCompletionSource<DecodedImage>(TaskCreationOptions.RunContinuationsAsynchronously);

            private int _entered;

            public int Entered => Volatile.Read(ref _entered);

            public string Id => "test-gated-image";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _entered);
                return _gate.Task;
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public void Open() => _gate.TrySetResult(null);
        }

        private sealed class GatedAudioDecoder : IAudioDecoder
        {
            private readonly TaskCompletionSource<DecodedAudio> _gate =
                new TaskCompletionSource<DecodedAudio>(TaskCreationOptions.RunContinuationsAsynchronously);

            private int _entered;

            public int Entered => Volatile.Read(ref _entered);

            public string Id => "test-gated-audio";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _entered);
                return _gate.Task;
            }

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public void Open() => _gate.TrySetResult(null);
        }

        private sealed class AcceptAllAudioDecoder : IAudioDecoder
        {
            public string Id => "test-accept-all-audio";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken) =>
                Task.FromException<DecodedAudio>(new NotSupportedException());

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        private sealed class DecliningAudioDecoder : IAudioDecoder
        {
            public string Id => "test-declining-audio";

            public bool CanDecode(string contentType, string fileExtension) => false;

            public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken) =>
                Task.FromException<DecodedAudio>(new NotSupportedException());

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        private sealed class NoopImageDecoder : IImageDecoder
        {
            public string Id => "test-noop";

            public bool CanDecode(string contentType, string fileExtension) => false;

            public Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken) =>
                Task.FromException<DecodedImage>(new NotSupportedException());

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
