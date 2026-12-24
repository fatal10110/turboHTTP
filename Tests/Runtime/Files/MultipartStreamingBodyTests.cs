using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// A multipart body with a file from disk is streamed with a known length, opens the file for each
    /// read session, and fails instead of sending a wrong length when the file changed size (RFC 9110
    /// section 8.6). Build, BuildAsOwner and ApplyTo share one size rule: no limit of the builder's own (#1032).
    /// </summary>
    [TestFixture]
    public class MultipartStreamingBodyTests
    {
        private const long OldPooledLimit = 64L * 1024 * 1024;

        private string _directory;

        [SetUp]
        public void SetUp() => _directory = TestTempPath.NewLinkDirectory("turbohttp_multipart_stream_");

        [TearDown]
        public void TearDown() => Directory.Delete(_directory, recursive: true);

        // --- Streaming with a known length ---

        [Test]
        public void ApplyTo_FileFromDisk_StreamsTheBuiltBytesWithKnownLength()
        {
            AssertAsync.Run(async () =>
            {
                var builder = new MultipartFormDataBuilder("bnd")
                    .AddField("title", "na\u00EFve")
                    .AddFileFromDisk("a", CreateFile("a.bin", 100_000), "image/png")
                    .AddFile("mem", "m.bin", new byte[] { 1, 2, 3 })
                    .AddFileFromDisk("empty", CreateFile("empty.bin", 0))
                    .AddField("last", "");
                using var request = NewRequest();

                builder.ApplyTo(request);

                var body = request.Content;
                var expected = builder.Build();
                Assert.AreEqual("multipart/form-data; boundary=bnd", request.Headers.Get("Content-Type"));
                Assert.IsFalse(body.TryGetBufferedData(out _));
                Assert.IsFalse(body.IsEmpty);
                Assert.AreEqual(RequestBodyReplayability.Replayable, body.Replayability);
                Assert.AreEqual(expected.Length, body.Length);
                // One byte at a time crosses every segment edge; the large buffer spans several segments.
                Assert.AreEqual(expected, await ReadAllAsync(body, 65536));
                Assert.AreEqual(expected, await ReadAllAsync(body, 1));
            });
        }

        [Test]
        public void FileFromDisk_ProducesTheSameWireBytesAsAnInMemoryFile()
        {
            var path = CreateFile("we\u00EFrd name.bin", 5000);
            var fromDisk = new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", path, "image/png");
            var inMemory = new MultipartFormDataBuilder("bnd")
                .AddFile("f", Path.GetFileName(path), File.ReadAllBytes(path), "image/png");

            Assert.AreEqual(inMemory.Build(), fromDisk.Build());
            using var owner = fromDisk.BuildAsOwner();
            Assert.AreEqual(inMemory.Build(), owner.Memory.ToArray());
        }

        // The length of a link itself differs from the length of the file it points to.
        [Test]
        public void FileFromDisk_ThroughASymbolicLink_SendsTheTargetContent()
        {
            var target = CreateFile("target.bin", 5000);
            var link = Path.Combine(_directory, "link.bin");
            FileDownloaderResumeBindingTests.CreateSymlinkOrIgnore(target, link);
            var builder = new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", link);
            var expected = new MultipartFormDataBuilder("bnd").AddFile("f", "link.bin", Pattern(5000)).Build();
            using var request = NewRequest();

            builder.ApplyTo(request);

            Assert.AreEqual(expected, builder.Build());
            Assert.AreEqual(expected.Length, request.Content.Length);
            AssertAsync.Run(async () => Assert.AreEqual(expected, await ReadAllAsync(request.Content, 4096)));
        }

        [Test]
        public void ApplyTo_LargeInMemoryFile_IsStreamedWithoutACopy()
        {
            AssertAsync.Run(async () =>
            {
                var builder = new MultipartFormDataBuilder().AddFile("f", "f.bin", Pattern(1024 * 1024));
                using var request = NewRequest();

                builder.ApplyTo(request);

                Assert.IsFalse(request.TryGetBufferedContent(out _));
                Assert.AreEqual(builder.Build(), await ReadAllAsync(request.Content, 65536));
            });
        }

        [Test]
        public void ApplyTo_PartsAddedLater_DoNotChangeTheAppliedBody()
        {
            AssertAsync.Run(async () =>
            {
                var builder = new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", CreateFile("f.bin", 10));
                var expected = builder.Build();
                using var request = NewRequest();
                builder.ApplyTo(request);

                builder.AddField("later", "x");

                Assert.AreEqual(expected, await ReadAllAsync(request.Content, 64));
            });
        }

        // --- One size rule ---

        [Test]
        public void ApplyTo_SparseFileOver64MiB_IsUploadedWithItsContentLength()
        {
            AssertAsync.Run(async () =>
            {
                var path = CreateSparseFile("big.bin", OldPooledLimit + 12345);
                using var request = NewRequest();
                new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", path).ApplyTo(request);
                var length = request.Content.Length.Value;
                Assert.Greater(length, OldPooledLimit);

                using var sink = new CountingSink();
                await Http11RequestSerializer.SerializeAsync(request, sink, CancellationToken.None);

                StringAssert.Contains("Content-Length: " + length + "\r\n", sink.Start);
                var headerLength = sink.Start.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                Assert.AreEqual(headerLength + length, sink.Written);
                StringAssert.EndsWith("END\r\n--bnd--\r\n", sink.End);
            });
        }

        [Test]
        public void BuildAndBuildAsOwner_FileOver64MiB_BuildWhatApplyToSends()
        {
            var path = CreateSparseFile("big.bin", OldPooledLimit + 1);
            var builder = new MultipartFormDataBuilder().AddFileFromDisk("f", path);
            using var request = NewRequest();

            builder.ApplyTo(request);

            Assert.AreEqual(request.Content.Length, builder.Build().LongLength);
            using var owner = builder.BuildAsOwner();
            Assert.AreEqual(request.Content.Length, owner.Memory.Length);
        }

        [Test]
        public void Build_BodyLargerThanOneArray_ThrowsBeforeReadingAndApplyToStreamsIt()
        {
            // The parts share one 1 MiB array, so the body is over 2 GiB without using that memory.
            var data = new byte[1024 * 1024];
            var builder = new MultipartFormDataBuilder();
            for (var i = 0; i < 2048; i++)
                builder.AddFile("f", "f.bin", data);
            using var request = NewRequest();

            Assert.Throws<InvalidOperationException>(() => builder.Build());
            Assert.Throws<InvalidOperationException>(() => builder.BuildAsOwner());
            builder.ApplyTo(request);
            Assert.Greater(request.Content.Length, 2048L * 1024 * 1024);
        }

        // --- Files are opened per read session ---

        [Test]
        public void Clone_AfterTheFileWasReplaced_ReadsTheFileAgain()
        {
            AssertAsync.Run(async () =>
            {
                var path = CreateFile("f.bin", 1000);
                using var request = NewRequest();
                request.WithMultipartBody(new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", path));
                var first = await ReadAllAsync(request.Content, 64);

                File.Delete(path);
                File.WriteAllBytes(path, new byte[1000]);
                using var clone = request.Clone();

                var again = await ReadAllAsync(request.Content, 64);
                Assert.AreEqual(first.Length, again.Length);
                Assert.AreNotEqual(first, again);
                Assert.AreEqual(again, await ReadAllAsync(clone.Content, 64));
            });
        }

        [Test]
        public void Redirect307_SendsTheFileAgain()
        {
            AssertAsync.Run(async () =>
            {
                var builder = new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", CreateFile("f.bin", 3000));
                var sent = new List<byte[]>();
                var transport = new MockTransport(
                    (Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>>)(async (req, ctx, ct) =>
                    {
                        sent.Add(await ReadAllAsync(req.Content, 512).ConfigureAwait(false));
                        var headers = new HttpHeaders();
                        var redirect = req.Uri.AbsolutePath == "/upload";
                        if (redirect)
                            headers.Set("Location", "/moved");
                        return new UHttpResponse(
                            redirect ? HttpStatusCode.TemporaryRedirect : HttpStatusCode.OK,
                            headers,
                            Array.Empty<byte>(),
                            ctx.Elapsed,
                            req);
                    }));
                var pipeline = new TestInterceptorPipeline(new[] { new RedirectInterceptor() }, transport);
                using var request = NewRequest().WithMultipartBody(builder);

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, sent.Count);
                Assert.AreEqual(builder.Build(), sent[0]);
                Assert.AreEqual(sent[0], sent[1]);
            });
        }

        // --- A file that changes size fails the send ---

        [TestCase(1)]
        [TestCase(-1)]
        public void Send_FileChangedSizeAfterApplyTo_FailsBeforeTheBodyIsComplete(int change)
        {
            var path = CreateFile("f.bin", 1000);
            using var request = NewRequest();
            new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", path).ApplyTo(request);
            File.WriteAllBytes(path, Pattern(1000 + change));

            using var sink = new CountingSink();
            AssertAsync.ThrowsAsync<Http11RequestException>(
                () => Http11RequestSerializer.SerializeAsync(request, sink, CancellationToken.None));

            StringAssert.DoesNotContain("--bnd--", sink.End);
        }

        [TestCase(1)]
        [TestCase(-50_000)]
        public void Read_FileChangesSizeWhileItIsRead_FailsAndStaysFailed(int change)
        {
            AssertAsync.Run(async () =>
            {
                const int size = 200_000;
                var path = CreateFile("f.bin", size);
                using var request = NewRequest();
                new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", path).ApplyTo(request);

                using var session = await request.Content.OpenReadSessionAsync(CancellationToken.None);
                var buffer = new byte[1000];
                long total = 0;
                while (total < 2000)
                    total += await session.ReadAsync(buffer, CancellationToken.None);

                if (!TrySetLength(path, size + change))
                    return; // Windows refuses a writer while the file is open for the upload.

                AssertAsync.ThrowsAsync<IOException>(async () =>
                {
                    int read;
                    while ((read = await session.ReadAsync(buffer, CancellationToken.None)) > 0)
                        total += read;
                });
                Assert.Less(total, session.ContentLength.Value);
                AssertAsync.ThrowsAsync<InvalidOperationException>(
                    async () => await session.ReadAsync(buffer, CancellationToken.None));
            });
        }

        [Test]
        public void FileFromDisk_MissingFile_ThrowsAndLeavesTheRequestUnchanged()
        {
            var path = CreateFile("f.bin", 10);
            var builder = new MultipartFormDataBuilder();
            Assert.Throws<FileNotFoundException>(() => builder.AddFileFromDisk("f", path + ".missing"));
            builder.AddFileFromDisk("f", path);
            File.Delete(path);
            using var request = NewRequest();

            Assert.Throws<FileNotFoundException>(() => builder.ApplyTo(request));
            Assert.IsNull(request.Headers.Get("Content-Type"));
            Assert.IsTrue(request.Content.IsEmpty);
        }

        // --- Caller-supplied boundary (RFC 2046 section 5.1.1) ---

        [TestCase(0, "--bnd")]
        [TestCase(65534, "\n--bnd")] // crosses the edge of the 64 KiB scan buffer
        [TestCase(500, "\n--b\n--bnd")]
        public void ApplyTo_FileContainsTheCallerBoundary_Throws(int offset, string text)
        {
            var path = CreateFile("f.bin", 70_000);
            Overwrite(path, offset, text);
            var builder = new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", path);
            using var request = NewRequest();

            Assert.Throws<InvalidOperationException>(() => builder.ApplyTo(request));
            Assert.Throws<InvalidOperationException>(() => builder.Build());
            Assert.IsNull(request.Headers.Get("Content-Type"));
        }

        [Test]
        public void Read_BoundaryWrittenToTheFileAfterApplyTo_FailsBeforeTheDelimiterIsComplete()
        {
            var path = CreateFile("f.bin", 1000);
            Overwrite(path, 500, "x--bnd");
            using var request = NewRequest();
            new MultipartFormDataBuilder("bnd").AddFileFromDisk("f", path).ApplyTo(request);
            Overwrite(path, 500, "\n--bnd");

            AssertAsync.ThrowsAsync<InvalidOperationException>(
                async () => await ReadAllAsync(request.Content, 7));
        }

        private static UHttpRequest NewRequest() =>
            new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/upload"));

        // No byte is a line feed or '-', so the content never looks like a delimiter.
        private static byte[] Pattern(int length)
        {
            var data = new byte[length];
            for (var i = 0; i < length; i++)
                data[i] = (byte)(100 + i % 151);
            return data;
        }

        private string CreateFile(string name, int length)
        {
            var path = Path.Combine(_directory, name);
            File.WriteAllBytes(path, Pattern(length));
            return path;
        }

        private string CreateSparseFile(string name, long length)
        {
            var path = Path.Combine(_directory, name);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            file.SetLength(length);
            file.Seek(-3, SeekOrigin.End);
            file.Write(Encoding.ASCII.GetBytes("END"), 0, 3);
            return path;
        }

        private static void Overwrite(string path, int offset, string text)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Write);
            file.Seek(offset, SeekOrigin.Begin);
            file.Write(Encoding.ASCII.GetBytes(text), 0, text.Length);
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

        private static async Task<byte[]> ReadAllAsync(UHttpRequestBody body, int bufferSize)
        {
            using var session = await body.OpenReadSessionAsync(CancellationToken.None).ConfigureAwait(false);
            using var copy = new MemoryStream();
            var buffer = new byte[bufferSize];
            int read;
            while ((read = await session.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
                copy.Write(buffer, 0, read);
            return copy.ToArray();
        }

        // Counts what is written and keeps only the first and last bytes.
        private sealed class CountingSink : Stream
        {
            private readonly StringBuilder _start = new StringBuilder();
            private string _end = string.Empty;

            public long Written { get; private set; }

            public string Start => _start.ToString();

            public string End => _end;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => Written;

            public override long Position
            {
                get => Written;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (_start.Length < 1024)
                    _start.Append(Encoding.ASCII.GetString(buffer, offset, Math.Min(count, 1024)));

                var tail = Math.Min(count, 64);
                _end += Encoding.ASCII.GetString(buffer, offset + count - tail, tail);
                if (_end.Length > 64)
                    _end = _end.Substring(_end.Length - 64);
                Written += count;
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
