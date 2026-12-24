using System;
using System.Buffers;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Core;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Decoders
{
    /// <summary>
    /// #998: the image header is read from the body segments, the body is copied at most once and only after
    /// every limit passed, and the response is released before its decode waits in the scheduler queue.
    /// No engine object is created here; the decode itself is covered by TextureBodyCopyDecodeTests.
    /// </summary>
    [TestFixture]
    public class TextureBodyCopyTests
    {
        private const int SegmentSize = 16 * 1024;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        public void OverPixelLimit_IsRejectedWithoutFlatteningTheBody([Values(false, true)] bool jpeg)
        {
            var body = new CountedBody(jpeg ? Jpeg(4096, 4097, 100_000) : Png(4096, 4097, 100_000), SegmentSize);
            using var response = Response(body.Sequence, jpeg ? "image/jpeg" : "image/png");

            Assert.Throws<TextureDecodeLimitException>(
                () => Texture2DHandler.PrepareDecodeInput(response, new TextureOptions()));

            Assert.AreEqual(0, body.Flattenings, "the body was joined to read its header");
        }

        [Test]
        public void WithinLimits_BodyIsCopiedOnce([Values(false, true)] bool outlivesResponse)
        {
            var image = Png(64, 32, 100_000);
            var body = new CountedBody(image, SegmentSize);
            using var response = Response(body.Sequence, "image/png");

            var input = Texture2DHandler.PrepareDecodeInput(response, new TextureOptions(), outlivesResponse);

            Assert.AreEqual(1, body.Flattenings);
            CollectionAssert.AreEqual(image, input.ImageBytes);
        }

        [Test]
        public void InputThatOutlivesTheResponse_NeverAliasesItsBody()
        {
            // One segment that is exactly its array: what a pooled body of a power-of-two length looks like.
            var image = Png(64, 32, 4096);
            var response = Response(new ReadOnlySequence<byte>(image), "image/png");

            var inPlace = Texture2DHandler.PrepareDecodeInput(response, new TextureOptions());
            var detached = Texture2DHandler.PrepareDecodeInput(response, new TextureOptions(), outlivesResponse: true);
            response.Dispose();

            Assert.AreSame(image, inPlace.ImageBytes, "a decode inside the response's lifetime needs no copy");
            Assert.AreNotSame(image, detached.ImageBytes);
            CollectionAssert.AreEqual(image, detached.ImageBytes);
            Assert.AreEqual("image/png", detached.ContentType);
            Assert.AreEqual("/images/a.png", detached.SourcePath);
        }

        [Test]
        public void QueuedDecode_HoldsNoResponse()
        {
            using var queue = new BlockedDecodeQueue();
            using var cts = new CancellationTokenSource();
            var owner = new DisposeProbe();
            var response = Response(SegmentedBody.CutEvery(Png(64, 32, 100_000), SegmentSize), "image/png", owner);

            var decode = Texture2DHandler.DecodeAndReleaseAsync(response, new TextureOptions(), null, cts.Token);

            Assert.AreEqual(1, TextureDecodeScheduler.Shared.GetMetrics().QueueDepth, "the decode is queued");
            Assert.IsFalse(decode.IsCompleted);
            Assert.AreEqual(1, owner.Disposals, "the queued decode still holds the response body");

            cts.Cancel();
            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => decode, Bound);
            Assert.AreEqual(1, owner.Disposals);
        }

        [Test]
        public void RejectedResponse_IsReleased([Values("status", "canceled", "pixels", "type")] string reason)
        {
            using var cts = new CancellationTokenSource();
            if (reason == "canceled")
                cts.Cancel();
            var owner = new DisposeProbe();
            var response = Response(
                SegmentedBody.CutEvery(Png(64, 32, 100_000), SegmentSize),
                reason == "type" ? "text/html" : "image/png",
                owner,
                reason == "status" ? HttpStatusCode.NotFound : HttpStatusCode.OK);

            AssertAsync.ThrowsInstanceOfAsync<Exception>(
                () => Texture2DHandler.DecodeAndReleaseAsync(
                    response,
                    new TextureOptions { MaxPixels = reason == "pixels" ? 10 : 10_000 },
                    null,
                    cts.Token),
                Bound);

            Assert.AreEqual(1, owner.Disposals);
        }

        // CoreCLR only: the counter reads 0 on Unity's Mono and can crash an IL2CPP player below Unity 6 (#414, #426).
#if NETCOREAPP
        [Test]
        public void HundredQueuedOneMegabyteImages_AllocateOneCopyEach()
        {
            const int Images = 100;
            const int ImageSize = 1024 * 1024;
            // Everything that is not the copy: tasks, closures, queue entries.
            const int OtherBytesPerImage = 8 * 1024;

            var image = Png(1024, 1024, ImageSize);
            var responses = new UHttpResponse[Images];
            for (var i = 0; i < Images; i++)
                responses[i] = Response(SegmentedBody.CutEvery(image, SegmentSize), "image/png");
            var options = new TextureOptions { MaxPixels = 1024 * 1024 };
            var decodes = new Task[Images];

            using var queue = new BlockedDecodeQueue();
            using var cts = new CancellationTokenSource();

            // Each call runs on this thread up to its place in the queue, so the thread's counter sees all of it.
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Images; i++)
                decodes[i] = Texture2DHandler.DecodeAndReleaseAsync(responses[i], options, null, cts.Token);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;

            Assert.AreEqual(Images, TextureDecodeScheduler.Shared.GetMetrics().QueueDepth, "all are in flight at once");
            TestContext.WriteLine("[#998][Allocation] " + Images + " x " + ImageSize + " B images: " + allocated + " B");
            Assert.LessOrEqual(allocated, (long)Images * (ImageSize + OtherBytesPerImage));

            cts.Cancel();
            foreach (var decode in decodes)
                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => decode, Bound);
        }
