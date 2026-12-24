using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Decoders;

namespace TurboHTTP.Tests.Decoders
{
    /// <summary>
    /// #961: the entry points both asset handlers decode through call the decoder on a thread-pool
    /// thread, and the call ends only after the decoder has, so a pooled body outlives the decode.
    /// </summary>
    [TestFixture]
    public class ManagedDecodeThreadTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [SetUp]
        public void SetUp() => DecoderRegistry.ResetStaticState();

        [TearDown]
        public void TearDown() => DecoderRegistry.ResetStaticState();

        [Test]
        public void DecodeAudioAsync_SynchronousDecoder_RunsOnAPoolThread()
        {
            var onPool = false;
            var decoder = new DelegateAudioDecoder((bytes, token) =>
            {
                onPool = Thread.CurrentThread.IsThreadPoolThread;
                return new WavPcmDecoder().DecodeAsync(bytes, token);
            });

            var decoded = CallFromOwnThread(() => DecoderRegistry.DecodeAudioAsync(
                decoder,
                new ReadOnlySequence<byte>(AudioFixtures.Wav()),
                CancellationToken.None));

            Assert.AreEqual(TaskStatus.RanToCompletion, decoded.Status, "decode: " + decoded.Exception);
            AudioFixtures.AssertDecoded(decoded.Result);
            Assert.IsTrue(onPool, "the decoder ran on the caller's thread");
        }

        [Test]
        public void DecodeAudioAsync_SegmentedBody_IsJoinedOnAPoolThread()
        {
            var wav = AudioFixtures.Wav();
            var first = new ProbedSegment(wav.AsMemory(0, 45), null);
            var last = new ProbedSegment(wav.AsMemory(45), first);

            var decoded = CallFromOwnThread(() => DecoderRegistry.DecodeAudioAsync(
                new WavPcmDecoder(),
                new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length),
                CancellationToken.None));

