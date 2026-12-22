using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// A link planted below <see cref="FileDownloader.BasePath"/> after the first check (while the
    /// request runs) is not written through (#1497). The transport handler plants it: it runs after
    /// the check and before the partial is opened. Each test first probes that links can be created,
    /// because a skip raised inside the handler reaches the test as a failed request (#1643).
    /// </summary>
    public class FileDownloaderLinkRaceTests
    {
        private const string Url = "https://test.com/file.bin";
        private static readonly byte[] Victim = Encoding.ASCII.GetBytes("outside-data");

        private string _tempDir;
        private string _basePath;
        private string _outside;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_linkrace_" + Guid.NewGuid().ToString("N"));
            _basePath = Path.Combine(_tempDir, "base");
            _outside = Path.Combine(_tempDir, "outside");
            Directory.CreateDirectory(_basePath);
            Directory.CreateDirectory(_outside);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        [Test]
        public void NewPartial_LinkPlantedAfterTheCheck_IsReplacedNotWrittenThrough()
        {
            FileDownloaderResumeBindingTests.ProbeSymlinkOrIgnore(_tempDir);
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_basePath, "a.bin");
                var victim = Path.Combine(_outside, "victim.bin");
                File.WriteAllBytes(victim, Victim);
                var body = new byte[] { 1, 2, 3 };

                var downloader = CreateDownloader(() =>
                    FileDownloaderResumeBindingTests.CreateSymlinkOrIgnore(victim, dest + FileDownloader.PartFileSuffix),
                    HttpStatusCode.OK,
                    new HttpHeaders(),
                    body);

                var result = await downloader.DownloadFileAsync(Url, dest);

                Assert.AreEqual(Victim, File.ReadAllBytes(victim), "the link target is not truncated or written");
                Assert.AreEqual(body, File.ReadAllBytes(result.FilePath));
                Assert.IsFalse(IsLink(dest), "the destination is a regular file, not the planted link");
            });
        }

        [Test]
        public void NewSidecar_DanglingLinkPlantedAfterTheCheck_CreatesNothingOutside()
        {
            FileDownloaderResumeBindingTests.ProbeSymlinkOrIgnore(_tempDir);
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_basePath, "b.bin");
                var target = Path.Combine(_outside, "created-through-link.txt");
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");

                var downloader = CreateDownloader(() =>
                    FileDownloaderResumeBindingTests.CreateSymlinkOrIgnore(target, dest + FileDownloader.ValidatorFileSuffix),
                    HttpStatusCode.OK,
                    headers,
                    new byte[] { 4, 5 });

                await downloader.DownloadFileAsync(Url, dest);

                Assert.IsFalse(File.Exists(target), "the sidecar write did not follow the dangling link");
                Assert.AreEqual(new byte[] { 4, 5 }, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void ResumedPartial_SwappedForALinkAfterTheCheck_IsRefusedWithNothingAppended()
        {
            FileDownloaderResumeBindingTests.ProbeSymlinkOrIgnore(_tempDir);
            var dest = Path.Combine(_basePath, "c.bin");
            var part = dest + FileDownloader.PartFileSuffix;
            var victim = Path.Combine(_outside, "victim.bin");
            File.WriteAllBytes(victim, Victim);
            File.WriteAllBytes(part, new byte[] { 1, 2, 3, 4, 5 });
            File.WriteAllText(dest + FileDownloader.ValidatorFileSuffix, FileDownloader.CreateValidatorRecord("\"v1\"", Url));

            var headers = new HttpHeaders();
            headers.Set("ETag", "\"v1\"");
            headers.Set("Content-Range", "bytes 5-9/10");
            headers.Set("Content-Length", "5");
            var downloader = CreateDownloader(() =>
                {
                    File.Delete(part);
                    FileDownloaderResumeBindingTests.CreateSymlinkOrIgnore(victim, part);
                },
                HttpStatusCode.PartialContent,
                headers,
                new byte[] { 6, 7, 8, 9, 10 });

            AssertAsync.ThrowsAsync<ArgumentException>(() => downloader.DownloadFileAsync(Url, dest));

            Assert.AreEqual(Victim, File.ReadAllBytes(victim), "nothing was appended through the link");
            Assert.IsFalse(File.Exists(dest));
        }

        [Test]
        public void ResumedPartial_ReplacedByADanglingLinkAfterTheCheck_CreatesNothingOutside()
        {
            FileDownloaderResumeBindingTests.ProbeSymlinkOrIgnore(_tempDir);
            var dest = Path.Combine(_basePath, "e.bin");
            var part = dest + FileDownloader.PartFileSuffix;
            var target = Path.Combine(_outside, "created.bin");
            File.WriteAllBytes(part, new byte[] { 1, 2, 3, 4, 5 });
            File.WriteAllText(dest + FileDownloader.ValidatorFileSuffix, FileDownloader.CreateValidatorRecord("\"v1\"", Url));

            var headers = new HttpHeaders();
            headers.Set("ETag", "\"v1\"");
            headers.Set("Content-Range", "bytes 5-9/10");
            headers.Set("Content-Length", "5");
            var downloader = CreateDownloader(() =>
                {
                    File.Delete(part);
                    FileDownloaderResumeBindingTests.CreateSymlinkOrIgnore(target, part);
                },
                HttpStatusCode.PartialContent,
                headers,
                new byte[] { 6, 7, 8, 9, 10 });

            // The open of the resumed partial never creates: the dangling link fails it.
            AssertAsync.ThrowsAsync<FileNotFoundException>(() => downloader.DownloadFileAsync(Url, dest));

            Assert.IsFalse(File.Exists(target), "the link target outside BasePath was not created");
            Assert.IsFalse(File.Exists(dest));
        }

        [Test]
        public void Directory_LinkedOutsideAfterTheCheck_IsRefusedWithNoBodyWrittenOutside()
        {
            FileDownloaderResumeBindingTests.ProbeSymlinkOrIgnore(_tempDir);
            var dest = Path.Combine(_basePath, "skins", "d.bin");
            var downloader = CreateDownloader(() =>
                    FileDownloaderResumeBindingTests.CreateSymlinkOrIgnore(_outside, Path.Combine(_basePath, "skins")),
                HttpStatusCode.OK,
                new HttpHeaders(),
                new byte[] { 7, 7, 7 });

            AssertAsync.ThrowsAsync<ArgumentException>(() => downloader.DownloadFileAsync(Url, dest));

            Assert.IsFalse(File.Exists(Path.Combine(_outside, "d.bin")), "nothing was committed outside BasePath");
            foreach (var file in Directory.GetFiles(_outside))
                Assert.AreEqual(0, new FileInfo(file).Length, "no body byte was written outside BasePath: " + file);
        }

        private FileDownloader CreateDownloader(
            Action plantLink,
            HttpStatusCode status,
            HttpHeaders headers,
            byte[] body)
        {
            var transport = new MockTransport((req, ctx, ct) =>
            {
                // Runs after the first BasePath check and before the partial is opened.
                plantLink();
                return Task.FromResult(new UHttpResponse(status, headers, body, ctx.Elapsed, req));
            });
            var client = new UHttpClient(new UHttpClientOptions { Transport = transport });
            return new FileDownloader(client) { BasePath = _basePath };
        }

        private static bool IsLink(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
    }
}
