using System;
using System.Diagnostics;
using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Tests.Transport.Tls;
using TurboHTTP.Transport;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// A 5 MiB upload over <see cref="SslStream"/> in writes of 32 KiB, 256 KiB and the whole body (#1989): throughput
    /// to a loopback TLS 1.2 server and the largest write to the stream below. It decides whether HTTP/1.1 may write
    /// more than 32 KiB at a time over <see cref="SslStream"/>. Report only: no time or size fails a run.
    /// </summary>
    /// <remarks>
    /// The writes are the calls the HTTP/1.1 serializer makes, without TurboHTTP around them. The server decrypts in
    /// the same process, so the throughput is that of the slower side. The managed bytes per upload come from
    /// <see cref="AllocatedBytesPerUpload"/> on .NET and from <c>SslUploadAllocationBenchmarks</c> in Unity, whose
    /// counter works per frame.
    /// </remarks>
    [TestFixture]
    [Category("Benchmark")]
    public sealed class SslUploadWriteSizeBenchmarks
    {
        internal const int BodyBytes = 5 * 1024 * 1024;

        private const int Rounds = 10;

        private static readonly TimeSpan Bound = TimeSpan.FromMinutes(4);

        /// <summary>The sizes of one write; the last one is the whole body.</summary>
        internal static int[] WriteSizes => new[] { 32 * 1024, 256 * 1024, BodyBytes };

        [Test]
        public void ThroughputAndLargestInnerWrite()
        {
            var certificate = LoadCertificate();
            AssertAsync.Run(async () =>
            {
                using var session = await SslUploadSession.ConnectAsync(certificate, BodyBytes).ConfigureAwait(false);
                var sizes = WriteSizes;
                var rows = new Row[sizes.Length];
                for (var i = 0; i < rows.Length; i++)
                {
                    rows[i] = new Row(sizes[i]);
                    await session.UploadAsync(sizes[i]).ConfigureAwait(false); // warm
                }

                for (var round = 0; round < Rounds; round++)
                {
                    for (var i = 0; i < rows.Length; i++)
                    {
                        // Another size first in each round, so drift on the host weighs on all alike.
                        var row = rows[(round + i) % rows.Length];
                        var collections = GC.CollectionCount(0);
                        session.Inner.ResetCounters();
                        var start = Stopwatch.GetTimestamp();
                        await session.UploadAsync(row.WriteBytes).ConfigureAwait(false);
                        row.Ticks[round] = Math.Max(1, Stopwatch.GetTimestamp() - start);
                        row.Collections += GC.CollectionCount(0) - collections;
                        row.LargestInnerWrite = Math.Max(row.LargestInnerWrite, session.Inner.LargestWriteBytes);
                        row.InnerWrites = session.Inner.Writes;
                        Assert.GreaterOrEqual(session.Inner.WrittenBytes, BodyBytes, "bytes below the TLS stream");
                    }
                }

                foreach (var row in rows)
                    row.Print();
            }, Bound);
        }

#if NETCOREAPP
        /// <summary>
        /// Managed bytes the writing side allocates per upload, on every thread it runs on. The stream below drops
        /// the records, as in the Unity fixture, so the server allocates nothing meanwhile.
        /// </summary>
        [Test]
        public void AllocatedBytesPerUpload()
        {
            const int uploads = 5;
            var certificate = LoadCertificate();
            AssertAsync.Run(async () =>
            {
                using var session = await SslUploadSession.ConnectAsync(certificate, BodyBytes).ConfigureAwait(false);
                session.Inner.DropWrites = true;
                foreach (var writeBytes in WriteSizes)
                {
                    var flow = FlowAllocations.Start();
                    await session.WriteBodyAsync(writeBytes).ConfigureAwait(false); // warm
                    session.Inner.ResetCounters();
                    var before = flow.Read();
                    for (var i = 0; i < uploads; i++)
                        await session.WriteBodyAsync(writeBytes).ConfigureAwait(false);
                    var allocated = flow.Read() - before;
                    PrintAllocation(writeBytes, allocated / uploads, 0, session.Inner.LargestWriteBytes, "FlowAllocations");
                }
            }, Bound);
        }
#endif

        /// <summary>The server's certificate; skips the test where the runtime cannot load it. The session owns it.</summary>
        internal static X509Certificate2 LoadCertificate()
        {
            var certificate = TestLocalhostCertificate.TryLoad();
            if (certificate == null)
                TestRequirements.IgnoreEnvironment("This runtime cannot load the PKCS#12 test certificate.");
            return certificate;
        }

        internal static void PrintAllocation(
            int writeBytes, long allocatedBytes, long idleBytes, int largestInnerWrite, string counter)
        {
            TestContext.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "[Bench][#1989] ssl-upload-alloc body=5MiB write={0} {1} alloc_b_upload={2} idle_b={3} "
                + "largest_inner_write_b={4} counter=\"{5}\"",
                Label(writeBytes),
                BenchRuntime.Describe(typeof(RawSocketTransport)),
                allocatedBytes,
                idleBytes,
                largestInnerWrite,
                counter));
        }

        private static string Label(int writeBytes) => writeBytes == BodyBytes
            ? "whole"
            : (writeBytes / 1024).ToString(CultureInfo.InvariantCulture) + "KiB";

        private sealed class Row
        {
            internal readonly long[] Ticks = new long[Rounds];

            internal Row(int writeBytes)
            {
                WriteBytes = writeBytes;
            }

            internal int WriteBytes { get; }
            internal int LargestInnerWrite { get; set; }
            internal int InnerWrites { get; set; }
            internal int Collections { get; set; }

            internal void Print()
            {
                Array.Sort(Ticks);
                TestContext.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[Bench][#1989] ssl-upload body=5MiB write={0} {1} uploads={2} best_mib_s={3:F1} median_mib_s={4:F1} "
                    + "largest_inner_write_b={5} inner_writes={6} gen0_process={7}",
                    Label(WriteBytes),
                    BenchRuntime.Describe(typeof(RawSocketTransport)),
                    Rounds,
                    MebibytesPerSecond(Ticks[0]),
                    MebibytesPerSecond(Ticks[Rounds / 2]),
                    LargestInnerWrite,
                    InnerWrites,
                    Collections));
            }

            private static double MebibytesPerSecond(long ticks) =>
                BodyBytes / (1024.0 * 1024.0) * Stopwatch.Frequency / ticks;
        }
    }
}
