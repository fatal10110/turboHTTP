using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// How the HTTP/1.1 reader refills: through the stream's <see cref="Memory{T}"/> overload without a Task
    /// per read (#660), and into a body buffer sized by the limit, not by the first large read (#659).
    /// </summary>
    [TestFixture]
    public sealed class BufferedStreamReaderRefillTests
    {
        private const int BodyBufferBytes = 64 * 1024;
        private const int ReaderBufferBytes = 4096;

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void EveryRead_UsesTheMemoryOverload(bool pending)
        {
            AssertAsync.Run(async () =>
            {
                // Head line, chunk-size lines, CRLFs, small and large body reads, trailer line.
                var wire = Concat(Ascii("HTTP/1.1 200 OK\r\n5000\r\n"), Pattern(0x5000), Ascii("\r\n0\r\nx: y\r\n\r\n"));
                var stream = new ReceiveScriptStream(wire) { Pend = pending };
                using var cts = new CancellationTokenSource();
                using var reader = new BufferedStreamReader(stream);

                Assert.AreEqual("HTTP/1.1 200 OK", await Pump(stream, reader.ReadLineAsync(cts.Token, 8192)));
                reader.BeginBody();
                using var decoder = new Http11BodyDecoder(reader, Http11ResponseBodyKind.Chunked, null);
                var received = new MemoryStream();
                var small = new byte[1000];
                var large = new byte[8192];
                while (true)
                {
                    var target = received.Length < 6000 ? small : large;
                    int read = await Pump(stream, decoder.ReadAsync(target, cts.Token, cts.Token));
                    if (read == 0)
                        break;
                    received.Write(target, 0, read);
                }

                CollectionAssert.AreEqual(Pattern(0x5000), received.ToArray());
                Assert.AreEqual("y", decoder.Trailers.Get("x"));
                Assert.That(stream.RequestedLengths.Count, Is.GreaterThan(3));
                Assert.AreEqual(0, stream.ArrayReads, "reads through the overload that costs a Task per read");
            });
        }

        [Test]
        public void ChunkedBody_AfterASmallFirstChunk_ReadsAFullBufferPerSocketRead()
        {
            AssertAsync.Run(async () =>
            {
                // The first chunk leaves about 5 KB after the reader's own buffer: the first large read.
                const int firstChunk = 9000;
                const int secondChunk = 1024 * 1024;
                var body = Pattern(firstChunk + secondChunk);
                var wire = Concat(
                    Ascii(firstChunk.ToString("x") + "\r\n"),
                    body.Take(firstChunk).ToArray(),
                    Ascii("\r\n" + secondChunk.ToString("x") + "\r\n"),
                    body.Skip(firstChunk).ToArray(),
                    Ascii("\r\n0\r\n\r\n"));
                var stream = new ReceiveScriptStream(wire);
                long activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;
                var received = new MemoryStream();
                using (var cts = new CancellationTokenSource())
                {
                    var reader = new BufferedStreamReader(stream);
                    reader.BeginBody();
                    using var decoder = new Http11BodyDecoder(reader, Http11ResponseBodyKind.Chunked, null);
                    var buffer = new byte[BodyBufferBytes];
                    int read;
                    while ((read = await decoder.ReadAsync(buffer, cts.Token, cts.Token)) > 0)
                        received.Write(buffer, 0, read);
                }

                CollectionAssert.AreEqual(body, received.ToArray());
                TestContext.WriteLine("[#659] socket reads for a 9000 B chunk then a 1 MiB chunk: " + stream.RequestedLengths.Count);
                Assert.AreEqual(BodyBufferBytes, stream.RequestedLengths.Max(), "bytes asked for by the largest socket read");
                // 1 MiB / 64 KiB = 16, plus the refills around the two chunk headers and the end.
                Assert.That(stream.RequestedLengths.Count, Is.LessThanOrEqualTo(20), "socket reads");
                Assert.AreEqual(activeBefore, ByteArrayPool.GetDiagnostics().ActiveCount, "pooled buffers still rented");
            });
        }

        [Test]
        public void LargeRead_AfterAFirstReadOfOneReaderBuffer_IsNotCappedByIt()
        {
            AssertAsync.Run(async () =>
            {
                var payload = Pattern(ReaderBufferBytes + BodyBufferBytes);
                var stream = new ReceiveScriptStream(payload);
                using var cts = new CancellationTokenSource();
                var before = ByteArrayPool.GetDiagnostics();
                using (var reader = new BufferedStreamReader(stream))
                {
                    reader.BeginBody();
                    var header = new byte[ReaderBufferBytes];
                    Assert.AreEqual(header.Length, await reader.ReadAsync(header, cts.Token));

                    var bulk = new byte[BodyBufferBytes];
                    Assert.AreEqual(bulk.Length, await reader.ReadAsync(bulk, cts.Token), "bytes one socket read returned");
                    CollectionAssert.AreEqual(payload.Skip(header.Length).ToArray(), bulk);
                }

                var after = ByteArrayPool.GetDiagnostics();
                Assert.AreEqual(2, after.RentCount - before.RentCount, "the reader's buffer and one body buffer");
                Assert.AreEqual(2, after.ReturnCount - before.ReturnCount, "each returned once");
            });
        }

#if NETCOREAPP
        // Bytes one 1 KiB body read costs when each one refills. Only the state machine of the reader's own read
        // is left: optimized code allocates it when the read pends, code compiled without optimization (the
        // harness's shadow build) always. No budget has room for a Task (72 B) or a second state machine.
        [TestCase(false, 0, 132)]
        [TestCase(true, 172, 212)]
        public void BodyRefill_AllocatesNoTask(bool pending, long optimizedBudget, long unoptimizedBudget)
        {
            const int bytesPerRead = 1024;
            var stream = new ReceiveScriptStream(new byte[bytesPerRead], repeat: true) { Pend = pending, RecordReads = false };
            using var cts = new CancellationTokenSource();
            using var reader = new BufferedStreamReader(stream);
            reader.BeginBody();
            var destination = new byte[bytesPerRead];

            long perRead = ThreadAllocations.PerRun(() =>
            {
                var read = reader.ReadAsync(destination, cts.Token);
                if (stream.ReadPending)
                    stream.CompleteRead();
                if (!read.IsCompleted || read.Result != bytesPerRead)
                    throw new InvalidOperationException("the refill did not complete with the stream's read");
            });

            long budget = AllocationBudget.IsCodeUnderTestOptimized() ? optimizedBudget : unoptimizedBudget;
            TestContext.WriteLine("[#660] body refill pending=" + pending + ": " + perRead + " B per read (budget " + budget + ")");
            Assert.That(perRead, Is.LessThanOrEqualTo(budget), "bytes allocated per refill");
        }
#endif

        private static async Task<T> Pump<T>(ReceiveScriptStream stream, ValueTask<T> operation)
        {
            // CompleteRead runs the reader's continuation inline, up to its next read or its end.
            while (stream.ReadPending)
                stream.CompleteRead();
            return await operation;
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            new Random(660).NextBytes(bytes);
            return bytes;
        }

        private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

        private static byte[] Concat(params byte[][] parts) => parts.SelectMany(static part => part).ToArray();
    }
}
