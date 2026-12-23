using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #778: the decoders read into the destination array. A stream without a span override (the shape of Mono's
    /// <see cref="DeflateStream"/>) serves a span read from a rented array and copies it, so a span read shows up
    /// here as a read into an array that is not the destination.
    /// </summary>
    [TestFixture]
    public sealed class DecompressionArrayReadTests
    {
        private const int ReadBytes = 4096;

        private static readonly DecompressionBudget Unbounded =
            new DecompressionBudget(long.MaxValue, long.MaxValue, CancellationToken.None);

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void Layer_InflatesIntoTheCallersArray(bool gzip, bool asyncRead)
        {
            AssertAsync.Run(async () =>
            {
                var payload = CreatePayload(100_000);
                var destination = new byte[ReadBytes + 7];
                ArrayOnlyInflater inflater = null;
                using var layer = new InflateLayerStream(
                    new MemoryStream(Compress(payload, gzip)), leaveOpen: false, gzip: gzip);
                layer.InflaterFactoryForTesting = input => inflater = new ArrayOnlyInflater(input, destination);

                using var decoded = new MemoryStream();
                while (true)
                {
                    var read = asyncRead
                        ? await layer.ReadAsync(new Memory<byte>(destination, 7, ReadBytes), CancellationToken.None)
                        : layer.Read(destination, 7, ReadBytes);
                    if (read == 0)
                        break;

                    decoded.Write(destination, 7, read);
                }

                Assert.IsTrue(decoded.ToArray().AsSpan().SequenceEqual(payload), "decoded bytes differ");
                TestContext.WriteLine(
                    $"{payload.Length} decoded bytes: {inflater.CopiedReads} of {inflater.Reads} inflater reads and " +
                    $"{inflater.CopiedBytes} bytes went through an intermediate array");
                Assert.Greater(inflater.Reads, 0);
                Assert.AreEqual(0, inflater.CopiedReads);
            });
        }

        [Test]
        public void Layer_MemoryWithoutAnArray_StillDecodes()
        {
            AssertAsync.Run(async () =>
            {
                var payload = CreatePayload(20_000);
                using var layer = new InflateLayerStream(
                    new MemoryStream(Compress(payload, gzip: true)), leaveOpen: false, gzip: true);
                using var owner = new ArrayHidingMemory(ReadBytes);
                using var decoded = new MemoryStream();
                int read;
                while ((read = await layer.ReadAsync(owner.Memory, CancellationToken.None)) > 0)
                    decoded.Write(owner.Memory.Span.Slice(0, read));

                Assert.IsTrue(decoded.ToArray().AsSpan().SequenceEqual(payload));
            });
        }

        [Test]
        public void BufferedDecode_ReadsIntoTheSegments()
        {
            var payload = CreatePayload((3 * SegmentedBuffer.DefaultSegmentSize) + 123);
            var decoder = new ArrayOnlyDecoder(payload);
            using var output = new SegmentedBuffer();

            DecompressionHandler.DecodeToEnd(decoder, output, payload.Length + 1, Unbounded);

            Assert.IsTrue(output.AsSequence().ToArray().AsSpan().SequenceEqual(payload));
            Assert.AreEqual(0, decoder.SpanReads);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(SegmentedBuffer.DefaultSegmentSize)]
        [TestCase(SegmentedBuffer.DefaultSegmentSize + 5)]
        public void BufferedDecode_LimitHoldsOnEveryRead(int limit)
        {
            using (var atLimit = new SegmentedBuffer())
            {
                DecompressionHandler.DecodeToEnd(
                    new ArrayOnlyDecoder(CreatePayload(limit)), atLimit, limit, Unbounded);
                Assert.AreEqual(limit, atLimit.Length);
            }

            using var overLimit = new SegmentedBuffer();
            var decoder = new ArrayOnlyDecoder(CreatePayload(limit + 100));
            Assert.Throws<DecompressionLimitException>(
                () => DecompressionHandler.DecodeToEnd(decoder, overLimit, limit, Unbounded));
            Assert.AreEqual(limit, overLimit.Length);
            Assert.AreEqual(limit + 1, decoder.Delivered, "only the one-byte probe may read past the limit");
            Assert.AreEqual(0, decoder.SpanReads);
        }

        private static byte[] CreatePayload(int length)
        {
            // Half random, half repeated, so the DEFLATE data holds literals and matches.
            var bytes = new byte[length];
            new Random(778).NextBytes(bytes);
            Array.Clear(bytes, length / 2, length / 4);
            return bytes;
        }

        private static byte[] Compress(byte[] payload, bool gzip)
        {
            // Without gzip: raw DEFLATE, the format that runs the inflater once more at the end of the input.
            using var stream = new MemoryStream();
            using (Stream encoder = gzip
                ? new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true)
                : (Stream)new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true))
            {
                encoder.Write(payload, 0, payload.Length);
            }

            return stream.ToArray();
        }

        /// <summary>The platform inflater with the span read of <see cref="Stream"/>: rent, array read, copy.</summary>
        private sealed class ArrayOnlyInflater : DeflateStream
        {
            private readonly byte[] _destination;

            internal ArrayOnlyInflater(Stream input, byte[] destination)
                : base(input, CompressionMode.Decompress, leaveOpen: true)
            {
                _destination = destination;
            }

            internal int Reads { get; private set; }

            internal int CopiedReads { get; private set; }

            internal long CopiedBytes { get; private set; }

            public override int Read(byte[] array, int offset, int count)
            {
                var read = base.Read(array, offset, count);
                Reads++;
                if (!ReferenceEquals(array, _destination))
                {
                    CopiedReads++;
                    CopiedBytes += read;
                }

                return read;
            }

            public override int Read(Span<byte> destination)
            {
                var rented = ArrayPool<byte>.Shared.Rent(destination.Length);
                try
                {
                    var read = Read(rented, 0, destination.Length);
                    rented.AsSpan(0, read).CopyTo(destination);
                    return read;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        /// <summary>A decoder that counts span reads and returns at most 5000 bytes per read.</summary>
        private sealed class ArrayOnlyDecoder : MemoryStream
        {
            private const int MaxReadBytes = 5000;

            internal ArrayOnlyDecoder(byte[] decoded)
                : base(decoded, writable: false)
            {
            }

            internal int SpanReads { get; private set; }

            internal int Delivered { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = base.Read(buffer, offset, Math.Min(count, MaxReadBytes));
                Delivered += read;
                return read;
            }

            public override int Read(Span<byte> destination)
            {
                SpanReads++;
                var array = new byte[destination.Length];
                var read = Read(array, 0, array.Length);
                array.AsSpan(0, read).CopyTo(destination);
                return read;
            }
        }

        /// <summary>Memory whose backing array <c>MemoryMarshal.TryGetArray</c> does not report.</summary>
        private sealed class ArrayHidingMemory : MemoryManager<byte>
        {
            private readonly byte[] _array;

            internal ArrayHidingMemory(int length)
            {
                _array = new byte[length];
            }

            public override Span<byte> GetSpan() => _array;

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
