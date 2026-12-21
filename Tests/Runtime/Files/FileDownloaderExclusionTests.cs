using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// Two downloads in one process never share a destination, partial or sidecar (#1025).
    /// </summary>
    public class FileDownloaderExclusionTests
    {
        private const string Url = "https://test.com/file.bin";
        private static readonly byte[] Body = { 10, 20, 30, 40, 50, 60 };

        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_exclusion_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        [Test]
        public void SecondDownloadToTheSameDestination_FailsFastAndTheFirstCompletesIntact()
        {
            var dest = Path.Combine(_tempDir, "shared.bin");
            RunWithBlockedFirstDownload(dest, dest);
        }

        [Test]
        public void SecondDownloadToTheFirstsPartialPath_FailsFast()
        {
            var dest = Path.Combine(_tempDir, "shared.bin");
            RunWithBlockedFirstDownload(dest, dest + FileDownloader.PartFileSuffix);
        }

        [Test]
        public void SecondDownloadWhosePartialIsTheFirstsDestination_FailsFast()
        {
            var dest = Path.Combine(_tempDir, "shared.bin");
            RunWithBlockedFirstDownload(dest + FileDownloader.PartFileSuffix, dest);
        }

        [Test]
        public void DownloadAfterAFailedDownloadToTheSamePath_IsNotRefused()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "retry.bin");
                var failing = CreateDownloader(new MockTransport(HttpStatusCode.InternalServerError));
                UHttpException failure = null;
                try
                {
                    await failing.DownloadFileAsync(Url, dest);
                }
                catch (UHttpException ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(failure, "a 500 fails the download");

                var result = await CreateDownloader(new MockTransport(HttpStatusCode.OK, new HttpHeaders(), Body))
                    .DownloadFileAsync(Url, dest);
                Assert.AreEqual(Body, File.ReadAllBytes(result.FilePath));
            });
        }

        [Test]
        public void ConcurrentDownloadsToDifferentDestinations_BothComplete()
        {
            AssertAsync.Run(async () =>
            {
                var gate = new Gate();
                var downloader = CreateDownloader(gate.CreateTransport(Body));
                var first = downloader.DownloadFileAsync(Url, Path.Combine(_tempDir, "a.bin"));
                await gate.Started.Task.ConfigureAwait(false);

                var second = CreateDownloader(new MockTransport(HttpStatusCode.OK, new HttpHeaders(), Body))
                    .DownloadFileAsync(Url, Path.Combine(_tempDir, "b.bin"));
                var secondResult = await second.ConfigureAwait(false);
                gate.Release.TrySetResult(true);
                var firstResult = await first.ConfigureAwait(false);

                Assert.AreEqual(Body, File.ReadAllBytes(firstResult.FilePath));
                Assert.AreEqual(Body, File.ReadAllBytes(secondResult.FilePath));
            });
        }

        /// <summary>
        /// Holds a first download inside its request, starts a second one for
        /// <paramref name="secondDestination"/>, and checks the second fails at once with
        /// <see cref="IOException"/>, sends nothing, and leaves the first to complete intact.
        /// </summary>
        private void RunWithBlockedFirstDownload(string firstDestination, string secondDestination)
        {
            AssertAsync.Run(async () =>
            {
                var gate = new Gate();
                var secondTransport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[] { 1 });
                Task<DownloadResult> first = null;
                try
                {
                    first = CreateDownloader(gate.CreateTransport(Body)).DownloadFileAsync(
                        Url,
                        firstDestination,
                        new DownloadOptions { EnableResume = false });
                    await gate.Started.Task.ConfigureAwait(false);

                    // A different downloader and client: the exclusion is per process.
                    var second = CreateDownloader(secondTransport).DownloadFileAsync(Url, secondDestination);
                    Assert.IsTrue(second.IsCompleted, "the second call fails before its first await");

                    IOException caught = null;
                    try
                    {
                        await second.ConfigureAwait(false);
                    }
                    catch (IOException ex)
                    {
                        caught = ex;
                    }

                    Assert.IsNotNull(caught, "the second call throws IOException");
                    StringAssert.Contains("in progress", caught.Message);
                    Assert.AreEqual(0, secondTransport.RequestCount, "the second call sends nothing");
                }
                finally
                {
                    gate.Release.TrySetResult(true);
                }

                var result = await first.ConfigureAwait(false);
                Assert.AreEqual(Body, File.ReadAllBytes(result.FilePath), "the first download is intact");
                Assert.IsFalse(File.Exists(firstDestination + FileDownloader.PartFileSuffix));
                Assert.IsFalse(File.Exists(firstDestination + FileDownloader.ValidatorFileSuffix));

                // The slot is released once the first call returns.
                var again = await CreateDownloader(new MockTransport(HttpStatusCode.OK, new HttpHeaders(), Body))
                    .DownloadFileAsync(Url, secondDestination)
                    .ConfigureAwait(false);
                Assert.AreEqual(Body, File.ReadAllBytes(again.FilePath));
            });
        }

        private static FileDownloader CreateDownloader(IHttpTransport transport)
        {
            return new FileDownloader(new UHttpClient(new UHttpClientOptions { Transport = transport }));
        }

        /// <summary>A transport whose response waits until the test releases it.</summary>
        private sealed class Gate
        {
            internal readonly TaskCompletionSource<bool> Started =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal readonly TaskCompletionSource<bool> Release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal MockTransport CreateTransport(byte[] body)
            {
                return new MockTransport((req, ctx, ct) => RespondAsync(req, ctx, ct, body));
            }

            private async Task<UHttpResponse> RespondAsync(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken,
                byte[] body)
            {
                Started.TrySetResult(true);
                await Release.Task.ConfigureAwait(false);
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                return new UHttpResponse(HttpStatusCode.OK, headers, body, context.Elapsed, request);
            }
        }
    }
}