#endif

        [Test]
        public void SegmentedHeader_ReadsLikeAContiguousOne()
        {
            var images = new[]
            {
                Png(600, 300, 40),
                Jpeg(600, 300, 60),
                // TEM, fill bytes and RST3, APP0, stray bytes, fill byte before SOF2.
                new byte[]
                {
                    0xFF, 0xD8, 0xFF, 0x01, 0xFF, 0xFF, 0xFF, 0xD3, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0x12, 0x34,
                    0xFF, 0xFF, 0xC2, 0x00, 0x0B, 0x08, 0x01, 0x2C, 0x02, 0x58, 0x01, 0x01, 0x11, 0x00
                },
                // SOS before SOF: no dimensions.
                new byte[] { 0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00 }
            };

            for (var i = 0; i < images.Length; i++)
            {
                // Every truncation too: a header cut short must fail the same way.
                for (var length = 1; length <= images[i].Length; length++)
                {
                    var bytes = images[i].AsSpan(0, length).ToArray();
                    AssertSameHeader(bytes, SegmentedBody.CutEvery(bytes, 1), i + "/" + length + " bytewise");
                    for (var cut = 0; cut <= length; cut++)
                    {
                        // Two equal offsets give an empty segment.
                        AssertSameHeader(bytes, SegmentedBody.Cut(bytes, cut, cut), i + "/" + length + " cut " + cut);
                    }
                }
            }
        }

        [Test]
        public void JpegFrameHeaderBehindLargeMetadata_IsReadAcrossSegments()
        {
            // The APP1 segment is the largest one a JPEG can hold and spans four body segments.
            var jpeg = Jpeg(600, 300, 100_000, metadataLength: ushort.MaxValue);

            Assert.IsTrue(Texture2DHandler.TryReadImageDimensions(
                SegmentedBody.CutEvery(jpeg, SegmentSize), out var width, out var height));

            Assert.AreEqual(600, width);
            Assert.AreEqual(300, height);
        }

        private static void AssertSameHeader(byte[] bytes, ReadOnlySequence<byte> segmented, string label)
        {
            var expected = Texture2DHandler.TryReadImageDimensions(bytes, out var width, out var height);
            var actual = Texture2DHandler.TryReadImageDimensions(segmented, out var segWidth, out var segHeight);

            Assert.AreEqual(expected, actual, label);
            if (expected)
            {
                Assert.AreEqual(600, width, label);
                Assert.AreEqual(300, height, label);
                Assert.AreEqual(width, segWidth, label);
                Assert.AreEqual(height, segHeight, label);
            }
        }

        private static UHttpResponse Response(
            ReadOnlySequence<byte> body,
            string contentType,
            IDisposable owner = null,
            HttpStatusCode status = HttpStatusCode.OK)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", contentType);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/images/a.png?size=2"));
            return new UHttpResponse(status, headers, body, owner, TimeSpan.Zero, request);
        }

        // Signature and IHDR, then zeros up to the requested length.
        private static byte[] Png(int width, int height, int length)
        {
            var bytes = new byte[length];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 }
                .CopyTo(bytes, 0);
            bytes[18] = (byte)(width >> 8);
            bytes[19] = (byte)width;
            bytes[22] = (byte)(height >> 8);
            bytes[23] = (byte)height;
            return bytes;
        }

        // SOI, APP1 of the given length, SOF0, then zeros up to the requested length.
        private static byte[] Jpeg(int width, int height, int length, int metadataLength = 8)
        {
            var bytes = new byte[length];
            new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, (byte)(metadataLength >> 8), (byte)metadataLength }.CopyTo(bytes, 0);
            new byte[]
            {
                0xFF, 0xC0, 0x00, 0x0B, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width,
                0x01, 0x01, 0x11, 0x00
            }.CopyTo(bytes, 4 + metadataLength);
            return bytes;
        }

        /// <summary>Holds the only slot of the shared scheduler, so every later decode stays queued.</summary>
        private sealed class BlockedDecodeQueue : IDisposable
        {
            private readonly TextureDecodeSchedulerOptions _original = TextureDecodeScheduler.Shared.GetOptions();
            private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>();
            private readonly Task _blocker;

            public BlockedDecodeQueue()
            {
                TextureDecodeScheduler.Shared.Configure(new TextureDecodeSchedulerOptions
                {
                    MaxConcurrentDecodes = 1,
                    MaxQueuedDecodes = 128
                });
                _blocker = TextureDecodeScheduler.Shared.ScheduleAsync(
                    async _ =>
                    {
                        await _release.Task.ConfigureAwait(false);
                        return null;
                    },
                    CancellationToken.None);
            }

            public void Dispose()
            {
                _release.SetResult(true);
                AssertAsync.Wait(_blocker, Bound);
                TextureDecodeScheduler.Shared.Configure(_original);
            }
        }
    }

    /// <summary>Counts how often it was disposed.</summary>
    internal sealed class DisposeProbe : IDisposable
    {
        private int _disposals;

        internal int Disposals => Volatile.Read(ref _disposals);

        public void Dispose() => Interlocked.Increment(ref _disposals);
    }

    /// <summary>
    /// A segmented body that counts how often it was read as a whole: the header is in the first segment, so
    /// only joining the segments reads the last one.
    /// </summary>
    internal sealed class CountedBody
    {
        private readonly CountedMemory _last;

        internal CountedBody(byte[] body, int segmentSize)
        {
            Segment first = null;
            Segment last = null;
            for (var start = 0; start < body.Length; start += segmentSize)
            {
                _last = new CountedMemory(body, start, Math.Min(segmentSize, body.Length - start));
                last = new Segment(_last.Memory, last);
                first ??= last;
            }

            Assert.AreNotSame(first, last, "test premise: more than one segment");
            Sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        internal ReadOnlySequence<byte> Sequence { get; }

        internal int Flattenings => _last.Reads;

        private sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            internal Segment(ReadOnlyMemory<byte> memory, Segment previous)
            {
                Memory = memory;
                if (previous == null)
                    return;

                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }
        }

        private sealed class CountedMemory : MemoryManager<byte>
        {
            private readonly byte[] _array;
            private readonly int _start;
            private readonly int _length;
            private int _reads;

            internal CountedMemory(byte[] array, int start, int length)
            {
                _array = array;
                _start = start;
                _length = length;
            }

            internal int Reads => Volatile.Read(ref _reads);

            // The default getter reads the span for its length.
            public override Memory<byte> Memory => CreateMemory(_length);

            public override Span<byte> GetSpan()
            {
                Interlocked.Increment(ref _reads);
                return new Span<byte>(_array, _start, _length);
            }

            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

            public override void Unpin()
            {
            }

            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
