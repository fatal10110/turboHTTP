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
    /// <see cref="DownloadOptions.MaxBytes"/> bounds the bytes written to disk (#1022): an announced
    /// size above the limit is refused before writing, a body that grows past it is stopped before the
    /// excess is written, and the partial and its validator are deleted even with resume enabled.
    /// </summary>
    public class FileDownloaderLimitTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_limit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        [Test]
        public void MaxBytes_DefaultsToUnlimited_AndRejectsNegative()
        {
            var options = new DownloadOptions();
            Assert.AreEqual(0L, options.MaxBytes);
            Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxBytes = -1);
            options.MaxBytes = 5;
            Assert.AreEqual(5L, options.MaxBytes);
        }

        // The body (10 bytes) fits the limit, so only the up-front Content-Length check can fail it:
        // nothing is streamed. long.MaxValue also proves the check cannot overflow.
        [TestCase("1000000000000")]
        [TestCase("9223372036854775807")]
        public void ContentLengthAboveLimit_RejectedBeforeWriting_AndStalePartialDeleted(string contentLength)
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "huge-cl.bin");
                var complete = new byte[] { 9, 8, 7 };
                File.WriteAllBytes(dest, complete);
                WritePartial(dest, new byte[] { 1, 2, 3 }, "\"v1\"");

                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v2\"");
                headers.Set("Content-Length", contentLength);
                var transport = new MockTransport(HttpStatusCode.OK, headers, new byte[10]);
                var progress = new RecordingProgress();

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() => CreateDownloader(transport).DownloadFileAsync(
                    "https://test.com/file.bin",
                    dest,
                    new DownloadOptions { EnableResume = true, MaxBytes = 1024, Progress = progress }));

                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type, ex.ToString());
                StringAssert.Contains("MaxBytes", ex.HttpError.Message);
                Assert.AreEqual(0, progress.Count, "no byte may be written");
                Assert.IsFalse(File.Exists(dest + ".part"));
                Assert.IsFalse(File.Exists(dest + ".part.validator"));
                Assert.AreEqual(complete, File.ReadAllBytes(dest), "the complete file is untouched");
                await Task.CompletedTask;
            });
        }

        // The 206 body is empty, so the stream never crosses the limit: only the up-front
        // Content-Range complete-length check (RFC 9110 section 14.4) can produce a size error.
        // Without it the download fails with an HttpError (body shorter than Content-Range).
        [Test]
        public void ContentRangeCompleteLengthAboveLimit_RejectedOnResume_AndPartialDeleted()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "huge-range.bin");
                WritePartial(dest, new byte[] { 1, 2, 3, 4, 5 }, "\"v1\"");

                string range = null;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    range = req.Headers.Get("Range");
                    var headers = new HttpHeaders();
                    headers.Set("ETag", "\"v1\"");
                    headers.Set("Content-Range", "bytes 5-9999/10000");
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.PartialContent, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() => CreateDownloader(transport).DownloadFileAsync(
                    "https://test.com/file.bin",
                    dest,
                    new DownloadOptions { EnableResume = true, MaxBytes = 1000 }));

                Assert.AreEqual("bytes=5-", range);
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type, ex.ToString());
                Assert.IsFalse(File.Exists(dest + ".part"));
                Assert.IsFalse(File.Exists(dest + ".part.validator"));
                Assert.IsFalse(File.Exists(dest));
                await Task.CompletedTask;
            });
        }

        // No Content-Length (an unbounded body): the first 32 KiB chunk is written, the next one would
        // cross 40 KiB and is refused before it reaches the disk.
        [Test]
        public void UnknownLengthBodyCrossingLimit_FailsAndDeletesPartialAndValidator_WithResume()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "endless.bin");
                const long limit = 40 * 1024;
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                var transport = new MockTransport(HttpStatusCode.OK, headers, new byte[100 * 1024]);
                var progress = new RecordingProgress();

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() => CreateDownloader(transport).DownloadFileAsync(
                    "https://test.com/file.bin",
                    dest,
                    new DownloadOptions { EnableResume = true, MaxBytes = limit, Progress = progress }));

                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type, ex.ToString());
                Assert.Greater(progress.Count, 0, "bytes below the limit are streamed to disk");
                Assert.LessOrEqual(progress.MaxBytesDownloaded, limit, "the file never exceeds the limit");
                Assert.IsFalse(File.Exists(dest + ".part"));
                Assert.IsFalse(File.Exists(dest + ".part.validator"));
                Assert.IsFalse(File.Exists(dest));
                await Task.CompletedTask;
            });
        }

        [Test]
        public void BodyLongerThanItsContentLength_CrossingLimit_FailsAndDeletesPartial()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "lying-cl.bin");
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                headers.Set("Content-Length", "10");
                var transport = new MockTransport(HttpStatusCode.OK, headers, new byte[100]);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() => CreateDownloader(transport).DownloadFileAsync(
                    "https://test.com/file.bin",
                    dest,
                    new DownloadOptions { EnableResume = true, MaxBytes = 50 }));

                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type, ex.ToString());
                Assert.IsFalse(File.Exists(dest + ".part"));
                Assert.IsFalse(File.Exists(dest + ".part.validator"));
                Assert.IsFalse(File.Exists(dest));
                await Task.CompletedTask;
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BodyOfExactlyMaxBytes_Succeeds(bool withContentLength)
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "exact.bin");
                var body = new byte[64];
                for (int i = 0; i < body.Length; i++)
                    body[i] = (byte)i;
                var headers = new HttpHeaders();
                if (withContentLength)
                    headers.Set("Content-Length", "64");
                var transport = new MockTransport(HttpStatusCode.OK, headers, body);

                var result = await CreateDownloader(transport).DownloadFileAsync(
                    "https://test.com/file.bin", dest, new DownloadOptions { MaxBytes = 64 });

                Assert.AreEqual(64L, result.FileSize);
                Assert.AreEqual(body, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void ResumeEndingExactlyAtMaxBytes_Succeeds()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "resume-exact.bin");
                WritePartial(dest, new byte[] { 1, 2, 3, 4, 5 }, "\"v1\"");
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var headers = new HttpHeaders();
                    headers.Set("ETag", "\"v1\"");
                    headers.Set("Content-Range", "bytes 5-9/10");
                    headers.Set("Content-Length", "5");
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.PartialContent, headers, new byte[] { 6, 7, 8, 9, 10 }, ctx.Elapsed, req));
                });

                var result = await CreateDownloader(transport).DownloadFileAsync(
                    "https://test.com/file.bin", dest, new DownloadOptions { EnableResume = true, MaxBytes = 10 });

                Assert.IsTrue(result.WasResumed);
                Assert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void DefaultOptions_DoNotLimitSize()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "unlimited.bin");
                var transport = new MockTransport(HttpStatusCode.OK, body: new byte[100 * 1024]);

                var result = await CreateDownloader(transport).DownloadFileAsync(
                    "https://test.com/file.bin", dest, new DownloadOptions());

                Assert.AreEqual(100L * 1024, result.FileSize);
            });
        }

        private static FileDownloader CreateDownloader(IHttpTransport transport)
        {
            return new FileDownloader(new UHttpClient(new UHttpClientOptions { Transport = transport }));
        }

        private static void WritePartial(
            string destination,
            byte[] partial,
            string validator,
            string url = "https://test.com/file.bin")
        {
            File.WriteAllBytes(destination + ".part", partial);
            File.WriteAllText(
                destination + ".part.validator",
                FileDownloader.CreateValidatorRecord(validator, url));
        }

        /// <summary>Records progress synchronously (Progress&lt;T&gt; would post to a context).</summary>
        private sealed class RecordingProgress : IProgress<DownloadProgress>
        {
            internal int Count { get; private set; }
            internal long MaxBytesDownloaded { get; private set; }

            public void Report(DownloadProgress value)
            {
                Count++;
                if (value.BytesDownloaded > MaxBytesDownloaded)
                    MaxBytesDownloaded = value.BytesDownloaded;
            }
        }
    }
}
