using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// A <c>.part</c> path over the path limit of a Windows runtime fails with a clear error before
    /// the request, and a runtime that opens longer paths still downloads (#1497).
    /// </summary>
    public class FileDownloaderPathLimitTests
    {
        private const string Url = "https://test.com/file.bin";
        private const int LimitLength = 259;
        private static readonly byte[] Body = { 1, 2, 3, 4, 5 };

        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_pathlimit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        // 255 to 259: the destination itself fits and only its .part path does not. 262: neither fits.
        [Test]
        public void LimitedRuntime_PartPathOverTheLimit_FailsBeforeTheRequestAndNamesTheLimit(
            [Values(255, 259, 262)] int destinationLength,
            [Values(true, false)] bool directoryExists)
        {
            AssertAsync.Run(async () =>
            {
                var dir = directoryExists ? _tempDir : Path.Combine(_tempDir, "new", "sub");
                var transport = CreateTransport();
                var downloader = CreateDownloader(transport, LimitedRuntime);

                var error = await DownloadExpectingPathTooLong(downloader, PathOfLength(dir, destinationLength));

                StringAssert.Contains((destinationLength + 5) + " characters", error.Message);
                StringAssert.Contains(LimitLength + "-character", error.Message);
                Assert.AreEqual(0, transport.RequestCount, "nothing is sent");
                CollectionAssert.IsEmpty(Directory.GetFileSystemEntries(_tempDir), "nothing is created");
            });
        }

        [Test]
        public void RuntimeReportingPathTooLong_FailsBeforeTheRequest()
        {
            AssertAsync.Run(async () =>
            {
                var transport = CreateTransport();
                var downloader = CreateDownloader(
                    transport,
                    path => path.Length > LimitLength
                        ? throw new PathTooLongException()
                        : File.GetAttributes(path));

                await DownloadExpectingPathTooLong(downloader, PathOfLength(_tempDir, 255));

                Assert.AreEqual(0, transport.RequestCount, "nothing is sent");
            });
        }

        [Test]
        public void LimitedRuntime_OnlyTheSidecarOverTheLimit_DownloadCompletes()
        {
            AssertAsync.Run(async () =>
            {
                // ".part" ends exactly at the limit; ".part.validator" is 10 characters over it.
                var dest = PathOfLength(_tempDir, LimitLength - 5);
                var downloader = CreateDownloader(CreateTransport(), LimitedRuntime);

                await downloader.DownloadFileAsync(Url, dest, new DownloadOptions { EnableResume = true });

                Assert.AreEqual(Body, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void ActualRuntime_LongPartPath_CompletesOrFailsBeforeTheRequest(
            [Values(255, 262)] int destinationLength,
            [Values(true, false)] bool directoryExists,
            [Values(true, false)] bool forceProbe)
        {
            AssertAsync.Run(async () =>
            {
                var dir = directoryExists ? _tempDir : Path.Combine(_tempDir, "new", "sub");
                var dest = PathOfLength(dir, destinationLength);
                var transport = CreateTransport();
                var downloader = CreateDownloader(transport);
                if (forceProbe)
                    downloader.LongPathAttributesReader = File.GetAttributes;

                try
                {
                    await downloader.DownloadFileAsync(Url, dest);
                }
                catch (PathTooLongException) when (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // Windows Mono and IL2CPP; CoreCLR opens the path and completes.
                    Assert.AreEqual(0, transport.RequestCount, "nothing is sent");
                    return;
                }

                Assert.AreEqual(1, transport.RequestCount);
                Assert.AreEqual(Body, File.ReadAllBytes(dest));
                Assert.IsFalse(File.Exists(dest + ".part"));
            });
        }

        [Test]
        public void LimitedRuntime_DestinationOutsideBasePath_IsStillRejectedAsAnEscape()
        {
            AssertAsync.Run(async () =>
            {
                var transport = CreateTransport();
                var downloader = CreateDownloader(transport, LimitedRuntime);
                downloader.BasePath = Path.Combine(_tempDir, "base");

                ArgumentException caught = null;
                try
                {
                    await downloader.DownloadFileAsync(Url, PathOfLength(_tempDir, 255));
                }
                catch (ArgumentException ex)
                {
                    caught = ex;
                }

                Assert.IsNotNull(caught);
                Assert.AreEqual(0, transport.RequestCount);
            });
        }

        [Test]
        public void CanOpenLongPath_OnlyTheRootExists_ProbesALongPathDirectlyBelowIt()
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_tempDir));
            var path = PathOfLength(Path.Combine(root, "missing", "sub"), 280);
            string probed = null;
            Exception probeError = null;
            FileAttributes Read(string candidate)
            {
                if (candidate == root)
                    return FileAttributes.Directory;
                if (candidate.Length <= LimitLength)
                    throw new DirectoryNotFoundException();
                probed = candidate;
                throw probeError;
            }

            // Not found below a directory that exists: the runtime cannot address the length.
            probeError = new DirectoryNotFoundException();
            Assert.IsFalse(FileDownloader.CanOpenLongPath(path, Read));
            Assert.AreEqual(root, Path.GetDirectoryName(probed));
            Assert.AreEqual(LimitLength + 1, probed.Length);

            // Any other answer comes from a file system that was reached with the long path.
            probeError = new FileNotFoundException();
            Assert.IsTrue(FileDownloader.CanOpenLongPath(path, Read));
            probeError = new IOException("invalid name");
            Assert.IsTrue(FileDownloader.CanOpenLongPath(path, Read));
            probeError = new UnauthorizedAccessException();
            Assert.IsTrue(FileDownloader.CanOpenLongPath(path, Read));
        }

        [Test]
        public void CanOpenLongPath_NoAncestorExists_LeavesTheErrorToTheFileSystem()
        {
            var path = PathOfLength(Path.Combine(_tempDir, "missing"), 280);

            Assert.IsTrue(FileDownloader.CanOpenLongPath(path, _ => throw new DirectoryNotFoundException()));
        }

        /// <summary>Win32 without long path support: a longer path is reported as "path not found".</summary>
        private static FileAttributes LimitedRuntime(string path)
        {
            if (path.Length > LimitLength)
                throw new DirectoryNotFoundException("Could not find a part of the path.");
            return File.GetAttributes(path);
        }

        private static async Task<PathTooLongException> DownloadExpectingPathTooLong(
            FileDownloader downloader,
            string destination)
        {
            try
            {
                await downloader.DownloadFileAsync(Url, destination);
            }
            catch (PathTooLongException ex)
            {
                return ex;
            }

            Assert.Fail("The download must fail with PathTooLongException.");
            return null;
        }

        private static string PathOfLength(string directory, int length)
        {
            var prefix = Path.Combine(directory, "f");
            return prefix.PadRight(length, 'f');
        }

        private static MockTransport CreateTransport()
        {
            var headers = new HttpHeaders();
            headers.Set("ETag", "\"v1\"");
            return new MockTransport(HttpStatusCode.OK, headers, Body);
        }

        private static FileDownloader CreateDownloader(
            MockTransport transport,
            Func<string, FileAttributes> attributesReader = null)
        {
            var downloader = new FileDownloader(new UHttpClient(new UHttpClientOptions { Transport = transport }));
            if (attributesReader != null)
                downloader.LongPathAttributesReader = attributesReader;
            return downloader;
        }
    }
}
