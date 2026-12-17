using System;
using System.IO;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #992: the non-atomic replace fallback keeps the previous file, integrity is checked before any
    /// byte is written, and stale temp siblings of a destination are swept on the next write.
    /// </summary>
    public class PathSafetyAtomicWriteTests
    {
        private const string StaleId = "0123456789abcdef0123456789abcdef";
        private string _root;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "turbohttp-atomic-write", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _path = Path.Combine(_root, "payload.bin");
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
        public void ReplaceFailure_ThenFailingMove_LeavesPreviousFileIntact()
        {
            File.WriteAllText(_path, "old", Encoding.UTF8);
            var ops = new FailingOps(_path, failMoveIntoDestination: true);

            Assert.Throws<IOException>(() =>
                PathSafety.WriteAtomicAsync(_path, Encoding.UTF8.GetBytes("new"), null, ops, default)
                    .GetAwaiter().GetResult());

            Assert.AreEqual(1, ops.ReplaceCalls);
            Assert.AreEqual("old", File.ReadAllText(_path, Encoding.UTF8));
            CollectionAssert.AreEquivalent(new[] { "payload.bin" }, ListNames());
        }

        [Test]
        public void ReplaceFailure_FallbackPublishesNewFileAndRemovesBackup()
        {
            File.WriteAllText(_path, "old", Encoding.UTF8);
            var ops = new FailingOps(_path, failMoveIntoDestination: false);

            PathSafety.WriteAtomicAsync(_path, Encoding.UTF8.GetBytes("new"), null, ops, default)
                .GetAwaiter().GetResult();

            Assert.AreEqual(1, ops.ReplaceCalls);
            Assert.AreEqual("new", File.ReadAllText(_path, Encoding.UTF8));
            CollectionAssert.AreEquivalent(new[] { "payload.bin" }, ListNames());
        }

        [Test]
        public void ChecksumMismatch_IsDetectedBeforeAnyTempFileIsWritten()
        {
            File.WriteAllText(_path, "old", Encoding.UTF8);
            var siblingsSeenByValidator = -1;
            var options = new UnityAtomicWriteOptions
            {
                IntegrityValidator = _ =>
                {
                    siblingsSeenByValidator = Directory.GetFiles(_root, "payload.bin.tmp-*").Length;
                    return false;
                }
            };

            AssertAsync.ThrowsAsync<InvalidOperationException>(() =>
                PathSafety.WriteAtomicAsync(_path, new byte[] { 1, 2, 3 }, options, default));

            Assert.AreEqual(0, siblingsSeenByValidator, "the payload was staged on disk before validation");
            Assert.AreEqual("old", File.ReadAllText(_path, Encoding.UTF8));

            var sha = new UnityAtomicWriteOptions { ExpectedSha256Hex = "00" };
            AssertAsync.ThrowsAsync<InvalidOperationException>(() =>
                PathSafety.WriteAtomicAsync(_path, new byte[] { 1, 2, 3 }, sha, default));
            CollectionAssert.AreEquivalent(new[] { "payload.bin" }, ListNames());
        }

        [Test]
        public void WriteAtomicAsync_SweepsStaleTempSiblingsOfTheSameDestination()
        {
            CreateFile("payload.bin.tmp-" + StaleId);
            CreateFile("payload.bin.bak-" + StaleId);
            CreateFile("other.bin.tmp-" + StaleId);
            CreateFile("payload.bin.tmp-keep");

            PathSafety.WriteAtomicAsync(_path, Encoding.UTF8.GetBytes("new"), null, default)
                .GetAwaiter().GetResult();

            Assert.AreEqual("new", File.ReadAllText(_path, Encoding.UTF8));
            CollectionAssert.AreEquivalent(
                new[] { "payload.bin", "other.bin.tmp-" + StaleId, "payload.bin.tmp-keep" },
                ListNames());
        }

        [Test]
        public void StreamingWrite_SweepsStaleTempSiblingsOfTheSameDestination()
        {
            CreateFile("payload.bin.tmp-" + StaleId);

            using (var source = new MemoryStream(Encoding.UTF8.GetBytes("streamed")))
            {
                PathSafety.WriteAtomicFromStreamAsync(_root, _path, source, null, 0, default)
                    .GetAwaiter().GetResult();
            }

            Assert.AreEqual("streamed", File.ReadAllText(_path, Encoding.UTF8));
            CollectionAssert.AreEquivalent(new[] { "payload.bin" }, ListNames());
        }

        [Test]
        public void Sweep_KeepsTheTempFileOfAWriteStillRunningInThisProcess()
        {
            // The outer write's validator runs while its temp file is staged; a second write of the
            // same destination started there must not sweep that temp file.
            var options = new UnityAtomicWriteOptions
            {
                IntegrityValidator = _ =>
                {
                    PathSafety.WriteAtomicAsync(_path, Encoding.UTF8.GetBytes("inner"), null, default)
                        .GetAwaiter().GetResult();
                    return true;
                }
            };

            using (var source = new MemoryStream(Encoding.UTF8.GetBytes("outer")))
            {
                PathSafety.WriteAtomicFromStreamAsync(_root, _path, source, options, 0, default)
                    .GetAwaiter().GetResult();
            }

            Assert.AreEqual("outer", File.ReadAllText(_path, Encoding.UTF8));
            CollectionAssert.AreEquivalent(new[] { "payload.bin" }, ListNames());
        }

        private void CreateFile(string name)
        {
            File.WriteAllText(Path.Combine(_root, name), "stale", Encoding.UTF8);
        }

        private string[] ListNames()
        {
            var files = Directory.GetFiles(_root);
            for (var i = 0; i < files.Length; i++)
                files[i] = Path.GetFileName(files[i]);
            return files;
        }

        private sealed class FailingOps : AtomicFileOps
        {
            private readonly string _destination;
            private readonly bool _failMoveIntoDestination;
            private bool _backupTaken;

            public FailingOps(string destination, bool failMoveIntoDestination)
            {
                _destination = Path.GetFullPath(destination);
                _failMoveIntoDestination = failMoveIntoDestination;
            }

            public int ReplaceCalls { get; private set; }

            internal override void Replace(string sourcePath, string destinationPath)
            {
                ReplaceCalls++;
                throw new IOException("simulated replace failure");
            }

            internal override void Move(string sourcePath, string destinationPath)
            {
                var intoDestination = string.Equals(Path.GetFullPath(destinationPath), _destination, StringComparison.Ordinal);
                if (string.Equals(Path.GetFullPath(sourcePath), _destination, StringComparison.Ordinal))
                    _backupTaken = true;

                // Fail only the move of the staged file; the restore of the backup still succeeds.
                if (_failMoveIntoDestination && intoDestination && _backupTaken &&
                    Path.GetFileName(sourcePath).Contains(".tmp-"))
                {
                    throw new IOException("simulated move failure");
                }

                base.Move(sourcePath, destinationPath);
            }
        }
    }
}
