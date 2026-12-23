using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// The pooled input buffer of <see cref="InflateLayerStream"/> (#775): sized from a small known compressed
    /// length, grown when the source delivers more than that, and given up exactly once however the layer ends. The
    /// pool counters are shared by the whole run, so every assertion is a delta from a snapshot.
    /// </summary>
    [TestFixture]
    public sealed class InflateLayerStreamInputBufferTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        /// <summary>Late finalizers of earlier tests' undisposed responses must not shift a delta (#582).</summary>
        [SetUp]
        public void DrainFinalizers()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        [TestCase(400L, 1024)]
        [TestCase(null, InflateLayerStream.InputBufferBytes)]
        [TestCase(1024L * 1024, InflateLayerStream.InputBufferBytes)]
        public void FirstSourceRead_IsSizedFromAKnownSmallLength(long? sourceLength, int largestExpected)
        {
            var source = new ControlledSource(Gzip(CreatePayload(200)));
            using var layer = new InflateLayerStream(source, leaveOpen: true, gzip: true, sourceLength: sourceLength);

            Assert.Greater(layer.Read(new byte[1024], 0, 1024), 0);

            Assert.LessOrEqual(source.FirstReadBytes, largestExpected);
            Assert.Greater(source.FirstReadBytes, sourceLength == 400 ? 400 : InflateLayerStream.HistoryBytes);
        }

        // The declared length only sizes the buffer: a source that delivers more must decode the same, wherever the
        // small buffer fills up (header, DEFLATE data, trailer window).
        [TestCase(0L)]
        [TestCase(1L)]
        [TestCase(20L)]
        [TestCase(600L)]
        [TestCase(4000L)]
        public void SourceLongerThanDeclared_GrowsTheBufferAndDecodes(long declared)
        {
            AssertAsync.Run(async () =>
            {
                for (var length = 4040; length <= 4120; length++)
                    await AssertDecodesAsync(length, declared, maxChunk: int.MaxValue).ConfigureAwait(false);

                foreach (var length in new[] { 0, 1, 15, 100, 2048, 8192, 20000 })
                {
                    await AssertDecodesAsync(length, declared, maxChunk: int.MaxValue).ConfigureAwait(false);
                    await AssertDecodesAsync(length, declared, maxChunk: 7).ConfigureAwait(false);
                }
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReadToTheEnd_ReturnsTheBufferOnce(bool dispose)
        {
            var before = ByteArrayPool.GetDiagnostics();
            var layer = new InflateLayerStream(new MemoryStream(Gzip(CreatePayload(20000))), leaveOpen: false, gzip: true);
            var buffer = new byte[4096];
            while (layer.Read(buffer, 0, buffer.Length) > 0)
            {
            }

            if (dispose)
            {
                layer.Dispose();
                layer.Dispose();
            }

            AssertPoolDelta(before, rented: 1, returned: 1, abandoned: 0);
            GC.KeepAlive(layer);
        }

        [Test]
        public void NeverRead_RentsNothing()
        {
            var before = ByteArrayPool.GetDiagnostics();

            new InflateLayerStream(new MemoryStream(), leaveOpen: false, gzip: true).Dispose();

            AssertPoolDelta(before, rented: 0, returned: 0, abandoned: 0);
        }

        [Test]
        public void DisposeBetweenReads_ReturnsTheBufferOnce()
        {
            var before = ByteArrayPool.GetDiagnostics();
            var layer = new InflateLayerStream(new MemoryStream(Gzip(CreatePayload(20000))), leaveOpen: false, gzip: true);
            Assert.Greater(layer.Read(new byte[16], 0, 16), 0);
            AssertPoolDelta(before, rented: 1, returned: 0, abandoned: 0);

            layer.Dispose();
            layer.Dispose();

            AssertPoolDelta(before, rented: 1, returned: 1, abandoned: 0);
        }

        [Test]
        public void DisposeWhileASourceReadIsPending_ReturnsTheBufferOnlyAfterThatReadEnded()
        {
            AssertAsync.Run(async () =>
            {
                var before = ByteArrayPool.GetDiagnostics();
                var source = new ControlledSource(Gzip(CreatePayload(200))) { HoldReads = true };
                var layer = new InflateLayerStream(source, leaveOpen: true, gzip: true);
                var read = layer.ReadAsync(new byte[64], 0, 64, CancellationToken.None);
                Assert.IsFalse(read.IsCompleted);

                layer.Dispose();
                AssertPoolDelta(before, rented: 1, returned: 0, abandoned: 0);

                source.CompleteHeldRead();
                await AssertFailsAsync<ObjectDisposedException>(read).ConfigureAwait(false);

                AssertPoolDelta(before, rented: 1, returned: 1, abandoned: 0);
            }, Guard);
        }

        // A source that gave up a read may still write into the array, so it must not reach the pool.
        [TestCase(true)]
        [TestCase(false)]
        public void SourceReadThatThrew_LeavesTheBufferToTheGc(bool disposeFirst)
        {
            AssertAsync.Run(async () =>
            {
                var before = ByteArrayPool.GetDiagnostics();
                var source = new ControlledSource(Gzip(CreatePayload(200))) { HoldReads = true };
                var layer = new InflateLayerStream(source, leaveOpen: true, gzip: true);
                var read = layer.ReadAsync(new byte[64], 0, 64, CancellationToken.None);

                if (disposeFirst)
                    layer.Dispose();
                source.CancelHeldRead();
                await AssertFailsAsync<OperationCanceledException>(read).ConfigureAwait(false);
                layer.Dispose();

                AssertPoolDelta(before, rented: 1, returned: 0, abandoned: 1);
            }, Guard);
        }

        [Test]
        public void SecondReadWhileOneIsPending_IsRefused()
        {
            AssertAsync.Run(async () =>
            {
                var payload = CreatePayload(200);
                var source = new ControlledSource(Gzip(payload)) { HoldReads = true };
                using var layer = new InflateLayerStream(source, leaveOpen: true, gzip: true);
                var decoded = new byte[payload.Length];
                var first = layer.ReadAsync(decoded, 0, decoded.Length, CancellationToken.None);

                await AssertFailsAsync<InvalidOperationException>(
                    layer.ReadAsync(new byte[64], 0, 64, CancellationToken.None)).ConfigureAwait(false);

                source.HoldReads = false;
                source.CompleteHeldRead();
                var read = await first.ConfigureAwait(false);
                Assert.Greater(read, 0);
                Assert.IsTrue(decoded.AsSpan(0, read).SequenceEqual(payload.AsSpan(0, read)));
            }, Guard);
        }

        private static async Task AssertDecodesAsync(int payloadLength, long declared, int maxChunk)
        {
            var payload = CreatePayload(payloadLength);
            var member = Gzip(payload);
            var wire = new byte[member.Length * 2];
            member.CopyTo(wire, 0);
            member.CopyTo(wire, member.Length);

            foreach (var async in new[] { false, true })
            {
                var name = $"payload {payloadLength}, declared {declared}, chunk {maxChunk}, async {async}";
                var before = ByteArrayPool.GetDiagnostics();
                var source = new ControlledSource(wire) { MaxChunk = maxChunk };
                var decoded = new MemoryStream();
                using (var layer = new InflateLayerStream(source, leaveOpen: true, gzip: true, sourceLength: declared))
                {
                    var buffer = new byte[3000];
                    int read;
                    do
                    {
                        read = async
                            ? await layer.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None).ConfigureAwait(false)
                            : layer.Read(buffer, 0, buffer.Length);
                        decoded.Write(buffer, 0, read);
                    }
                    while (read > 0);
                }

                var bytes = decoded.ToArray();
                Assert.AreEqual(payload.Length * 2, bytes.Length, name);
                Assert.IsTrue(bytes.AsSpan(0, payload.Length).SequenceEqual(payload), name);
                Assert.IsTrue(bytes.AsSpan(payload.Length).SequenceEqual(payload), name);
                Assert.AreEqual(before.ActiveCount, ByteArrayPool.GetDiagnostics().ActiveCount, name);
            }
        }

        private static async Task AssertFailsAsync<TException>(Task read)
            where TException : Exception
        {
            Exception failure = null;
            try
            {
                await read.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            Assert.IsInstanceOf<TException>(failure);
        }

        private static void AssertPoolDelta(ByteArrayPoolDiagnostics before, long rented, long returned, long abandoned)
        {
            var after = ByteArrayPool.GetDiagnostics();
            Assert.AreEqual(rented, after.RentCount - before.RentCount, "rented");
            Assert.AreEqual(returned, after.ReturnCount - before.ReturnCount, "returned");
            Assert.AreEqual(abandoned, after.AbandonCount - before.AbandonCount, "left to the GC");
        }

        private static byte[] Gzip(byte[] payload)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                gzip.Write(payload, 0, payload.Length);

            var wire = output.ToArray();
            if (payload.Length > 0)
                return wire;

            // Some class libraries write nothing for an empty payload: the empty member of RFC 1952 section 2.3.
            return new byte[] { 0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 0xFF, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        }

        // Incompressible, so the wire is a little longer than the payload.
        private static byte[] CreatePayload(int length)
        {
            var bytes = new byte[length];
            new Random(775 + length).NextBytes(bytes);
            return bytes;
        }

        /// <summary>A source that records its first read size and can hold an asynchronous read pending.</summary>
        private sealed class ControlledSource : Stream
        {
            private readonly MemoryStream _data;
            private TaskCompletionSource<bool> _held;

            internal ControlledSource(byte[] data)
            {
                _data = new MemoryStream(data);
            }

            internal int MaxChunk { get; set; } = int.MaxValue;

            internal bool HoldReads { get; set; }

            internal int FirstReadBytes { get; private set; }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            internal void CompleteHeldRead() => _held.SetResult(true);

            internal void CancelHeldRead() => _held.SetCanceled();

            public override int Read(byte[] buffer, int offset, int count)
            {
                Assert.Greater(count, 0, "A zero-length source read looks like the end of the source.");
                if (FirstReadBytes == 0)
                    FirstReadBytes = count;

                return _data.Read(buffer, offset, Math.Min(count, MaxChunk));
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (HoldReads)
                {
                    _held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    await _held.Task.ConfigureAwait(false);
                }

                var chunk = new byte[buffer.Length];
                var read = Read(chunk, 0, chunk.Length);
                chunk.AsSpan(0, read).CopyTo(buffer.Span);
                return read;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
