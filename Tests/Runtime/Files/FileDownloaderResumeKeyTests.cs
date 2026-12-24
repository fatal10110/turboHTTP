using System;
using System.IO;
using System.Net;
using System.Text;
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
    /// <see cref="DownloadOptions.ResumeKey"/> replaces the URL as what binds a partial, so a rotated
    /// signed URL resumes; the 206 must still repeat the stored validator, and a sidecar written with
    /// a key and one written without never match each other (#1498).
    /// </summary>
    public class FileDownloaderResumeKeyTests
    {
        private const string FirstUrl = "https://test.com/file.bin?expires=1&sig=first-secret";
        private const string RotatedUrl = "https://test.com/file.bin?expires=2&sig=second-secret";
        private const string Key = "bucket/file.bin@private-key";
        private const string Content = "abcdef";

        private string _tempDir;
        private string _dest;

        [SetUp]
        public void SetUp()
        {
            _tempDir = TestTempPath.NewLinkDirectory("turbohttp_resumekey_");
            _dest = Path.Combine(_tempDir, "file.bin");
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }

        [Test]
        public void SameKey_RotatedUrl_Resumes()
        {
            AssertAsync.Run(async () =>
            {
                Interrupt(FirstUrl, Key);
                var origin = CreateOrigin("\"v1\"");

                var result = await DownloadAsync(origin, RotatedUrl, Key);

                Assert.IsTrue(result.WasResumed);
                Assert.AreEqual(1, origin.RequestCount);
                Assert.AreEqual("bytes=3-", origin.LastRequest.Headers.Get("Range"));
                Assert.AreEqual("\"v1\"", origin.LastRequest.Headers.Get("If-Range"));
                Assert.AreEqual(Content, File.ReadAllText(_dest));
                Assert.IsFalse(File.Exists(_dest + ".part.validator"));
            });
        }

        [TestCase(null)]
        [TestCase("")]
        public void NoKey_RotatedUrl_Restarts(string unsetKey)
        {
            AssertAsync.Run(async () =>
            {
                Interrupt(FirstUrl, unsetKey);

                await AssertRestartsWithoutRangeAsync(RotatedUrl, unsetKey);
            });
        }

        [Test]
        public void EmptyKey_CountsAsNotSet_SameUrlResumes()
        {
            AssertAsync.Run(async () =>
            {
                Interrupt(FirstUrl, "");

                var result = await DownloadAsync(CreateOrigin("\"v1\""), FirstUrl, null);

                Assert.IsTrue(result.WasResumed);
                Assert.AreEqual(Content, File.ReadAllText(_dest));
            });
        }

        [Test]
        public void SameKey_206WithAnotherValidator_Restarts()
        {
            AssertAsync.Run(async () =>
            {
                Interrupt(FirstUrl, Key);
                var origin = CreateOrigin("\"v2\"");

                var result = await DownloadAsync(origin, RotatedUrl, Key);

                Assert.IsFalse(result.WasResumed);
                Assert.AreEqual(2, origin.RequestCount);
                Assert.IsNull(origin.LastRequest.Headers.Get("Range"));
                Assert.AreEqual(Content, File.ReadAllText(_dest));
            });
        }

        [Test]
        public void AnotherKey_SameUrl_Restarts()
        {
            AssertAsync.Run(async () =>
            {
                Interrupt(FirstUrl, Key);

                await AssertRestartsWithoutRangeAsync(FirstUrl, Key.ToUpperInvariant());
            });
        }

        // The key is the URL's own text: only the record's kind can tell the two sidecars apart.
        [TestCase(null, FirstUrl)]
        [TestCase(FirstUrl, null)]
        public void KeyEqualToTheUrl_DoesNotMatchAUrlBoundSidecar(string storedKey, string requestedKey)
        {
            AssertAsync.Run(async () =>
            {
                Interrupt(FirstUrl, storedKey);

                await AssertRestartsWithoutRangeAsync(FirstUrl, requestedKey);
            });
        }

        [Test]
        public void Sidecar_StoresNeitherKeyNorUrl()
        {
            Interrupt(FirstUrl, Key);

            var record = File.ReadAllText(_dest + ".part.validator");

            Assert.AreEqual(FileDownloader.CreateValidatorRecord("\"v1\"", RotatedUrl, Key), record);
            StringAssert.StartsWith("\"v1\"\nkey:", record);
            StringAssert.DoesNotContain("private-key", record);
            StringAssert.DoesNotContain("file.bin", record);
            StringAssert.DoesNotContain("secret", record);
        }

        // Partials on disk from before the option existed keep resuming: the keyless record is unchanged.
        [Test]
        public void KeylessRecord_KeepsItsFormat()
        {
            Assert.AreEqual(
                "\"v1\"\n100680ad546ce6a577f42f52df33b4cfdca756859e664b8d7de329b150d09ce9",
                FileDownloader.CreateValidatorRecord("\"v1\"", "https://example.com"));
        }

        // ---- helpers ----

        private async Task AssertRestartsWithoutRangeAsync(string url, string resumeKey)
        {
            var origin = CreateOrigin("\"v1\"");

            var result = await DownloadAsync(origin, url, resumeKey);

            Assert.IsFalse(result.WasResumed);
            Assert.AreEqual(1, origin.RequestCount);
            Assert.IsNull(origin.LastRequest.Headers.Get("Range"));
            Assert.IsNull(origin.LastRequest.Headers.Get("If-Range"));
            Assert.AreEqual(Content, File.ReadAllText(_dest));
        }

        /// <summary>
        /// Starts a download of <paramref name="url"/> that fails after its first chunk, which leaves
        /// "abc" in the partial with the validator "v1" recorded for it.
        /// </summary>
        private void Interrupt(string url, string resumeKey)
        {
            var options = new DownloadOptions { ResumeKey = resumeKey, Progress = new ThrowOnFirstReport() };

            AssertAsync.ThrowsAsync<InvalidOperationException>(
                () => CreateDownloader(new TwoChunkTransport()).DownloadFileAsync(url, _dest, options));

            Assert.AreEqual("abc", File.ReadAllText(_dest + ".part"));
        }

        private Task<DownloadResult> DownloadAsync(IHttpTransport transport, string url, string resumeKey)
        {
            return CreateDownloader(transport)
                .DownloadFileAsync(url, _dest, new DownloadOptions { ResumeKey = resumeKey });
        }

        private static FileDownloader CreateDownloader(IHttpTransport transport)
        {
            return new FileDownloader(new UHttpClient(new UHttpClientOptions { Transport = transport }));
        }

        /// <summary>
        /// Answers a Range request with a continuing 206 regardless of If-Range, and any other request
        /// with a 200 of the whole content, always with <paramref name="etag"/>.
        /// </summary>
        private static MockTransport CreateOrigin(string etag)
        {
            return new MockTransport((req, ctx, ct) =>
            {
                var headers = new HttpHeaders();
                headers.Set("ETag", etag);
                var status = HttpStatusCode.OK;
                var body = Content;

                var range = req.Headers.Get("Range");
                if (range != null)
                {
                    int start = int.Parse(range.Substring(6, range.Length - 7));
                    status = HttpStatusCode.PartialContent;
                    body = Content.Substring(start);
                    headers.Set("Content-Range", $"bytes {start}-{Content.Length - 1}/{Content.Length}");
                }

                return Task.FromResult(new UHttpResponse(
                    status, headers, Encoding.UTF8.GetBytes(body), ctx.Elapsed, req));
            });
        }

        /// <summary>A 200 with the entity tag "v1" whose body arrives as "abc", then "def".</summary>
        private sealed class TwoChunkTransport : IHttpTransport
        {
            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                var headers = new HttpHeaders();
                headers.Set("ETag", "\"v1\"");
                var chunks = new ReadOnlyMemory<byte>[]
                {
                    Encoding.UTF8.GetBytes(Content.Substring(0, 3)),
                    Encoding.UTF8.GetBytes(Content.Substring(3))
                };

                handler.OnRequestStart(request, context);
                return handler.OnResponseStartAsync(
                    (int)HttpStatusCode.OK,
                    headers,
                    new MockResponseBodySource(chunks, Content.Length, HttpHeaders.Empty, exposeBufferedData: false),
                    context).AsTask();
            }

            public void Dispose()
            {
            }
        }

        private sealed class ThrowOnFirstReport : IProgress<DownloadProgress>
        {
            public void Report(DownloadProgress value)
            {
                throw new InvalidOperationException("interrupted after first chunk");
            }
        }
    }
}
