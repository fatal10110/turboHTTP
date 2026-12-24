using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #952: the startup sweep that <see cref="AudioClipHandler"/> triggers runs as a background task over the real
    /// temp root. The interleavings are covered Unity-free in TempFileBackgroundSweepTests.
    /// </summary>
    public class TempFileStartupSweepTests
    {
        private const string Stale = "session-00000000000000000000000000000952";
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        public void StartupSweep_IsABackgroundTask_AndRemovesAStaleSessionFromTheRealRoot()
        {
            var manager = UnityTempFileManager.Shared;
            manager.EnsureStartupSweep();
            Assert.AreNotSame(Task.CompletedTask, manager.StartupSweep, "EnsureStartupSweep started a task");
            Assert.IsTrue(manager.StartupSweep.Wait(Bound));

            Assert.IsTrue(manager.TryReservePath(".wav", out var reserved));
            var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(reserved)));
            var staleDirectory = Path.Combine(root, Stale);
            var marker = staleDirectory + ".owner";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(reserved));
                File.WriteAllText(reserved, "x");
                Directory.CreateDirectory(Path.Combine(staleDirectory, "03"));
                File.WriteAllText(Path.Combine(staleDirectory, "03", "turbohttp-audio-stale.wav"), "x");
                File.WriteAllText(marker, new TempSessionOwner(int.MaxValue, 1).Format());

                // Old enough to be stale also where the platform cannot probe processes.
                File.SetLastWriteTimeUtc(marker, DateTime.UtcNow - UnityTempFileManager.UnknownOwnerMaxAge - TimeSpan.FromHours(1));

                Assert.IsTrue(manager.StartSweep(root, UnityTempFileManager.ProbeOwnerProcess).Wait(Bound));

                Assert.IsFalse(Directory.Exists(staleDirectory));
                Assert.IsFalse(File.Exists(marker));
                Assert.IsTrue(File.Exists(reserved), "the current session's file is kept");
            }
            finally
            {
                manager.ReleaseAndScheduleDelete(reserved);
                if (Directory.Exists(staleDirectory))
                    Directory.Delete(staleDirectory, true);
                File.Delete(marker);
            }
        }
    }
}
