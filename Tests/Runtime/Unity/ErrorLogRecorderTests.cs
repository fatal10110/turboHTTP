using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>#1306: an informational line logged from another thread inside the window does not count as an error.</summary>
    public class ErrorLogRecorderTests
    {
        [Test]
        public void InfoLineFromAnotherThread_InsideTheWindow_IsNotAnError()
        {
            // Created and disposed on the test (main) thread: Unity registers a log callback only from the
            // main thread (#1513); AssertAsync.Run runs its delegate on a worker.
            using var errors = new ErrorLogRecorder();

            AssertAsync.Run(async () =>
            {
                // The shape of the device runner's heartbeat, logged off the main thread like the runner's.
                // logMessageReceivedThreaded runs on the logging thread, so it has run once Task.Run completed.
                await Task.Run(() => Debug.Log("TURBOHTTP_DEVICE_HEARTBEAT n=1 up_s=1 test=ErrorLogRecorderTests")).ConfigureAwait(false);
            });

            Assert.GreaterOrEqual(errors.ObservedCount, 1, "the recorder saw the line, so the window was open");
            errors.AssertNone("a [Log] line is not an error");
        }

        [Test]
        public void ErrorExceptionAndAssert_AreRecorded_LogAndWarningAreNot()
        {
            using var errors = new ErrorLogRecorder();

            errors.OnLog("info", string.Empty, LogType.Log);
            errors.OnLog("warn", string.Empty, LogType.Warning);
            errors.OnLog("err", string.Empty, LogType.Error);
            errors.OnLog("exc", string.Empty, LogType.Exception);
            errors.OnLog("assert", string.Empty, LogType.Assert);

            CollectionAssert.AreEqual(new[] { "Error: err", "Exception: exc", "Assert: assert" }, errors.Errors);
            Assert.AreEqual(5, errors.ObservedCount);
        }

        // #1721: the tests that assert "no warning either" keep that with includeWarnings.
        [Test]
        public void IncludeWarnings_RecordsWarningsToo_LogIsStillNot()
        {
            using var recorded = new ErrorLogRecorder(includeWarnings: true);

            recorded.OnLog("info", string.Empty, LogType.Log);
            recorded.OnLog("warn", string.Empty, LogType.Warning);
            recorded.OnLog("err", string.Empty, LogType.Error);

            CollectionAssert.AreEqual(new[] { "Warning: warn", "Error: err" }, recorded.Errors);
        }

        [Test]
        public void Disposed_StopsRecording()
        {
            var errors = new ErrorLogRecorder();
            errors.Dispose();

            errors.OnLog("late", string.Empty, LogType.Error);

            Assert.IsEmpty(errors.Errors);
        }
    }
}
