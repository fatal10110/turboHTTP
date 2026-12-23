using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// Report cadence of <see cref="FileDownloader"/> (#1023): at most one report per 100 ms while the body
    /// streams, and one final report that only a successful download makes.
    /// </summary>
    public class FileDownloaderProgressTests
    {
        private const string Url = "https://test.com/file.bin";
        private const int IntervalMs = 100;

        private string _tempDir;
        private string _dest;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_progress_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _dest = Path.Combine(_tempDir, "file.bin");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        // The clock advances by msPerWrite on each written chunk. 999 of the 1000 writes can report (the last one
        // reaches the announced size and is left to the final report), the first of them at once.
        [TestCase(0, 1 + 1)]
        [TestCase(10, 100 + 1)]
        [TestCase(99, 500 + 1)]
        [TestCase(100, 999 + 1)]
        public void ManyChunkBody_ReportsAreThrottled_PlusOneFinalReport(int msPerWrite, int expectedReports)
        {
            AssertAsync.Run(async () =>
            {
                const int chunks = 1000;
                var progress = new RecordingProgress<DownloadProgress>();
                var downloader = CreateDownloader(chunks, chunkSize: 3, announceLength: true, msPerWrite);

                await downloader.DownloadFileAsync(Url, _dest, new DownloadOptions { Progress = progress });

                var reports = progress.Snapshot();
                Assert.AreEqual(expectedReports, reports.Count);
                Assert.AreEqual(3L, reports[0].BytesDownloaded, "the first write is reported at once");
                for (int i = 1; i < reports.Count; i++)
                    Assert.Greater(reports[i].BytesDownloaded, reports[i - 1].BytesDownloaded, "reports are ordered");
                Assert.AreEqual(3L * chunks, progress.Last.BytesDownloaded);
                Assert.AreEqual(3L * chunks, progress.Last.TotalBytes);
                Assert.AreEqual(1, reports.Count(LooksComplete), "only the final report is complete");
                Assert.AreEqual(reports.Count, new HashSet<DownloadProgress>(reports).Count, "each report is a new object");
            });
        }

        [Test]
        public void UnknownLength_TotalIsSetOnlyInTheFinalReport()
        {
            AssertAsync.Run(async () =>
            {
                var progress = new RecordingProgress<DownloadProgress>();
                var downloader = CreateDownloader(chunks: 4, chunkSize: 5, announceLength: false, IntervalMs);

                await downloader.DownloadFileAsync(Url, _dest, new DownloadOptions { Progress = progress });

                var reports = progress.Snapshot();
                Assert.AreEqual(new long[] { 5, 10, 15, 20, 20 }, reports.Select(r => r.BytesDownloaded).ToArray());
                Assert.AreEqual(new long[] { 0, 0, 0, 0, 20 }, reports.Select(r => r.TotalBytes).ToArray());
            });
        }

        [Test]
        public void EmptyBody_MakesOneFinalReport()
        {
            AssertAsync.Run(async () =>
            {
                var progress = new RecordingProgress<DownloadProgress>();
                var downloader = CreateDownloader(chunks: 0, chunkSize: 0, announceLength: true, IntervalMs);

                await downloader.DownloadFileAsync(Url, _dest, new DownloadOptions { Progress = progress });

                Assert.AreEqual(1, progress.Snapshot().Count);
                Assert.AreEqual(0L, progress.Last.BytesDownloaded);
                Assert.AreEqual(0L, progress.Last.TotalBytes);
            });
        }

        [Test]
        public void ResumedDownload_FinalReportCountsThePartial_ButItsSpeedDoesNot()
        {
            AssertAsync.Run(async () =>
            {
                File.WriteAllBytes(_dest + FileDownloader.PartFileSuffix, new byte[6]);
                File.WriteAllText(
                    _dest + FileDownloader.ValidatorFileSuffix,
                    FileDownloader.CreateValidatorRecord("\"v1\"", Url));
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                headers.Set("Content-Length", "4");
                headers.Set("Content-Range", "bytes 6-9/10");
                var progress = new RecordingProgress<DownloadProgress>();
                var downloader = CreateDownloader(
                    new MockTransport(HttpStatusCode.PartialContent, headers, new byte[4]), IntervalMs);

                var result = await downloader.DownloadFileAsync(Url, _dest, new DownloadOptions { Progress = progress });

                Assert.IsTrue(result.WasResumed);
                Assert.AreEqual(1, progress.Snapshot().Count, "one write, which reached the announced size");
                Assert.AreEqual(10L, progress.Last.BytesDownloaded);
                Assert.AreEqual(10L, progress.Last.TotalBytes);
                Assert.AreEqual(result.ElapsedTime, progress.Last.Elapsed);
                Assert.AreEqual(4 / result.ElapsedTime.TotalSeconds, progress.Last.SpeedBytesPerSecond, 1e-6);
            });
        }

        [Test]
        public void ChecksumMismatch_MakesNoCompleteReport()
        {
            var options = new DownloadOptions { ExpectedSha256 = new string('0', 64) };

            AssertFailsWithoutCompleteReport<ChecksumMismatchException>(options, operations: null);
        }

        [Test]
        public void FlushFailure_MakesNoCompleteReport()
        {
            AssertFailsWithoutCompleteReport<IOException>(
                new DownloadOptions { FlushToDisk = true }, new FailingPartFileOperations(failFlush: true));
        }

        [Test]
        public void CommitFailure_MakesNoCompleteReport()
        {
            AssertFailsWithoutCompleteReport<IOException>(
                new DownloadOptions(), new FailingPartFileOperations(failFlush: false));
        }

        [Test]
        public void CancelledDownload_MakesNoCompleteReport()
        {
            AssertAsync.Run(async () =>
            {
                using (var cts = new CancellationTokenSource())
                {
                    var reports = new List<DownloadProgress>();
                    var downloader = CreateDownloader(chunks: 4, chunkSize: 5, announceLength: true, IntervalMs);
                    var progress = new CallbackProgress(p =>
                    {
                        reports.Add(p);
                        if (reports.Count == 3)
                            cts.Cancel(); // 15 of 20 bytes are written
                    });

                    AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => downloader.DownloadFileAsync(
                        Url, _dest, new DownloadOptions { Progress = progress }, cts.Token));

                    Assert.AreEqual(new long[] { 5, 10, 15 }, reports.Select(r => r.BytesDownloaded).ToArray());
                    Assert.IsFalse(reports.Any(LooksComplete));
                }

                await Task.CompletedTask;
            });
        }

        [Test]
        public void FinalReport_ComesAfterTheCommit_AndItsExceptionLeavesTheFile()
        {
            AssertAsync.Run(async () =>
            {
                bool committed = false;
                var downloader = CreateDownloader(chunks: 1, chunkSize: 5, announceLength: true, IntervalMs);
                var progress = new CallbackProgress(_ =>
                {
                    committed = File.Exists(_dest);
                    throw new InvalidOperationException("handler failed");
                });

                AssertAsync.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadFileAsync(
                    Url, _dest, new DownloadOptions { Progress = progress }));

                Assert.IsTrue(committed, "the file is at its destination when completion is reported");
                Assert.AreEqual(5, new FileInfo(_dest).Length);
                Assert.IsFalse(File.Exists(_dest + FileDownloader.PartFileSuffix));
                await Task.CompletedTask;
            });
        }

        // ---- helpers ----

        private void AssertFailsWithoutCompleteReport<TException>(
            DownloadOptions options,
            FileDownloader.IPartFileOperations operations)
            where TException : Exception
        {
            AssertAsync.Run(async () =>
            {
                var progress = new RecordingProgress<DownloadProgress>();
                options.Progress = progress;
                // Every write is an interval apart, so throttling hides nothing.
                var downloader = CreateDownloader(chunks: 4, chunkSize: 5, announceLength: true, IntervalMs);
                if (operations != null)
                    downloader.PartFileOperations = operations;

                AssertAsync.ThrowsAsync<TException>(() => downloader.DownloadFileAsync(Url, _dest, options));

                var reports = progress.Snapshot();
                Assert.AreEqual(new long[] { 5, 10, 15 }, reports.Select(r => r.BytesDownloaded).ToArray());
                Assert.IsFalse(reports.Any(LooksComplete));
                await Task.CompletedTask;
            });
        }

        private static bool LooksComplete(DownloadProgress report)
        {
            return report.TotalBytes > 0 && report.BytesDownloaded >= report.TotalBytes;
        }

        private static FileDownloader CreateDownloader(int chunks, int chunkSize, bool announceLength, int msPerWrite)
        {
            var transport = new ChunkedTransport(chunks, chunkSize, announceLength);
            return CreateDownloader(transport, msPerWrite);
        }

        /// <summary>The downloader reads its clock once per written chunk, so each reading is one write later.</summary>
        private static FileDownloader CreateDownloader(IHttpTransport transport, int msPerWrite)
        {
            long now = 0;
            long step = Stopwatch.Frequency / 1000 * msPerWrite;
            return new FileDownloader(new UHttpClient(new UHttpClientOptions { Transport = transport }))
            {
                MonotonicTimestampProvider = () => now += step
            };
        }

        private sealed class CallbackProgress : IProgress<DownloadProgress>
        {
            private readonly Action<DownloadProgress> _callback;

            internal CallbackProgress(Action<DownloadProgress> callback)
            {
                _callback = callback;
            }

            public void Report(DownloadProgress value)
            {
                _callback(value);
            }
        }

        private sealed class FailingPartFileOperations : FileDownloader.IPartFileOperations
        {
            private readonly bool _failFlush;

            internal FailingPartFileOperations(bool failFlush)
            {
                _failFlush = failFlush;
            }

            public void FlushToDisk(FileStream partFile)
            {
                if (_failFlush)
                    throw new IOException("flush failed");
            }

            public void Commit(string partPath, string destinationPath)
            {
                throw new IOException("commit failed");
            }
        }

        /// <summary>A 200 whose body arrives as separate reads of chunkSize bytes.</summary>
        private sealed class ChunkedTransport : IHttpTransport
        {
            private readonly int _chunks;
            private readonly int _chunkSize;
            private readonly bool _announceLength;

            internal ChunkedTransport(int chunks, int chunkSize, bool announceLength)
            {
                _chunks = chunks;
                _chunkSize = chunkSize;
                _announceLength = announceLength;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                var headers = new HttpHeaders();
                if (_announceLength)
                    headers.Set("Content-Length", (_chunks * _chunkSize).ToString());
                var body = new MockResponseBodySource(
                    Enumerable.Range(0, _chunks).Select(_ => (ReadOnlyMemory<byte>)new byte[_chunkSize]),
                    exposeBufferedData: false);

                handler.OnRequestStart(request, context);
                return handler.OnResponseStartAsync((int)HttpStatusCode.OK, headers, body, context).AsTask();
            }

            public ValueTask<UHttpResponse> SendAsync(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
            }
        }
    }
}
