using System.Collections;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #1263: the HTTP/2 streamed upload (<c>Http2Connection.SendStreamingDataAsync</c>, known and unknown
    /// length, without trailers) must not allocate per DATA frame, judged with the budget of the HTTP/1.1
    /// streamed-upload gates (<see cref="NoPerUnitAllocation"/>). The upload is
    /// <see cref="Http2StreamedUploadRun"/>; <see cref="Http2StreamedUploadAllocationTests"/> runs the same
    /// upload on .NET in the Unity-free job.
    /// </summary>
    public sealed partial class StreamingAllocationGateTests
    {
        [UnityTest]
        public IEnumerator Http2StreamedUploadKnownLength_ManagedBytesPerDataFrame_StaysWithinBudget()
        {
            return MeasureHttp2Upload("http2_streamed_upload_content_length", knownLength: true, budget: NoPerUnitAllocation);
        }

        [UnityTest]
        public IEnumerator Http2StreamedUploadUnknownLength_ManagedBytesPerDataFrame_StaysWithinBudget()
        {
            return MeasureHttp2Upload("http2_streamed_upload_unknown_length", knownLength: false, budget: NoPerUnitAllocation);
        }

        /// <summary>
        /// Managed bytes allocated while the upload runs, divided by its non-empty DATA frames, judged as
        /// <see cref="MeasureUpload"/> judges the HTTP/1.1 upload. Each round's connection, stream, request and
        /// read session and the warm-up run sit outside the measured frame; the upload completes synchronously,
        /// so it runs on the measuring thread.
        /// </summary>
        private static IEnumerator MeasureHttp2Upload(string name, bool knownLength, AllocationBudget budget)
        {
            using var meter = new AllocationMeter();
            yield return meter.Calibrate();

            using (var warmup = new Http2StreamedUploadRun(knownLength))
            {
                warmup.Send();
                warmup.AssertFraming();
            }

            var rounds = new AllocationRounds();
            yield return RecordIdleFrames(meter, rounds);

            for (var round = 0; round < MeasurementRounds; round++)
            {
                using var run = new Http2StreamedUploadRun(knownLength);

                yield return null;
                meter.Begin();
                run.Send();
                meter.End();
                yield return null;

                run.AssertFraming();
                rounds.AddRound(meter.Allocated, run.DataFrames);
            }

            AssertWithinBudget(name, "DATA frame", meter, rounds, budget);
        }
    }
}
