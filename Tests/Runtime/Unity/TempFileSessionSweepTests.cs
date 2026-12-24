using System;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1005: temp files live in per-session directories and the startup sweep removes only the
    /// sessions whose owner process is gone, so a second instance keeps the first one's files.
    /// </summary>
    public class TempFileSessionSweepTests
    {
        private const string Own = "session-00000000000000000000000000000001";
        private const string Live = "session-00000000000000000000000000000002";
        private const string Dead = "session-00000000000000000000000000000003";
        private const string Orphan = "session-00000000000000000000000000000004";
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "turbohttp-session-sweep", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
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
        public void Sweep_KeepsLiveAndOwnSessions_RemovesDeadOrphanAndLegacyFiles()
        {
            var own = CreateSessionFile(Own, withMarker: true);
            var live = CreateSessionFile(Live, withMarker: true);
            var dead = CreateSessionFile(Dead, withMarker: true);
            CreateSessionFile(Orphan, withMarker: false);
            var legacy = Path.Combine(_root, "07", "turbohttp-audio-legacy.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(legacy));
            File.WriteAllText(legacy, "x");

            var deleted = UnityTempFileManager.SweepStaleSessions(
                _root,
                session => session == Own,
                marker => Path.GetFileName(marker) == Dead + ".owner");

            Assert.AreEqual(3, deleted);
            Assert.IsTrue(File.Exists(own), "own session file deleted");
            Assert.IsTrue(File.Exists(live), "a live instance's file was deleted");
            Assert.IsFalse(Directory.Exists(Path.Combine(_root, Dead)));
            Assert.IsFalse(File.Exists(Path.Combine(_root, Dead + ".owner")));
            Assert.IsFalse(Directory.Exists(Path.Combine(_root, Orphan)));
            Assert.IsFalse(File.Exists(legacy));
            Assert.IsTrue(File.Exists(Path.Combine(_root, Live + ".owner")));
        }

        [Test]
        public void OwnerProbe_LiveProcessIsAlive_MissingProcessIsGone()
        {
            var current = UnityTempFileManager.ReadCurrentProcessOwner();
            if (!current.IsKnown)
                TestRequirements.IgnoreEnvironment("the process API is unavailable on this player");

            Assert.AreEqual(TempSessionOwnerState.Alive, UnityTempFileManager.ProbeOwnerProcess(current));

            // int.MaxValue is above Linux/macOS pid_max and not a multiple of 4 (Windows PIDs are).
            Assert.AreEqual(
                TempSessionOwnerState.Gone,
                UnityTempFileManager.ProbeOwnerProcess(new TempSessionOwner(int.MaxValue, 0)));

            // Same PID, different start time: the PID was reused, the owner is gone.
            var reused = new TempSessionOwner(current.ProcessId, current.StartTimeUtcTicks - TimeSpan.FromHours(1).Ticks);
            if (current.StartTimeUtcTicks != 0)
                Assert.AreEqual(TempSessionOwnerState.Gone, UnityTempFileManager.ProbeOwnerProcess(reused));
        }

        [Test]
        public void IsSessionOwnerGone_UsesProbe_AndAgesOutUnknownOwners()
        {
            var now = DateTime.UtcNow;
            var other = new TempSessionOwner(4242, 1000);
            var self = new TempSessionOwner(7, 5000);
            var marker = Path.Combine(_root, Live + ".owner");
            File.WriteAllText(marker, other.Format());

            Assert.IsFalse(UnityTempFileManager.IsSessionOwnerGone(marker, self, _ => TempSessionOwnerState.Alive, now));
            Assert.IsTrue(UnityTempFileManager.IsSessionOwnerGone(marker, self, _ => TempSessionOwnerState.Gone, now));

            // An earlier session of this same process (reset by Enter Play Mode) is stale.
            File.WriteAllText(marker, self.Format());
            Assert.IsTrue(UnityTempFileManager.IsSessionOwnerGone(marker, self, _ => TempSessionOwnerState.Alive, now));

            // Unprobeable (or unreadable) owners are kept until the marker is older than the limit.
            File.WriteAllText(marker, "not a marker");
            File.SetLastWriteTimeUtc(marker, now);
            Assert.IsFalse(UnityTempFileManager.IsSessionOwnerGone(marker, self, _ => TempSessionOwnerState.Alive, now));
            File.WriteAllText(marker, other.Format());
            File.SetLastWriteTimeUtc(marker, now);
            Assert.IsFalse(UnityTempFileManager.IsSessionOwnerGone(marker, self, _ => TempSessionOwnerState.Unknown, now));
            Assert.IsTrue(UnityTempFileManager.IsSessionOwnerGone(
                marker,
                self,
                _ => TempSessionOwnerState.Unknown,
                now + UnityTempFileManager.UnknownOwnerMaxAge + TimeSpan.FromMinutes(1)));
        }

        [Test]
        public void TryReservePath_PlacesFilesInThisSessionsDirectoryWithAnOwnerMarker()
        {
            var manager = UnityTempFileManager.Shared;
            Assert.IsTrue(manager.TryReservePath(".wav", out var path));
            try
            {
                var shardDirectory = Path.GetDirectoryName(path);
                var sessionDirectory = Path.GetDirectoryName(shardDirectory);
                Assert.AreEqual(manager.SessionName, Path.GetFileName(sessionDirectory));
                Assert.IsTrue(File.Exists(Path.Combine(Path.GetDirectoryName(sessionDirectory), manager.SessionName + ".owner")));
            }
            finally
            {
                manager.ReleaseAndScheduleDelete(path);
            }
        }

        private string CreateSessionFile(string session, bool withMarker)
        {
            if (withMarker)
                File.WriteAllText(Path.Combine(_root, session + ".owner"), "1 0");

            var file = Path.Combine(_root, session, "03", "turbohttp-audio-" + session + ".wav");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, "x");
            return file;
        }
    }
}
