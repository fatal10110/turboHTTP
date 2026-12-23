using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// A file body whose file changed size since the body was created fails the send; it is never sent as
    /// a truncated prefix (#1734).
    /// </summary>
    [TestFixture]
    public class FileRequestBodySizeChangeTests
    {
        private string _directory;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(TestTempPath.Root, "file-body-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_directory, recursive: true);

        [TestCase(1)]
        [TestCase(-1)]
        public void Send_FileChangedSizeAfterTheBodyWasCreated_FailsWithIOExceptionBeforeAnyBodyByte(int change)
        {
            var path = CreateFile("f.bin", 1000);
            using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/upload"))
                .WithFileBody(path);
            File.WriteAllBytes(path, Pattern(1000 + change));

            using var sink = new MemoryStream();
            var error = AssertAsync.ThrowsAsync<Http11RequestException>(
                () => Http11RequestSerializer.SerializeAsync(request, sink, CancellationToken.None));

            Assert.IsInstanceOf<IOException>(error.InnerException);
            StringAssert.Contains("'f.bin'", error.InnerException.Message);
            StringAssert.DoesNotContain(_directory, error.InnerException.Message);
            StringAssert.EndsWith("\r\n\r\n", Encoding.ASCII.GetString(sink.ToArray()));
        }

        // One buffer larger than the file: the very first read holds the last declared byte.
        [TestCase(1, 1000)]
        [TestCase(1, 200_000)]
        [TestCase(1, 300_000)]
        [TestCase(-50_000, 1000)]
        public void Read_FileChangesSizeAfterItIsOpened_FailsBeforeTheLastByteAndStaysFailed(int change, int bufferSize)
        {
            AssertAsync.Run(async () =>
            {
                const int size = 200_000;
                var path = CreateFile("f.bin", size);
                using var body = new FileRequestBody(path);
                using var session = await body.OpenReadSessionAsync(CancellationToken.None);

                if (!TrySetLength(path, size + change))
                    return; // Windows refuses a writer while the file is open for the upload.

                var buffer = new byte[bufferSize];
                long total = 0;
                AssertAsync.ThrowsAsync<IOException>(async () =>
                {
                    int read;
                    while (total < size && (read = await session.ReadAsync(buffer, CancellationToken.None)) > 0)
                        total += read;
                });
                Assert.Less(total, size);
                AssertAsync.ThrowsAsync<InvalidOperationException>(
                    async () => await session.ReadAsync(buffer, CancellationToken.None));
            });
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(5000)]
        public void Read_UnchangedFile_YieldsItsContentOnEverySession(int size)
        {
            var body = new FileRequestBody(CreateFile("f.bin", size), bufferSize: 512);
            AssertAsync.Run(async () =>
            {
                Assert.AreEqual(Pattern(size), await ReadAllAsync(body));
                Assert.AreEqual(Pattern(size), await ReadAllAsync(body));
            });
        }

        [Test]
        public void OpenReadSession_EmptyFileThatGrew_Fails()
        {
            var path = CreateFile("f.bin", 0);
            using var body = new FileRequestBody(path);
            File.WriteAllBytes(path, Pattern(1));

            AssertAsync.ThrowsAsync<IOException>(
                async () => await body.OpenReadSessionAsync(CancellationToken.None));
        }

        // The length of a link itself differs from the length of the file it points to.
        [Test]
        public void SymbolicLink_SendsTheWholeTargetFile()
        {
            var link = Path.Combine(_directory, "link.bin");
            FileDownloaderResumeBindingTests.CreateSymlinkOrIgnore(CreateFile("target.bin", 5000), link);
            using var body = new FileRequestBody(link);

            Assert.AreEqual(5000, body.Length);
            AssertAsync.Run(async () => Assert.AreEqual(Pattern(5000), await ReadAllAsync(body)));
        }

        [Test]
        public void Constructor_MissingFileOrDirectory_ThrowsFileNotFound()
        {
            Assert.Throws<FileNotFoundException>(
                () => _ = new FileRequestBody(Path.Combine(_directory, "missing.bin")));
            Assert.Throws<FileNotFoundException>(
                () => _ = new FileRequestBody(Path.Combine(_directory, "missing", "f.bin")));
            Assert.Throws<FileNotFoundException>(() => _ = new FileRequestBody(_directory));
        }

        private string CreateFile(string name, int size)
        {
            var path = Path.Combine(_directory, name);
            File.WriteAllBytes(path, Pattern(size));
            return path;
        }

        private static byte[] Pattern(int size)
        {
            var bytes = new byte[size];
            for (var i = 0; i < size; i++)
                bytes[i] = (byte)(i * 31);
            return bytes;
        }

        private static bool TrySetLength(string path, long length)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                file.SetLength(length);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        private static async Task<byte[]> ReadAllAsync(UHttpRequestBody body)
        {
            using var session = await body.OpenReadSessionAsync(CancellationToken.None).ConfigureAwait(false);
            using var copy = new MemoryStream();
            var buffer = new byte[700];
            int read;
            while ((read = await session.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
                copy.Write(buffer, 0, read);
            return copy.ToArray();
        }
    }
}
