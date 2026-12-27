using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Pipeline
{
    /// <summary>
    /// #538: measures the buffered collection of a 20 MiB body. Every byte is still where the source read put it when
    /// the response is handed out, so nothing copied it in between.
    /// </summary>
    [TestFixture]
    public class BufferedCollectorLargeBodyCopyTests
    {
        private const int BodyBytes = 20 * 1024 * 1024;
        private const int DataReads = BodyBytes / SegmentedBuffer.DefaultSegmentSize;

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TwentyMiBBody_IsNotCopiedAfterTheRead(bool declaredLength)
        {
            var active = ByteArrayPool.GetDiagnostics().ActiveCount;
            var source = new PlacementRecordingSource(BodyBytes, declaredLength);
            UHttpResponse response = null;
            AssertAsync.Run(async () => response = await Collect(source));

            using (response)
            {
                Assert.AreEqual(BodyBytes, response.Body.Length);
                var copiedReads = 0;
                long copiedBytes = 0;
                var read = 0;
                foreach (var memory in response.Body)
                {
                    Assert.IsTrue(MemoryMarshal.TryGetArray(memory, out var segment));
                    Assert.IsTrue(memory.Span.SequenceEqual(PlacementRecordingSource.Block), "body content");

                    // Both sides are cut at the 16 KiB segment size, so read n filled segment n.
                    var placed = source.DataReads[read++];
                    Assert.AreEqual(memory.Length, placed.Count, "one read per segment");
                    if (!ReferenceEquals(placed.Array, segment.Array) || placed.Offset != segment.Offset)
                    {
                        copiedReads++;
                        copiedBytes += placed.Count;
                    }
                }

                var reading = "source reads " + source.ReadCalls + " (" + source.DataReads.Count + " with data), copied after the read: " +
                    copiedReads + " reads, " + copiedBytes + " B";
                TestContext.WriteLine("[#538][Copy] 20 MiB body, declared length " + declaredLength + ": " + reading);

                Assert.AreEqual(0, copiedBytes, reading);
                Assert.AreEqual(DataReads, source.DataReads.Count, reading);
                Assert.AreEqual(DataReads + 1, source.ReadCalls, "one more read finds the end: " + reading);
            }

            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "pooled buffers returned");
        }

        private static Task<UHttpResponse> Collect(PlacementRecordingSource source)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/large"));
            return BufferedDispatchBridge.CollectResponseAsync(
                async (dispatchRequest, handler, dispatchContext, ct) =>
                    await handler.OnResponseStartAsync(200, new HttpHeaders(), source, dispatchContext),
                request,
                new RequestContext(request),
                CancellationToken.None,
                UHttpClientOptions.DefaultMaxBufferedResponseBodySize);
        }

        /// <summary>Serves repeated 16 KiB blocks and records the array and offset each read was given.</summary>
        private sealed class PlacementRecordingSource : IResponseBodySource
        {
            internal static readonly byte[] Block = CreateBlock();

            private readonly int _size;
            private int _offset;

            internal PlacementRecordingSource(int size, bool declareLength)
            {
                _size = size;
                Length = declareLength ? size : (long?)null;
            }

            internal List<ArraySegment<byte>> DataReads { get; } = new List<ArraySegment<byte>>();
            internal int ReadCalls { get; private set; }
            public long? Length { get; }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ReadCalls++;
                var blockOffset = _offset % Block.Length;
                var count = Math.Min(Math.Min(destination.Length, Block.Length - blockOffset), _size - _offset);
                if (count == 0)
                    return new ValueTask<int>(0);

                Assert.IsTrue(MemoryMarshal.TryGetArray<byte>(destination, out var array));
                Block.AsSpan(blockOffset, count).CopyTo(destination.Span);
                DataReads.Add(new ArraySegment<byte>(array.Array, array.Offset, count));
                _offset += count;
                return new ValueTask<int>(count);
            }

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync() => default;

            private static byte[] CreateBlock()
            {
                var block = new byte[SegmentedBuffer.DefaultSegmentSize];
                for (var i = 0; i < block.Length; i++)
                    block[i] = (byte)(i * 31 + (i >> 8));
                return block;
            }
        }
    }
}
