using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// The complete partial reaches stable storage before the commit rename (#1024).
    /// </summary>
    public class FileDownloaderDurabilityTests
    {
        private const string Url = "https://test.com/file.bin";
        private static readonly byte[] Body = { 1, 2, 3, 4, 5, 6, 7, 8 };

        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_durability_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        [Test]
        public void FlushToDisk_DefaultsToTrue()
        {
            Assert.IsTrue(new DownloadOptions().FlushToDisk);
        }

        [Test]
        public void Download_ByDefault_FlushesTheCompletePartialToDiskBeforeTheCommit()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "durable.bin");
                var operations = new RecordingOperations();
                var downloader = CreateDownloader(operations);

                var result = await downloader.DownloadFileAsync(Url, dest);

                CollectionAssert.AreEqual(
                    new[] { "flush:" + dest + ".part", "commit:" + dest + ".part" },
                    operations.Events);
                Assert.AreEqual(Body.Length, operations.FlushedLength, "every byte is written before the flush");
                Assert.AreEqual(Body, File.ReadAllBytes(result.FilePath));
            });
        }

        [Test]
        public void Download_FlushToDiskFalse_CommitsWithoutTheDiskFlush()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "fast.bin");
                var operations = new RecordingOperations();
                var downloader = CreateDownloader(operations);

                await downloader.DownloadFileAsync(Url, dest, new DownloadOptions { FlushToDisk = false });

                CollectionAssert.AreEqual(new[] { "commit:" + dest + ".part" }, operations.Events);
                Assert.AreEqual(Body, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void Download_FlushToDiskFails_DoesNotCommitAndLeavesTheDestinationUntouched()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "existing.bin");
                File.WriteAllBytes(dest, new byte[] { 9, 9 });
                var operations = new RecordingOperations { FailFlush = true };
                var downloader = CreateDownloader(operations);

                IOException caught = null;
                try
                {
                    await downloader.DownloadFileAsync(Url, dest);
                }
                catch (IOException ex)
                {
                    caught = ex;
                }

                Assert.IsNotNull(caught, "the flush failure reaches the caller");
                CollectionAssert.AreEqual(new[] { "flush:" + dest + ".part" }, operations.Events);
                Assert.AreEqual(new byte[] { 9, 9 }, File.ReadAllBytes(dest), "the old file is kept");
            });
        }

        private static FileDownloader CreateDownloader(RecordingOperations operations)
        {
            var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), Body);
            var client = new UHttpClient(new UHttpClientOptions { Transport = transport });
            return new FileDownloader(client) { PartFileOperations = operations };
        }

        private sealed class RecordingOperations : FileDownloader.IPartFileOperations
        {
            internal readonly List<string> Events = new List<string>();
            internal long FlushedLength = -1;
            internal bool FailFlush;

            public void FlushToDisk(FileStream partFile)
            {
                Events.Add("flush:" + partFile.Name);
                FlushedLength = partFile.Length;
                if (FailFlush)
                    throw new IOException("simulated fsync failure");
                FileDownloader.DefaultPartFileOperations.Instance.FlushToDisk(partFile);
            }

            public void Commit(string partPath, string destinationPath)
            {
                Events.Add("commit:" + partPath);
                FileDownloader.DefaultPartFileOperations.Instance.Commit(partPath, destinationPath);
            }
        }
    }
}
