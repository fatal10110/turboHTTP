using System.Collections;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// #1263: the HTTP/2 streamed upload (<c>Http2Connection.SendStreamingDataAsync</c>, known and unknown
    /// length, without trailers) must not allocate per DATA frame in optimized code (<see cref="Http2UploadBudget"/>).
    /// The upload is <see cref="Http2StreamedUploadRun"/>; <c>Http2StreamedUploadAllocationTests</c> runs the
    /// same upload on .NET in the Unity-free job (that fixture is compiled for .NET only).
    /// </summary>
    public sealed partial class StreamingAllocationGateTests
    {
        // Optimized code allocates nothing per DATA frame (precise 0, 32 B/frame on the frame counter, as the
        // HTTP/1.1 upload gates). Without the optimizer (the Test Runner's development players, #438) every async
        // method on the per-chunk path allocates its state machine: SendBufferedDataAsync, WriteFrameLockedAsync
        // and Http2FrameCodec.WriteFrameAsync, 368-369 B per frame on unoptimized .NET
        // (Http2StreamedUploadAllocationTests allows 376). The unoptimized budgets come from the first player run
        // that measured these gates (2026-12-21, main 9be530c3, Unity 2022.3.62f3, Win64, 5 of 5 rounds equal):
        //           known length   unknown length   budget
        //   Mono    433            434              448 = 434 + 14
        //   IL2CPP  474            475              488 = 475 + 13
        // The margin is below the smallest managed object (24 B), so a new allocation per frame still fails. The
        // measured numbers match the object sizes of the three state machines from their fields and each runtime's
        // async builder layout: 192 + 104 + 136 = 432 B on Mono, 216 + 112 + 144 = 472 B on IL2CPP (#1263).
        // #720 came after that run: the state machine of WriteFrameAsync keeps the frame buffer too, 8 B more on
        // .NET. The budgets are unchanged; the next player run measures the new numbers.
        private static readonly AllocationBudget Http2UploadBudget = new AllocationBudget(
            precise: 0,
            optimizedFrame: 32,
            unoptimizedMonoFrame: 448,
            unoptimizedIl2CppFrame: 488);

        [UnityTest]
        public IEnumerator Http2StreamedUploadKnownLength_ManagedBytesPerDataFrame_StaysWithinBudget()
        {
            return MeasureHttp2Upload("http2_streamed_upload_content_length", knownLength: true, budget: Http2UploadBudget);
        }

        [UnityTest]
        public IEnumerator Http2StreamedUploadUnknownLength_ManagedBytesPerDataFrame_StaysWithinBudget()
        {
            return MeasureHttp2Upload("http2_streamed_upload_unknown_length", knownLength: false, budget: Http2UploadBudget);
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
