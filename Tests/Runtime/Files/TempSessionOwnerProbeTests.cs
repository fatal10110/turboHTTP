using System;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// #1486: the liveness probe of a temp-file session owner. On a Posix IL2CPP player the process API returns a
    /// process for every PID and cannot read start times, so the null signal decides whether the owner exists.
    /// Only a positive "no such process" may read as Gone, because Gone deletes the session's files.
    /// </summary>
    [TestFixture]
    public class TempSessionOwnerProbeTests
    {
        private const int Pid = 4242;
        private const int AccessDenied = 13; // EACCES
        private static readonly long Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private static readonly long OtherStart = Start + TimeSpan.FromHours(1).Ticks;

        // The process API of a Posix IL2CPP player: every PID "exists", no start time is readable.
        private static readonly Func<int, long> PosixIl2CppProcessApi = _ => 0;
        private static readonly Func<int, long> NoSuchProcess = _ => throw new ArgumentException("not running");
        private static readonly Func<int, long> ProcessApiFails = _ => throw new NotSupportedException();

        [TestCase(0L)]
        [TestCase(1L)]
        public void MissingProcess_OnPosixIl2Cpp_IsGone(long recordedStart)
        {
            Assert.AreEqual(
                TempSessionOwnerState.Gone,
                Probe(recordedStart, UnityTempFileManager.PosixNoSuchProcess, PosixIl2CppProcessApi));
        }

        [TestCase(0)]
        [TestCase(UnityTempFileManager.PosixNotPermitted)]
        public void ExistingProcess_IsAlive_WhateverTheProcessApiCannotSee(int signalError)
        {
            foreach (var recordedStart in new[] { 0L, Start })
            {
                Assert.AreEqual(TempSessionOwnerState.Alive, Probe(recordedStart, signalError, PosixIl2CppProcessApi));
                Assert.AreEqual(TempSessionOwnerState.Alive, Probe(recordedStart, signalError, NoSuchProcess));
                Assert.AreEqual(TempSessionOwnerState.Alive, Probe(recordedStart, signalError, ProcessApiFails));
            }
        }

        [TestCase(0)]
        [TestCase(UnityTempFileManager.PosixNotPermitted)]
        [TestCase(UnityTempFileManager.NullSignalUnavailable)]
        public void ReusedPid_IsGone_OnlyWhenBothStartTimesAreKnownAndDiffer(int signalError)
        {
            Assert.AreEqual(TempSessionOwnerState.Gone, Probe(Start, signalError, _ => OtherStart));
            Assert.AreEqual(TempSessionOwnerState.Alive, Probe(Start, signalError, _ => Start));
            Assert.AreEqual(TempSessionOwnerState.Alive, Probe(0, signalError, _ => OtherStart));
            Assert.AreEqual(TempSessionOwnerState.Alive, Probe(Start, signalError, _ => 0));
        }

        [Test]
        public void UnexpectedSignalError_IsUnknown_NeverGone()
        {
            Assert.AreEqual(TempSessionOwnerState.Unknown, Probe(Start, AccessDenied, NoSuchProcess));
            Assert.AreEqual(TempSessionOwnerState.Unknown, Probe(Start, AccessDenied, _ => OtherStart));
        }

        [Test]
        public void WithoutTheSignal_TheProcessApiDecides()
        {
            const int none = UnityTempFileManager.NullSignalUnavailable;
            Assert.AreEqual(TempSessionOwnerState.Gone, Probe(Start, none, NoSuchProcess));
            Assert.AreEqual(TempSessionOwnerState.Unknown, Probe(Start, none, ProcessApiFails));
        }

        [Test]
        public void UnknownOwner_IsNotProbed()
        {
            Assert.AreEqual(
                TempSessionOwnerState.Unknown,
                UnityTempFileManager.ProbeOwnerProcess(
                    default,
                    _ => throw new InvalidOperationException("signalled"),
                    _ => throw new InvalidOperationException("looked up")));
        }

        [Test]
        public void NullSignal_FindsThisProcess_AndReportsAMissingOne()
        {
            var current = UnityTempFileManager.ReadCurrentProcessOwner();
            Assert.IsTrue(current.IsKnown);
            var posix = Path.DirectorySeparatorChar == '/';

            Assert.AreEqual(
                posix ? 0 : UnityTempFileManager.NullSignalUnavailable,
                UnityTempFileManager.SendNullSignal(current.ProcessId));

            // int.MaxValue is above the highest PID of Linux, Android and macOS.
            Assert.AreEqual(
                posix ? UnityTempFileManager.PosixNoSuchProcess : UnityTempFileManager.NullSignalUnavailable,
                UnityTempFileManager.SendNullSignal(int.MaxValue));

            // Zero and negative values would address process groups.
            Assert.AreEqual(UnityTempFileManager.NullSignalUnavailable, UnityTempFileManager.SendNullSignal(0));
            Assert.AreEqual(UnityTempFileManager.NullSignalUnavailable, UnityTempFileManager.SendNullSignal(-1));
        }

        [Test]
        public void Sweep_OnPosixIl2Cpp_RemovesTheDeadSession_AndKeepsTheLiveOne()
        {
            const string dead = "session-00000000000000000000000000001486";
            const string live = "session-00000000000000000000000000001487";
            var root = Path.Combine(Path.GetTempPath(), "turbohttp-owner-probe", Guid.NewGuid().ToString("N"));
            try
            {
                var deadFile = CreateSession(root, dead, Pid);
                var liveFile = CreateSession(root, live, Pid + 1);

                var sweep = new UnityTempFileManager().StartSweep(
                    root,
                    owner => UnityTempFileManager.ProbeOwnerProcess(
                        owner,
                        pid => pid == Pid ? UnityTempFileManager.PosixNoSuchProcess : 0,
                        PosixIl2CppProcessApi));
                Assert.IsTrue(sweep.Wait(TimeSpan.FromSeconds(30)));

                Assert.IsFalse(File.Exists(deadFile));
                Assert.IsFalse(File.Exists(Path.Combine(root, dead + ".owner")));
                Assert.IsTrue(File.Exists(liveFile));
                Assert.IsTrue(File.Exists(Path.Combine(root, live + ".owner")));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        private static TempSessionOwnerState Probe(long recordedStart, int signalError, Func<int, long> readStartTime)
        {
            return UnityTempFileManager.ProbeOwnerProcess(
                new TempSessionOwner(Pid, recordedStart),
                pid => pid == Pid ? signalError : throw new InvalidOperationException("signalled another process"),
                readStartTime);
        }

        // A marker without a start time, as a Posix IL2CPP player writes it.
        private static string CreateSession(string root, string session, int processId)
        {
            var file = Path.Combine(root, session, "03", "turbohttp-audio-" + session + ".wav");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, "x");
            File.WriteAllText(Path.Combine(root, session + ".owner"), new TempSessionOwner(processId, 0).Format());
            return file;
        }
    }
}
