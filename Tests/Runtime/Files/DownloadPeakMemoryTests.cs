using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// #954: the peak memory of a download to a file does not grow with the body. The bound is proved from what the
    /// download holds while it runs (rented arrays, the arrays it reads into, bytes read and not yet in the file),
    /// sampled at every body read, so no result depends on when the garbage collector runs. The managed heap is
    /// measured in a separate test, and only logged; there the .NET harness also bounds every byte allocated. A Unity
    /// run downloads through DownloadToTempCacheAsync; the .NET harness through the two calls that helper makes.
    /// </summary>
    [TestFixture]
    public class DownloadPeakMemoryTests
    {
        private const int Mebibyte = 1024 * 1024;

#if NETCOREAPP
        // Room for the client, the tasks and the file stream; far below the body the heap test downloads.
        private const long MaxDownloadAllocatedBytes = 8 * Mebibyte;

#endif
        // The pooled transfer buffer and the file stream's own buffer.
        private const long FixedBufferBytes = 2 * StreamingFileWriter.TransferBufferSize;

        private string _root;
        private string _originalCacheRoot;

        [SetUp]
        public void SetUp()
        {
            _root = TestTempPath.NewDirectory("download-peak");
            _originalCacheRoot = UnityExtensions.CachedTemporaryCachePath;
            UnityExtensions.CachedTemporaryCachePath = _root;
        }

        [TearDown]
        public void TearDown()
        {
            UnityExtensions.CachedTemporaryCachePath = _originalCacheRoot;
            try
            {
                Directory.Delete(_root, true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }

        [TestCase(1)]
        [TestCase(16)]
        public void DownloadToTempCacheAsync_HoldsNoMoreThanTheFixedBuffers(int mebibytes)
        {
            var length = mebibytes * Mebibyte;
            // A directory entry on Windows lags behind an open file, so the file's length is read only elsewhere.
            var readsFileLength = Path.DirectorySeparatorChar == '/';
            var destinations = new HashSet<byte[]>();
            var nonArrayReads = 0;
            var largestDestination = 0;
            long peakRented = 0;
            long peakUnwritten = 0;
            FileInfo tempFile = null;
            string path = null;

            // Drains finalizers, then records who rents from here on.
            var pool = PoolLeakCheck.BeginRecordingRents();
            var scope = ByteArrayPool.RentScope;
            try
            {
                var source = new SampledBodySource(length, (destination, delivered) =>
                {
                    if (MemoryMarshal.TryGetArray<byte>(destination, out var segment))
                        destinations.Add(segment.Array);
                    else
                        nonArrayReads++;

                    largestDestination = Math.Max(largestDestination, destination.Length);

                    long rented = 0;
                    foreach (var rent in ByteArrayPool.GetOutstandingRentsAfter(pool.ByteArrayRents))
                    {
                        if (rent.Scope == scope)
                            rented += rent.Length;
                    }

                    peakRented = Math.Max(peakRented, rented);

                    if (!readsFileLength)
                        return;

                    // Every earlier read was handed to the file stream before this one was asked for.
                    tempFile ??= new FileInfo(Directory.GetFiles(_root, "*.tmp-*")[0]);
                    tempFile.Refresh();
                    peakUnwritten = Math.Max(peakUnwritten, delivered - tempFile.Length);
                });

                path = Download(source);
            }
            finally
            {
                PoolLeakCheck.EndRecording();
            }

            AssertContent(path, length);
            Assert.AreEqual(0, nonArrayReads, "every read is into an array this test can identify");
            Assert.AreEqual(1, destinations.Count, "one buffer carries the whole body");
            Assert.LessOrEqual(largestDestination, StreamingFileWriter.TransferBufferSize);
            Assert.GreaterOrEqual(peakRented, StreamingFileWriter.TransferBufferSize,
                "the recording sees the transfer buffer, so the bound below is not vacuous");
            Assert.LessOrEqual(peakRented, FixedBufferBytes, "rented arrays while the body is copied");
            Report("download_file_peak_rented_" + mebibytes + "mb", peakRented);

            if (!readsFileLength)
                return;

            Assert.LessOrEqual(peakUnwritten, FixedBufferBytes, "bytes read from the body and not yet in the file");
            Report("download_file_peak_unwritten_" + mebibytes + "mb", peakUnwritten);
        }

        // For a host or device run: the heap includes garbage not yet collected, so nothing is asserted on it.
        // The harness also bounds every byte the download allocates, which sees a copy of the body kept on the side.
        [TestCase(32)]
        public void DownloadToTempCacheAsync_LogsTheManagedHeapWhileItRuns(int mebibytes)
        {
            var length = mebibytes * Mebibyte;
            var before = GC.GetTotalMemory(true);
            var peak = before;
            var source = new SampledBodySource(length,
                (destination, delivered) => peak = Math.Max(peak, GC.GetTotalMemory(false)));

#if NETCOREAPP
            var allocatedBefore = GC.GetTotalAllocatedBytes(true);
#endif
            var path = Download(source);
#if NETCOREAPP
            var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
            Report("download_file_allocated_" + mebibytes + "mb", allocated);
            Assert.Less(allocated, MaxDownloadAllocatedBytes, "bytes allocated while the body was downloaded");
#endif

            Assert.AreEqual(length, new FileInfo(path).Length);
            Report("download_file_heap_before_" + mebibytes + "mb", before);
            Report("download_file_heap_peak_growth_" + mebibytes + "mb", peak - before);
        }

        private string Download(SampledBodySource source)
        {
            string path = null;
            AssertAsync.Run(async () =>
            {
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new BodySourceTransport(source),
                    DisposeTransport = true,
                    // Far below the body: a download that buffers it fails instead of passing.
                    MaxBufferedResponseBodySize = 1024
                });
#if NETCOREAPP
                // .NET cannot compile the helper's root lookup (an engine internal call), so this makes the helper's
                // own two calls, as UnityExtensions.DownloadToUnityPathAsync does.
                path = Path.Combine(_root, "payload.bin");
                using var response = await client.Get("https://example.test/pack.bin")
                    .SendStreamingAsync()
                    .ConfigureAwait(false);
                await PathSafety.WriteAtomicFromStreamAsync(
                        _root, path, response.Body, null, 1024, CancellationToken.None)
                    .ConfigureAwait(false);
#else
                path = await client.DownloadToTempCacheAsync("https://example.test/pack.bin", "payload.bin")
                    .ConfigureAwait(false);
#endif
            });
            return path;
        }

        private static void AssertContent(string path, int length)
        {
            var written = File.ReadAllBytes(path);
            Assert.AreEqual(length, written.Length);
            for (var i = 0; i < written.Length; i++)
            {
                if (written[i] != SampledBodySource.PatternByte(i))
                    Assert.Fail("byte " + i + " differs");
            }
        }

        private static void Report(string name, long bytes)
        {
            TestContext.Out.WriteLine(
                "TURBOHTTP_METRIC name=" + name + " value=" + bytes.ToString(CultureInfo.InvariantCulture) +
                " unit=bytes profile=any");
        }

        private sealed class BodySourceTransport : IHttpTransport
        {
            private readonly IResponseBodySource _body;

            internal BodySourceTransport(IResponseBodySource body)
            {
                _body = body;
            }

            public async Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                await handler.OnResponseStartAsync((int)HttpStatusCode.OK, new HttpHeaders(), _body, context)
                    .ConfigureAwait(false);
            }

            public void Dispose()
            {
            }
        }

        /// <summary>
        /// A body generated on demand, so nothing here holds it. <c>onRead</c> runs before each read is filled, with
        /// the destination and the bytes delivered so far; it allocates nothing of its own.
        /// </summary>
        private sealed class SampledBodySource : IResponseBodySource
        {
            private const int MaxBytesPerRead = 16 * 1024;

            private readonly int _length;
            private readonly Action<Memory<byte>, long> _onRead;
            private int _position;

            internal SampledBodySource(int length, Action<Memory<byte>, long> onRead)
            {
                _length = length;
                _onRead = onRead;
            }

            public long? Length => null;

            internal static byte PatternByte(int index) => (byte)((index * 31) + 7);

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

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                _onRead(destination, _position);

                var count = Math.Min(Math.Min(destination.Length, MaxBytesPerRead), _length - _position);
                var span = destination.Span;
                for (var i = 0; i < count; i++)
                    span[i] = PatternByte(_position + i);
                _position += count;
                return new ValueTask<int>(count);
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) =>
                new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync() => default;
        }
    }
}
