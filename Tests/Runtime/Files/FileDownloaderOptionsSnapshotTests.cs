using System;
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
    /// <see cref="FileDownloader.DownloadFileAsync"/> reads its <see cref="DownloadOptions"/> once, at
    /// entry (#1019): changing the instance from the progress callback while the body streams does not
    /// change that download's checksum, resume or progress rules. The Content-Length it reports is
    /// parsed as RFC 9110 <c>1*DIGIT</c> only.
    /// </summary>
    public class FileDownloaderOptionsSnapshotTests
    {
        private const string Url = "https://test.com/file.bin";
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_snapshot_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        [Test]
        public void ExpectedHashesSetDuringDownload_AreIgnored()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "set.bin");
                var options = new DownloadOptions { EnableResume = false };
                options.Progress = new CallbackProgress(_ =>
                {
                    options.ExpectedMd5 = new string('0', 32);
                    options.ExpectedSha256 = new string('0', 64);
                });
                var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[] { 1, 2, 3 });

                var result = await CreateDownloader(transport).DownloadFileAsync(Url, dest, options);

                Assert.AreEqual(3L, result.FileSize);
                Assert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void ExpectedSha256ClearedDuringDownload_IsStillVerified()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "cleared.bin");
                var options = new DownloadOptions { EnableResume = false, ExpectedSha256 = new string('0', 64) };
                options.Progress = new CallbackProgress(_ => options.ExpectedSha256 = null);
                var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[] { 1, 2, 3 });

                var ex = AssertAsync.ThrowsAsync<ChecksumMismatchException>(
                    () => CreateDownloader(transport).DownloadFileAsync(Url, dest, options));

                Assert.AreEqual("SHA256", ex.Algorithm);
                Assert.IsFalse(File.Exists(dest), "a mismatching file is never committed");
                Assert.IsFalse(File.Exists(dest + ".part"));
                await Task.CompletedTask;
            });
        }

        [Test]
        public void EnableResumeClearedDuringDownload_InterruptedPartialIsKept()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "resume.bin");
                var options = new DownloadOptions { EnableResume = true };
                options.Progress = new CallbackProgress(_ =>
                {
                    options.EnableResume = false;
                    throw new InvalidOperationException("interrupted by the callback");
                });
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                var transport = new MockTransport(HttpStatusCode.OK, headers, new byte[] { 1, 2, 3 });

                AssertAsync.ThrowsAsync<InvalidOperationException>(
                    () => CreateDownloader(transport).DownloadFileAsync(Url, dest, options));

                Assert.IsTrue(File.Exists(dest + ".part"), "resume was enabled at entry: the partial stays");
                Assert.IsTrue(File.Exists(dest + ".part.validator"), "and keeps its validator");
                Assert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(dest + ".part"));
                Assert.IsFalse(File.Exists(dest));
                await Task.CompletedTask;
            });
        }

        [Test]
        public void ProgressReplacedDuringDownload_ReportsGoToTheEntryProgress()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "progress.bin");
                var replacement = new RecordingProgress<DownloadProgress>();
                var options = new DownloadOptions { EnableResume = false };
                var original = new RecordingProgress<DownloadProgress>();
                options.Progress = new CallbackProgress(p =>
                {
                    original.Report(p);
                    options.Progress = replacement;
                });
                // Larger than the 32 KiB transfer buffer, so the body is written in several reads.
                var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[100 * 1024]);

                await CreateDownloader(transport).DownloadFileAsync(Url, dest, options);

                var reports = original.Snapshot();
                Assert.Greater(reports.Count, 1, "the body must take several reads for this test to mean anything");
                Assert.AreEqual(100L * 1024, reports[reports.Count - 1].BytesDownloaded);
                Assert.AreEqual(0, replacement.Snapshot().Count);
            });
        }

        [TestCase("+10")]
        [TestCase(" 10")]
        [TestCase("10 ")]
        public void ContentLengthWithSignOrWhitespace_IsTreatedAsAbsent(string contentLength)
        {
            AssertAsync.Run(async () =>
            {
                var progress = await DownloadWithContentLength(contentLength);
                Assert.AreEqual(
                    0L, progress.Snapshot()[0].TotalBytes, "Content-Length is 1*DIGIT (RFC 9110 section 8.6)");
                Assert.AreEqual(10L, progress.Last.TotalBytes, "the final report has the size of the file (#1023)");
                Assert.AreEqual(10L, progress.Last.BytesDownloaded);
            });
        }

        [Test]
        public void ContentLengthDigits_SetTotalBytes()
        {
            AssertAsync.Run(async () =>
            {
                var progress = await DownloadWithContentLength("10");
                Assert.AreEqual(10L, progress.Last.TotalBytes);
                Assert.AreEqual(100f, progress.Last.Percentage);
            });
        }

        private async Task<RecordingProgress<DownloadProgress>> DownloadWithContentLength(string contentLength)
        {
            var dest = Path.Combine(_tempDir, "cl-" + Guid.NewGuid().ToString("N") + ".bin");
            var headers = new HttpHeaders();
            headers.Set("Content-Length", contentLength);
            var transport = new MockTransport(HttpStatusCode.OK, headers, new byte[10]);
            var progress = new RecordingProgress<DownloadProgress>();

            var result = await CreateDownloader(transport).DownloadFileAsync(
                Url, dest, new DownloadOptions { EnableResume = false, Progress = progress });

            Assert.AreEqual(10L, result.FileSize);
            Assert.IsNotNull(progress.Last);
            return progress;
        }

        private static FileDownloader CreateDownloader(IHttpTransport transport)
        {
            return new FileDownloader(new UHttpClient(new UHttpClientOptions { Transport = transport }));
        }

        private sealed class CallbackProgress : IProgress<DownloadProgress>
        {
            private readonly Action<DownloadProgress> _onReport;

            internal CallbackProgress(Action<DownloadProgress> onReport)
            {
                _onReport = onReport;
            }

            public void Report(DownloadProgress value) => _onReport(value);
        }
    }
}
