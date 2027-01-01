using System.Collections;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// Managed bytes allocated per 5 MiB upload over <see cref="System.Net.Security.SslStream"/> (#1989), in Unity:
    /// the counter that works on its Mono and IL2CPP reads whole frames (<see cref="AllocationMeter"/>), so each
    /// upload runs alone in one. <see cref="SslUploadWriteSizeBenchmarks"/> has the throughput, and the same rows for
    /// .NET. Report only.
    /// </summary>
    /// <remarks>
    /// The stream below TLS drops the records, so the server is idle and every byte counted is the writing side's,
    /// plus what the frame itself allocates (<c>idle_b</c>, the smallest frame without an upload).
    /// </remarks>
    [TestFixture]
    [Category("Benchmark")]
    public sealed class SslUploadAllocationBenchmarks
    {
        private const int Rounds = 5;

        [UnityTest]
        public IEnumerator AllocatedBytesPerUpload()
        {
            // First: a skip inside Calibrate does not resume this iterator, so no `using` of it would run.
            using var meter = new AllocationMeter();
            yield return meter.Calibrate();

            var certificate = SslUploadWriteSizeBenchmarks.LoadCertificate();
            using var session = AssertAsync.Run(
                () => SslUploadSession.ConnectAsync(certificate, SslUploadWriteSizeBenchmarks.BodyBytes));
            session.Inner.DropWrites = true;

            foreach (var writeBytes in SslUploadWriteSizeBenchmarks.WriteSizes)
            {
                AssertAsync.Wait(session.WriteBodyAsync(writeBytes)); // warm
                session.Inner.ResetCounters();

                var rounds = new AllocationRounds();
                if (!meter.IsPrecise)
                {
                    yield return null;
                    for (var i = 0; i < Rounds; i++)
                    {
                        yield return null;
                        rounds.AddIdleFrame(meter.Allocated);
                    }
                }

                for (var round = 0; round < Rounds; round++)
                {
                    yield return null;
                    meter.Begin();
                    AssertAsync.Wait(session.WriteBodyAsync(writeBytes));
                    meter.End();
                    yield return null;
                    rounds.AddRound(meter.Allocated, units: 1);
                }

                SslUploadWriteSizeBenchmarks.PrintAllocation(
                    writeBytes,
                    rounds.TotalBytes,
                    rounds.ForeignFloorBytes,
                    session.Inner.LargestWriteBytes,
                    meter.Name);
            }
        }
    }
}
