using System;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Unity;
using UnityEngine;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #991: a download target that resolves to the root directory itself (or to a directory) must
    /// be rejected, and the atomic writer must never stage its temp file outside the root.
    /// </summary>
    public class PathSafetyRootTests
    {
        private string _parent;
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _parent = Path.Combine(
                Application.temporaryCachePath,
                "turbohttp-path-root",
                Guid.NewGuid().ToString("N"));
            _root = Path.Combine(_parent, "root");
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_parent))
                Directory.Delete(_parent, recursive: true);
        }

        [TestCase(".")]
        [TestCase("./")]
        [TestCase("./.")]
        [TestCase(".\\")]
        [TestCase("sub/")]
        [TestCase("sub\\")]
        [TestCase("sub/./")]
        public void ResolvePathWithinRoot_RootOrDirectoryTarget_Throws(string relativePath)
        {
            Assert.Throws<ArgumentException>(() =>
                PathSafety.ResolvePathWithinRoot(_root, relativePath, "relativePath"));
        }

        [TestCase(".")]
        [TestCase("./")]
        [TestCase("sub/")]
        public void ValidateRelativePath_RootOrDirectoryTarget_Throws(string relativePath)
        {
            Assert.Throws<ArgumentException>(() =>
                PathSafety.ValidateRelativePath(relativePath, "relativePath"));
        }

        [TestCase("file.bin", "file.bin")]
        [TestCase("./file.bin", "file.bin")]
        [TestCase("sub/./file.bin", "sub/file.bin")]
        [TestCase(".hidden", ".hidden")]
        public void ResolvePathWithinRoot_FileInsideRoot_Resolves(string relativePath, string expectedRelative)
        {
            var resolved = PathSafety.ResolvePathWithinRoot(_root, relativePath, "relativePath");

            var expected = Path.GetFullPath(Path.Combine(_root, expectedRelative));
            Assert.AreEqual(expected, resolved);
        }

        [Test]
        public void WriteAtomicFromStream_TargetIsRoot_ThrowsBeforeStagingInParent()
        {
            using var source = new MemoryStream(new byte[] { 1, 2, 3 });

            AssertAsync.ThrowsAsync<ArgumentException>(() =>
                PathSafety.WriteAtomicFromStreamAsync(
                    _root,
                    Path.GetFullPath(_root),
                    source,
                    options: null,
                    maxValidatorPayloadBytes: 0,
                    cancellationToken: default));

            Assert.AreEqual(0, source.Position, "no byte may be read before the containment check");
            CollectionAssert.IsEmpty(Directory.GetFiles(_parent), "nothing may be staged in the root's parent");
            CollectionAssert.IsEmpty(Directory.GetFileSystemEntries(_root));
        }

        [Test]
        public void WriteAtomicFromStream_TargetOutsideRoot_ThrowsWithoutWriting()
        {
            using var source = new MemoryStream(new byte[] { 1, 2, 3 });
            var outside = Path.Combine(_parent, "outside.bin");

            AssertAsync.ThrowsAsync<ArgumentException>(() =>
                PathSafety.WriteAtomicFromStreamAsync(
                    _root,
                    outside,
                    source,
                    options: null,
                    maxValidatorPayloadBytes: 0,
                    cancellationToken: default));

            Assert.AreEqual(0, source.Position);
            CollectionAssert.IsEmpty(Directory.GetFiles(_parent));
        }

        [Test]
        public void WriteAtomicAsync_TargetIsDirectory_ThrowsBeforeStagingInParent()
        {
            AssertAsync.ThrowsAsync<ArgumentException>(() =>
                PathSafety.WriteAtomicAsync(_root, new byte[] { 1, 2, 3 }, options: null, default));
            AssertAsync.ThrowsAsync<ArgumentException>(() =>
                PathSafety.WriteAtomicAsync(
                    _root + Path.DirectorySeparatorChar + "missing" + Path.DirectorySeparatorChar,
                    new byte[] { 1, 2, 3 },
                    options: null,
                    default));

            CollectionAssert.IsEmpty(Directory.GetFiles(_parent), "nothing may be staged in the directory's parent");
            CollectionAssert.IsEmpty(Directory.GetFileSystemEntries(_root));
        }

        [Test]
        public void WriteAtomicFromStream_TargetInsideRoot_Publishes()
        {
            var payload = new byte[] { 4, 5, 6 };
            using var source = new MemoryStream(payload);
            var target = PathSafety.ResolvePathWithinRoot(_root, "sub/file.bin", "relativePath");

            AssertAsync.Run(() =>
                PathSafety.WriteAtomicFromStreamAsync(
                    _root,
                    target,
                    source,
                    options: null,
                    maxValidatorPayloadBytes: 0,
                    cancellationToken: default));

            CollectionAssert.AreEqual(payload, File.ReadAllBytes(target));
            CollectionAssert.IsEmpty(Directory.GetFiles(_parent));
            CollectionAssert.AreEqual(
                new[] { "file.bin" },
                Array.ConvertAll(Directory.GetFiles(Path.GetDirectoryName(target)), Path.GetFileName));
        }
    }
}