            Assert.AreEqual(TaskStatus.RanToCompletion, decoded.Status, "decode: " + decoded.Exception);
            AudioFixtures.AssertDecoded(decoded.Result);
            Assert.AreEqual(0, first.ReadsOffPool + last.ReadsOffPool, "the body was joined on the caller's thread");
        }

        [Test]
        public void DecodeImageAsync_SynchronousDecoder_RunsOnAPoolThread()
        {
            var onPool = false;
            var freeSlots = -1;
            var image = new DecodedImage(1, 1, new byte[4]);
            var decoder = new DelegateImageDecoder((bytes, token) =>
            {
                onPool = Thread.CurrentThread.IsThreadPoolThread;
                freeSlots = DecoderRegistry.GetImageDecodeLimiter().CurrentCount;
                return Task.FromResult(image);
            });

            var decoded = CallFromOwnThread(() => DecoderRegistry.DecodeImageAsync(
                decoder,
                new byte[] { 1 },
                CancellationToken.None));

            Assert.AreEqual(TaskStatus.RanToCompletion, decoded.Status, "decode: " + decoded.Exception);
            Assert.AreSame(image, decoded.Result);
            Assert.IsTrue(onPool, "the decoder ran on the caller's thread");
            var slots = DecoderRegistry.GetRoutingPolicy().MaxImageDecodeConcurrency;
            Assert.AreEqual(slots - 1, freeSlots, "the decode holds a slot");
            Assert.AreEqual(slots, DecoderRegistry.GetImageDecodeLimiter().CurrentCount, "the slot was returned");
        }

        [Test]
        public void TextureHandlerDecodeAsync_SynchronousDecoder_RunsOnAPoolThread()
        {
            var onPool = false;
            using var cts = new CancellationTokenSource();
            // Ends canceled, so the handler creates no texture.
            var decoder = new DelegateImageDecoder((bytes, token) =>
            {
                onPool = Thread.CurrentThread.IsThreadPoolThread;
                cts.Cancel();
                return Task.FromCanceled<DecodedImage>(token);
            });

            var decoded = CallFromOwnThread(() => Texture2DHandler.DecodeAsync(
                decoder,
                "image/x-test",
                new Texture2DHandler.DecodeInput(new byte[] { 1, 2, 3, 4 }, new TextureOptions()),
                cts.Token));

            Assert.IsTrue(decoded.IsCanceled, "cancellation is not a decode failure: " + decoded.Exception);
            Assert.IsTrue(onPool, "the decoder ran on the caller's thread");
        }

        [Test]
        public void DecodeAudioAsync_CancelledWhileDecoding_CompletesOnlyAfterTheDecoder()
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var cts = new CancellationTokenSource();
            var decoder = new DelegateAudioDecoder((bytes, _) =>
            {
                entered.Set();
                release.Wait(Bound);
                return new WavPcmDecoder().DecodeAsync(bytes, CancellationToken.None);
            });

            Task<DecodedAudio> decoded;
            try
            {
                decoded = DecoderRegistry.DecodeAudioAsync(
                    decoder, new ReadOnlySequence<byte>(AudioFixtures.Wav()), cts.Token);
                Assert.IsTrue(entered.Wait(Bound), "the decoder runs");

                cts.Cancel();

                Assert.IsFalse(decoded.IsCompleted, "the body is still being read");
                Assert.AreEqual(
                    DecoderRegistry.GetRoutingPolicy().MaxAudioDecodeConcurrency - 1,
                    DecoderRegistry.GetAudioDecodeLimiter().CurrentCount,
                    "the slot is still held");
            }
            finally
            {
                release.Set();
            }

            Assert.IsTrue(SpinWait.SpinUntil(() => decoded.IsCompleted, Bound));
            Assert.AreEqual(TaskStatus.RanToCompletion, decoded.Status, "decode: " + decoded.Exception);
            AudioFixtures.AssertDecoded(decoded.Result);
            Assert.AreEqual(
                DecoderRegistry.GetRoutingPolicy().MaxAudioDecodeConcurrency,
                DecoderRegistry.GetAudioDecodeLimiter().CurrentCount,
                "the slot was returned");
        }

        [Test]
        public void DecodeAsync_DecoderThatThrowsOrReturnsNull_FailsInsteadOfCanceling()
        {
            var throwing = CallFromOwnThread(() => DecoderRegistry.DecodeAudioAsync(
                new DelegateAudioDecoder((_, __) => throw new NotSupportedException("no")),
                new ReadOnlySequence<byte>(new byte[] { 1 }),
                CancellationToken.None));
            var nullAudio = CallFromOwnThread(() => DecoderRegistry.DecodeAudioAsync(
                new DelegateAudioDecoder((_, __) => null),
                new ReadOnlySequence<byte>(new byte[] { 1 }),
                CancellationToken.None));
            var nullImage = CallFromOwnThread(() => DecoderRegistry.DecodeImageAsync(
                new DelegateImageDecoder((_, __) => null),
                new byte[] { 1 },
                CancellationToken.None));

            Assert.IsInstanceOf<NotSupportedException>(throwing.Exception?.InnerException);
            Assert.AreEqual(TaskStatus.Faulted, nullAudio.Status, "a handler falls back to Unity on a failure only");
            Assert.AreEqual(TaskStatus.Faulted, nullImage.Status, "a handler falls back to Unity on a failure only");
        }

        // The caller is a thread that is certainly not a pool thread, whatever the test runner uses.
        private static Task<T> CallFromOwnThread<T>(Func<Task<T>> decode)
        {
            Task<T> task = null;
            var caller = new Thread(() => task = decode()) { IsBackground = true };
            caller.Start();
            Assert.IsTrue(caller.Join(Bound), "the call returns");
            Assert.IsNotNull(task);
            Assert.IsTrue(SpinWait.SpinUntil(() => task.IsCompleted, Bound), "the decode ends");
            return task;
        }

        // Counts the reads of its bytes that happen outside the thread pool.
        private sealed class ProbedSegment : ReadOnlySequenceSegment<byte>
        {
            private readonly ProbedMemory _memory;

            internal ProbedSegment(Memory<byte> bytes, ProbedSegment previous)
            {
                _memory = new ProbedMemory(bytes);
                Memory = _memory.Memory;
                _memory.Reset();
                if (previous == null)
                    return;

                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }

            internal int ReadsOffPool => _memory.ReadsOffPool;
        }

        private sealed class ProbedMemory : MemoryManager<byte>
        {
            private readonly Memory<byte> _bytes;
            private int _readsOffPool;

            internal ProbedMemory(Memory<byte> bytes)
            {
                _bytes = bytes;
            }

            internal int ReadsOffPool => Volatile.Read(ref _readsOffPool);

            internal void Reset() => Volatile.Write(ref _readsOffPool, 0);

            public override Span<byte> GetSpan()
            {
                if (!Thread.CurrentThread.IsThreadPoolThread)
                    Interlocked.Increment(ref _readsOffPool);
                return _bytes.Span;
            }

            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

            public override void Unpin()
            {
            }

            protected override void Dispose(bool disposing)
            {
            }
        }

        private sealed class DelegateAudioDecoder : IAudioDecoder
        {
            private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task<DecodedAudio>> _decode;

            internal DelegateAudioDecoder(Func<ReadOnlyMemory<byte>, CancellationToken, Task<DecodedAudio>> decode)
            {
                _decode = decode;
            }

            public string Id => "test-audio";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedAudio> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken) =>
                _decode(encodedBytes, cancellationToken);

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }

        private sealed class DelegateImageDecoder : IImageDecoder
        {
            private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task<DecodedImage>> _decode;

            internal DelegateImageDecoder(Func<ReadOnlyMemory<byte>, CancellationToken, Task<DecodedImage>> decode)
            {
                _decode = decode;
            }

            public string Id => "test-image";

            public bool CanDecode(string contentType, string fileExtension) => true;

            public Task<DecodedImage> DecodeAsync(ReadOnlyMemory<byte> encodedBytes, CancellationToken cancellationToken) =>
                _decode(encodedBytes, cancellationToken);

            public Task WarmupAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }
}
