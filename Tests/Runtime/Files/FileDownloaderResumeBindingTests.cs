using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// Resume keeps wire bytes and discards a partial a resumed attempt failed on (#1026), a sidecar
    /// that cannot be written only disables resume (#1021), BasePath rejects links below the base
    /// (#1020), and a 206 is appended only when it repeats the stored validator for the same URL
    /// (#1027).
    /// </summary>
    public class FileDownloaderResumeBindingTests
    {
        private const string Url = "https://test.com/file.bin";
        private const string StoredDate = "Sun, 06 Nov 1994 08:49:37 GMT";

        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(TestTempPath.Root, "turbohttp_binding_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        // ---- #1026 ----

        [Test]
        public void GzipCodedDownload_InterruptedThenResumed_CompletesWithWireBytes()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "coded.bin");
                var payload = new byte[4096];
                for (int i = 0; i < payload.Length; i++)
                    payload[i] = (byte)(i % 251);
                var coded = Gzip(payload);
                int half = coded.Length / 2;

                var server = new CodedRangeServer(coded, "\"g1\"", half);
                var options = new UHttpClientOptions { Transport = server };
                options.Interceptors.Add(new DecompressionInterceptor());
                var downloader = new FileDownloader(new UHttpClient(options));

                // The server ignores Accept-Encoding: identity (an object stored gzip-coded).
                AssertAsync.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadFileAsync(
                    Url, dest, new DownloadOptions { Progress = new ThrowOnFirstReport() }));
                Assert.AreEqual(half, new FileInfo(dest + ".part").Length, "the partial counts wire bytes");

                var result = await downloader.DownloadFileAsync(Url, dest);

                Assert.IsTrue(result.WasResumed);
                Assert.AreEqual("bytes=" + half + "-", server.LastRange);
                Assert.AreEqual(coded, File.ReadAllBytes(dest), "wire bytes, not a decoded prefix plus a coded tail");
                Assert.AreEqual(payload, Gunzip(File.ReadAllBytes(dest)));
            });
        }

        [Test]
        public void ResumedAttemptFailing_DiscardsPartial_ButCancellationKeepsIt()
        {
            AssertAsync.Run(async () =>
            {
                var content = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
                var transport = CreateValidatorServer(content, "ETag", "\"v1\"");
                var downloader = CreateDownloader(transport);

                var cancelled = Path.Combine(_tempDir, "cancelled.bin");
                WritePartial(cancelled, new byte[] { 1, 2, 3, 4, 5 }, "\"v1\"", Url);
                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() => downloader.DownloadFileAsync(
                    Url, cancelled, new DownloadOptions { Progress = new ThrowOnReport(new OperationCanceledException()) }));
                Assert.IsTrue(File.Exists(cancelled + ".part"), "a cancelled resume keeps its partial");
                Assert.IsTrue(File.Exists(cancelled + ".part.validator"));

                var failed = Path.Combine(_tempDir, "failed.bin");
                WritePartial(failed, new byte[] { 1, 2, 3, 4, 5 }, "\"v1\"", Url);
                AssertAsync.ThrowsAsync<InvalidOperationException>(() => downloader.DownloadFileAsync(
                    Url, failed, new DownloadOptions { Progress = new ThrowOnReport(new InvalidOperationException("boom")) }));
                Assert.IsFalse(File.Exists(failed + ".part"), "a resumed attempt that failed discards its partial");
                Assert.IsFalse(File.Exists(failed + ".part.validator"));

                var result = await downloader.DownloadFileAsync(Url, failed);
                Assert.IsFalse(result.WasResumed);
                Assert.AreEqual(content, File.ReadAllBytes(failed));
            });
        }

        [Test]
        public void ResumableRequest_OptsOutOfTransparentDecompression()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[] { 1 });
                await CreateDownloader(transport).DownloadFileAsync(Url, Path.Combine(_tempDir, "flag.bin"));

                Assert.IsTrue(transport.LastRequest.Metadata.TryGetValue(
                    RequestMetadataKeys.DisableTransparentDecompression, out var value));
                Assert.AreEqual(true, value);
            });
        }

        // ---- #1021 ----

        [Test]
        public void ValidatorSidecarBlockedByDirectory_DownloadCompletesWithoutValidator()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "blocked.bin");
                Directory.CreateDirectory(dest + ".part.validator");
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                var transport = new MockTransport(HttpStatusCode.OK, headers, new byte[] { 4, 5, 6 });

                var result = await CreateDownloader(transport).DownloadFileAsync(Url, dest);

                Assert.AreEqual(new byte[] { 4, 5, 6 }, File.ReadAllBytes(dest));
                Assert.AreEqual(3, result.FileSize);
                Assert.IsFalse(File.Exists(dest + ".part.validator"), "no validator file remains");
                Assert.IsFalse(File.Exists(dest + ".part"));
            });
        }

        [Test]
        public void ValidatorSidecarNameOverFileNameLimit_DownloadCompletes()
        {
            AssertLongSidecarNameDownloadCompletes(useBasePath: false);
        }

        [Test]
        public void ValidatorSidecarNameOverFileNameLimit_WithBasePath_DownloadCompletes()
        {
            // The BasePath link check probes the sidecar path before any request; an
            // unaddressable sidecar must not abort the download there either.
            AssertLongSidecarNameDownloadCompletes(useBasePath: true);
        }

        private void AssertLongSidecarNameDownloadCompletes(bool useBasePath)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                TestRequirements.IgnoreEnvironment("Uses the 255-byte file name limit of Linux, macOS, iOS and Android volumes.");

            AssertAsync.Run(async () =>
            {
                // name + ".part" is 250 bytes, name + ".part.validator" is 260: over NAME_MAX (255),
                // the same 10-character window the issue describes for Windows' MAX_PATH.
                var dest = Path.Combine(_tempDir, new string('a', 245));
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                var transport = new MockTransport(HttpStatusCode.OK, headers, new byte[] { 7, 8 });
                var downloader = CreateDownloader(transport);
                if (useBasePath)
                    downloader.BasePath = _tempDir;

                await downloader.DownloadFileAsync(Url, dest);

                Assert.AreEqual(new byte[] { 7, 8 }, File.ReadAllBytes(dest));
                Assert.IsFalse(File.Exists(dest + ".part"));
            });
        }

        // ---- #1020 ----

        [Test]
        public void BasePath_DirectorySymlinkPointingOutside_IsRejectedAndWritesNothing()
        {
            var basePath = Path.Combine(_tempDir, "base");
            var outside = Path.Combine(_tempDir, "outside");
            Directory.CreateDirectory(basePath);
            Directory.CreateDirectory(outside);
            CreateSymlinkOrIgnore(outside, Path.Combine(basePath, "skins"));

            var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[] { 1, 2 });
            var downloader = CreateDownloader(transport);
            downloader.BasePath = basePath;

            AssertAsync.ThrowsAsync<ArgumentException>(() =>
                downloader.DownloadFileAsync(Url, Path.Combine(basePath, "skins", "a.png")));

            Assert.AreEqual(0, transport.RequestCount, "rejected before any request");
            Assert.IsEmpty(Directory.GetFileSystemEntries(outside), "nothing written outside BasePath");
        }

        [Test]
        public void BasePath_PartFileSymlinkPointingOutside_IsRejected()
        {
            var basePath = Path.Combine(_tempDir, "base");
            var outside = Path.Combine(_tempDir, "outside");
            Directory.CreateDirectory(basePath);
            Directory.CreateDirectory(outside);
            var target = Path.Combine(outside, "victim.bin");
            CreateSymlinkOrIgnore(target, Path.Combine(basePath, "a.bin.part"));

            var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[] { 1, 2 });
            var downloader = CreateDownloader(transport);
            downloader.BasePath = basePath;

            AssertAsync.ThrowsAsync<ArgumentException>(() =>
                downloader.DownloadFileAsync(Url, Path.Combine(basePath, "a.bin")));

            Assert.IsFalse(File.Exists(target), "the dangling link was not followed");
            Assert.AreEqual(0, transport.RequestCount);
        }

        [Test]
        public void BasePath_ThatIsItselfASymlink_StillAcceptsPathsBelowIt()
        {
            AssertAsync.Run(async () =>
            {
                var real = Path.Combine(_tempDir, "real");
                Directory.CreateDirectory(real);
                var linkedBase = Path.Combine(_tempDir, "linked");
                CreateSymlinkOrIgnore(real, linkedBase);

                var transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), new byte[] { 3 });
                var downloader = CreateDownloader(transport);
                downloader.BasePath = linkedBase;

                await downloader.DownloadFileAsync(Url, Path.Combine(linkedBase, "sub", "ok.bin"));

                Assert.AreEqual(new byte[] { 3 }, File.ReadAllBytes(Path.Combine(real, "sub", "ok.bin")));
            });
        }

        // ---- #1027 ----

        [Test]
        public void Resume_206WithDifferentLastModified_Restarts()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "date-changed.bin");
                WritePartial(dest, new byte[] { 9, 9, 9 }, StoredDate, Url);
                var content = new byte[] { 1, 2, 3, 4, 5, 6 };
                var transport = CreateValidatorServer(content, "Last-Modified", "Mon, 07 Nov 1994 08:49:37 GMT");

                var result = await CreateDownloader(transport).DownloadFileAsync(Url, dest);

                Assert.IsFalse(result.WasResumed);
                Assert.AreEqual(2, transport.RequestCount);
                Assert.IsNull(transport.LastRequest.Headers.Get("Range"));
                Assert.AreEqual(content, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void Resume_206WithSameLastModified_Appends()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "date-same.bin");
                WritePartial(dest, new byte[] { 1, 2, 3 }, StoredDate, Url);
                var content = new byte[] { 1, 2, 3, 4, 5, 6 };
                var transport = CreateValidatorServer(content, "Last-Modified", StoredDate);

                var result = await CreateDownloader(transport).DownloadFileAsync(Url, dest);

                Assert.IsTrue(result.WasResumed);
                Assert.AreEqual(1, transport.RequestCount);
                Assert.AreEqual(StoredDate, transport.LastRequest.Headers.Get("If-Range"));
                Assert.AreEqual(content, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void Resume_206WithoutEntityTag_Restarts()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "no-etag.bin");
                WritePartial(dest, new byte[] { 9, 9, 9 }, "\"v1\"", Url);
                var content = new byte[] { 1, 2, 3, 4, 5, 6 };
                var transport = CreateValidatorServer(content, null, null);

                var result = await CreateDownloader(transport).DownloadFileAsync(Url, dest);

                Assert.IsFalse(result.WasResumed);
                Assert.AreEqual(2, transport.RequestCount);
                Assert.AreEqual(content, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void DifferentUrl_SameDestination_DiscardsPartialInsteadOfResuming()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "shared.bin");
                WritePartial(dest, new byte[] { 9, 9, 9 }, "\"v1\"", "https://test.com/a.bin");
                var content = new byte[] { 1, 2, 3, 4, 5, 6 };
                var transport = CreateValidatorServer(content, "ETag", "\"v1\"");

                var result = await CreateDownloader(transport).DownloadFileAsync("https://test.com/b.bin", dest);

                Assert.IsFalse(result.WasResumed);
                Assert.AreEqual(1, transport.RequestCount);
                Assert.IsNull(transport.LastRequest.Headers.Get("Range"));
                Assert.AreEqual(content, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void SidecarWithoutUrlBinding_IsNotResumed()
        {
            AssertAsync.Run(async () =>
            {
                var dest = Path.Combine(_tempDir, "old-format.bin");
                File.WriteAllBytes(dest + ".part", new byte[] { 1, 2, 3 });
                File.WriteAllText(dest + ".part.validator", "\"v1\"");
                var content = new byte[] { 1, 2, 3, 4, 5, 6 };
                var transport = CreateValidatorServer(content, "ETag", "\"v1\"");

                var result = await CreateDownloader(transport).DownloadFileAsync(Url, dest);

                Assert.IsFalse(result.WasResumed);
                Assert.IsNull(transport.LastRequest.Headers.Get("Range"));
                Assert.AreEqual(content, File.ReadAllBytes(dest));
            });
        }

        [Test]
        public void ValidatorRecord_BindsTheUrlWithoutStoringIt()
        {
            var record = FileDownloader.CreateValidatorRecord("\"v1\"", "https://test.com/file.bin?sig=secret");

            StringAssert.StartsWith("\"v1\"\n", record);
            StringAssert.DoesNotContain("secret", record);
            Assert.AreNotEqual(record, FileDownloader.CreateValidatorRecord("\"v1\"", "https://test.com/other.bin"));
        }

        // ---- helpers ----

        private static FileDownloader CreateDownloader(IHttpTransport transport)
        {
            return new FileDownloader(new UHttpClient(new UHttpClientOptions { Transport = transport }));
        }

        private static void WritePartial(string destination, byte[] partial, string validator, string url)
        {
            File.WriteAllBytes(destination + ".part", partial);
            File.WriteAllText(destination + ".part.validator", FileDownloader.CreateValidatorRecord(validator, url));
        }

        /// <summary>
        /// Origin that answers a Range request with a continuing 206 carrying
        /// <paramref name="validatorHeader"/> (none when null) regardless of If-Range, and any
        /// other request with a 200 of the whole content.
        /// </summary>
        private static MockTransport CreateValidatorServer(byte[] content, string validatorHeader, string validatorValue)
        {
            return new MockTransport((req, ctx, ct) =>
            {
                var headers = new HttpHeaders();
                if (validatorHeader != null)
                    headers.Set(validatorHeader, validatorValue);
                if (validatorHeader == "Last-Modified")
                    headers.Set("Date", "Tue, 15 Nov 1994 08:12:31 GMT");

                var range = req.Headers.Get("Range");
                if (range != null)
                {
                    long start = long.Parse(range.Substring(6, range.Length - 7));
                    var slice = new byte[content.Length - start];
                    Array.Copy(content, start, slice, 0, slice.Length);
                    headers.Set("Content-Range", $"bytes {start}-{content.Length - 1}/{content.Length}");
                    return Task.FromResult(new UHttpResponse(HttpStatusCode.PartialContent, headers, slice, ctx.Elapsed, req));
                }

                return Task.FromResult(new UHttpResponse(HttpStatusCode.OK, headers, content, ctx.Elapsed, req));
            });
        }

        /// <summary>
        /// Skips here, before a download starts, when links cannot be created. A test that plants its link
        /// from the request handler cannot skip there: the client wraps the IgnoreException in a
        /// UHttpException and the test fails (#1643).
        /// </summary>
        internal static void ProbeSymlinkOrIgnore(string directory)
        {
            var target = Path.Combine(directory, "link-probe-target");
            File.WriteAllBytes(target, Array.Empty<byte>());
            CreateSymlinkOrIgnore(target, Path.Combine(directory, "link-probe"));
        }

        internal static void CreateSymlinkOrIgnore(string target, string link)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                TestRequirements.IgnoreEnvironment("Creating a symbolic link needs Developer Mode or elevation on Windows.");

            // symlink(2) through libc, not Process.Start("ln"): Android players have no ln to start (#1519).
            int result;
            try
            {
                result = PosixSymlink.Create(target, link);
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                TestRequirements.IgnoreEnvironment("symlink(2) is not reachable through libc: " + ex.Message);
                return;
            }

            Assert.AreEqual(0, result, "symlink(2) failed, errno " + Marshal.GetLastWin32Error() + " for " + link);
        }

        private static class PosixSymlink
        {
            // Glibc's "libc.so" is a linker script, so Linux falls back to the versioned name.
            internal static int Create(string target, string link)
            {
                try
                {
                    return SymlinkLibc(target, link);
                }
                catch (DllNotFoundException)
                {
                    return SymlinkLibc6(target, link);
                }
            }

            [DllImport("libc", EntryPoint = "symlink", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
            private static extern int SymlinkLibc(string target, string linkPath);

            [DllImport("libc.so.6", EntryPoint = "symlink", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
            private static extern int SymlinkLibc6(string target, string linkPath);
        }

        private static byte[] Gzip(byte[] data)
        {
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                    gzip.Write(data, 0, data.Length);
                return output.ToArray();
            }
        }

        private static byte[] Gunzip(byte[] data)
        {
            using (var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                return output.ToArray();
            }
        }

        private sealed class ThrowOnFirstReport : IProgress<DownloadProgress>
        {
            public void Report(DownloadProgress value)
            {
                throw new InvalidOperationException("interrupted after first chunk");
            }
        }

        private sealed class ThrowOnReport : IProgress<DownloadProgress>
        {
            private readonly Exception _exception;

            internal ThrowOnReport(Exception exception)
            {
                _exception = exception;
            }

            public void Report(DownloadProgress value)
            {
                throw _exception;
            }
        }

        /// <summary>
        /// Origin storing a gzip-coded object: every response carries <c>Content-Encoding: gzip</c>
        /// whatever the request's Accept-Encoding; a 200 streams the coded bytes in two chunks
        /// split at <c>firstChunk</c>, a Range + matching If-Range gets the coded slice as a 206.
        /// </summary>
        private sealed class CodedRangeServer : IHttpTransport
        {
            private readonly byte[] _coded;
            private readonly string _etag;
            private readonly int _firstChunk;

            internal CodedRangeServer(byte[] coded, string etag, int firstChunk)
            {
                _coded = coded;
                _etag = etag;
                _firstChunk = firstChunk;
            }

            internal string LastRange { get; private set; }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                LastRange = request.Headers.Get("Range");

                var headers = new HttpHeaders();
                headers.Set("ETag", _etag);
                headers.Set("Content-Encoding", "gzip");

                var chunks = new List<ReadOnlyMemory<byte>>();
                int status;
                if (LastRange != null && request.Headers.Get("If-Range") == _etag)
                {
                    int start = int.Parse(LastRange.Substring(6, LastRange.Length - 7));
                    chunks.Add(new ReadOnlyMemory<byte>(_coded, start, _coded.Length - start));
                    headers.Set("Content-Range", $"bytes {start}-{_coded.Length - 1}/{_coded.Length}");
                    status = (int)HttpStatusCode.PartialContent;
                }
                else
                {
                    chunks.Add(new ReadOnlyMemory<byte>(_coded, 0, _firstChunk));
                    chunks.Add(new ReadOnlyMemory<byte>(_coded, _firstChunk, _coded.Length - _firstChunk));
                    status = (int)HttpStatusCode.OK;
                }

                long length = 0;
                foreach (var chunk in chunks)
                    length += chunk.Length;
                headers.Set("Content-Length", length.ToString());

                return handler.OnResponseStartAsync(
                    status,
                    headers,
                    new MockResponseBodySource(chunks, length, HttpHeaders.Empty, exposeBufferedData: false),
                    context).AsTask();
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
