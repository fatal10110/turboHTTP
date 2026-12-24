using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// #952: the startup sweep of the audio temp root runs on the thread pool, beside reservations, and never
    /// deletes a file reserved while it runs. The owner probe holds the sweep in the middle of its work.
    /// </summary>
    [TestFixture]
    public class TempFileBackgroundSweepTests
    {
        private const string Stale = "session-00000000000000000000000000000009";
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        private string _root;
        private string _staleFile;
        private ManualResetEventSlim _sweepEntered;
        private ManualResetEventSlim _releaseSweep;
        private int _sweepThreadId;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "turbohttp-background-sweep", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            File.WriteAllText(MarkerPath(Stale), new TempSessionOwner(int.MaxValue, 1).Format());
            _staleFile = Path.Combine(_root, Stale, "03", "turbohttp-audio-stale.wav");
            WriteFile(_staleFile);

            _sweepEntered = new ManualResetEventSlim();
            _releaseSweep = new ManualResetEventSlim();
            _sweepThreadId = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _releaseSweep.Set();
            try
            {
                Directory.Delete(_root, true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        [Test]
        public void StartSweep_ReturnsWhileTheSweepRuns_AndKeepsAPathReservedMeanwhile()
        {
            var manager = new UnityTempFileManager();

            var sweep = manager.StartSweep(_root, HoldThenReportGone);

            Assert.IsFalse(sweep.IsCompleted, "the caller does not run the sweep");
            Assert.IsTrue(_sweepEntered.Wait(Bound), "the sweep reached the stale session");
            Assert.AreNotEqual(Thread.CurrentThread.ManagedThreadId, _sweepThreadId);
            Assert.IsTrue(File.Exists(_staleFile));

            Assert.IsTrue(manager.TryReservePath(_root, ".wav", out var reserved), "the sweep blocks no reservation");
            WriteFile(reserved);

            Finish(sweep);
            Assert.IsFalse(File.Exists(_staleFile), "the stale session is deleted");
            Assert.IsFalse(File.Exists(MarkerPath(Stale)));
            Assert.IsTrue(File.Exists(reserved), "a path reserved during the sweep is kept");
            Assert.AreEqual(1, manager.GetMetrics().StartupSweepDeleted);
        }

        [Test]
        public void ResetDuringSweep_KeepsTheFilesOfTheNextSession()
        {
            var manager = new UnityTempFileManager();
            var sweep = manager.StartSweep(_root, HoldThenReportGone);
            Assert.IsTrue(_sweepEntered.Wait(Bound), "the sweep reached the stale session");
            var sweptBy = manager.SessionName;

            // Enter Play Mode without a domain reload: the sweep of the previous session is still running.
            manager.Reset();
            Assert.AreNotEqual(sweptBy, manager.SessionName);
            Assert.IsTrue(manager.TryReservePath(_root, ".wav", out var reserved));
            WriteFile(reserved);

            // A session whose marker could not be written is the strictest case: only its name protects it.
            File.Delete(MarkerPath(manager.SessionName));

            Finish(sweep);
            Assert.IsFalse(File.Exists(_staleFile), "the stale session is deleted");
            Assert.IsTrue(File.Exists(reserved), "the next session's file is kept");
            Assert.AreEqual(0, manager.GetMetrics().StartupSweepDeleted, "the metrics belong to the next session");
        }

        [Test]
        public void SweepListingASessionStartedAfterIt_KeepsThatSession()
        {
            var manager = new UnityTempFileManager();
            manager.Reset();
            Assert.IsTrue(manager.TryReservePath(_root, ".wav", out var reserved));
            WriteFile(reserved);

            // Every marker counts as gone, the way an older session of this process does.
            Finish(manager.StartSweep(_root, _ => TempSessionOwnerState.Gone));

            Assert.IsFalse(File.Exists(_staleFile));
            Assert.IsTrue(File.Exists(reserved));
            Assert.IsTrue(File.Exists(MarkerPath(manager.SessionName)));
        }

        private TempSessionOwnerState HoldThenReportGone(TempSessionOwner owner)
        {
            _sweepThreadId = Thread.CurrentThread.ManagedThreadId;
            _sweepEntered.Set();
            _releaseSweep.Wait(Bound);
            return TempSessionOwnerState.Gone;
        }

        private void Finish(Task sweep)
        {
            _releaseSweep.Set();
            Assert.IsTrue(sweep.Wait(Bound), "the sweep ends");
        }

        private string MarkerPath(string session)
        {
            return Path.Combine(_root, session + ".owner");
        }

        private static void WriteFile(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "x");
        }
    }
}
