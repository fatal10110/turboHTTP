using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity;
using UnityEngine;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #1003: the Unity download helpers stream the body to disk instead of collecting it with
    /// SendBufferedAsync, so a body above MaxBufferedResponseBodySize completes, the body is read in
    /// bounded chunks, a SHA-256 mismatch is a UHttpException and the destination stays untouched.
    /// </summary>
    public class UnityDownloadStreamingTests
    {
        private const int LargeBodyBytes = 1024 * 1024;
        private const int MaxReadChunkBytes = 64 * 1024;

        [Test]
        public void DownloadToTempCacheAsync_BodyAboveBufferedCap_StreamsToDiskInBoundedChunks()
        {
            var expected = PatternBodySource.Generate(LargeBodyBytes);
            var source = new PatternBodySource(LargeBodyBytes);
            var relativePath = NewRelativePath();
            string writtenPath = null;

            try
            {
                AssertAsync.Run(async () =>
                {
                    using var client = CreateClient(new BodySourceTransport(source), maxBufferedBytes: 1024);
                    writtenPath = await client.DownloadToTempCacheAsync(
                        "https://example.test/pack.bin",
                        relativePath,
                        new UnityAtomicWriteOptions
                        {
                            ExpectedSha256Hex = Sha256Hex(expected).ToLowerInvariant()
                        });
                });

                CollectionAssert.AreEqual(expected, File.ReadAllBytes(writtenPath));
                Assert.AreEqual(LargeBodyBytes, source.BytesRead);
                Assert.Greater(source.ReadCalls, 1, "the body is read in several chunks");
                Assert.LessOrEqual(source.MaxReadRequest, MaxReadChunkBytes, "each read is bounded by the transfer buffer");
                Assert.IsTrue(source.Released, "the streaming response releases its body source");
                AssertNoTempSiblings(writtenPath);
            }
            finally
            {
                TryDeleteDirectory(RootDirectory(relativePath));
            }
        }

        [Test]
        public void DownloadToTempCacheAsync_ChecksumMismatch_ThrowsUHttpExceptionAndKeepsDestination()
        {
            var relativePath = NewRelativePath();
            var destination = Path.Combine(Application.temporaryCachePath, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllText(destination, "old", Encoding.UTF8);

            try
            {
                var transport = new MockTransport(HttpStatusCode.OK, body: PatternBodySource.Generate(4096));
                using var client = CreateClient(transport, maxBufferedBytes: 1024);

                var ex = AssertAsync.ThrowsAsync<UHttpChecksumException>(() => client.DownloadToTempCacheAsync(
                    "https://example.test/pack.bin",
                    relativePath,
                    new UnityAtomicWriteOptions { ExpectedSha256Hex = "00" }));

                Assert.AreEqual(UHttpErrorType.Unknown, ex.HttpError.Type);
                StringAssert.Contains("SHA256 checksum mismatch", ex.HttpError.Message);
                Assert.AreEqual("old", File.ReadAllText(destination, Encoding.UTF8));
                AssertNoTempSiblings(destination);
            }
            finally
            {
                TryDeleteDirectory(RootDirectory(relativePath));
            }
        }

        [Test]
        public void DownloadToTempCacheAsync_CancelledMidBody_DeletesTempFileAndReleasesBody()
        {
            var relativePath = NewRelativePath();
            var destination = Path.Combine(Application.temporaryCachePath, relativePath);
            using var cts = new CancellationTokenSource();
            var source = new PatternBodySource(LargeBodyBytes, cancelOnRead: 2, cts);

            try
            {
                Exception failure = null;
                AssertAsync.Run(async () =>
                {
                    using var client = CreateClient(new BodySourceTransport(source), maxBufferedBytes: 0);
                    try
                    {
                        await client.DownloadToTempCacheAsync("https://example.test/pack.bin", relativePath, cts.Token);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                });

                Assert.IsTrue(
                    failure is OperationCanceledException ||
                    (failure is UHttpException httpEx && httpEx.HttpError.Type == UHttpErrorType.Cancelled),
                    "expected a cancellation, got: " + failure);
                Assert.Less(source.BytesRead, LargeBodyBytes, "the download stopped mid-body");
                Assert.IsFalse(File.Exists(destination), "the destination is not created");
                AssertNoTempSiblings(destination);
                Assert.IsTrue(source.Released, "the body source is released on cancellation");
            }
            finally
            {
                TryDeleteDirectory(RootDirectory(relativePath));
            }
        }

        [Test]
        public void DownloadToTempCacheAsync_NonSuccessStatus_ThrowsHttpErrorWithoutWriting()
        {
            var relativePath = NewRelativePath();
            var destination = Path.Combine(Application.temporaryCachePath, relativePath);

            try
            {
                var transport = new MockTransport(HttpStatusCode.NotFound, body: new byte[] { 1, 2, 3 });
                using var client = CreateClient(transport, maxBufferedBytes: 1024);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() =>
                    client.DownloadToTempCacheAsync("https://example.test/missing.bin", relativePath));

                Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
                Assert.AreEqual(HttpStatusCode.NotFound, ex.HttpError.StatusCode);
                Assert.IsFalse(File.Exists(destination));
            }
            finally
            {
                TryDeleteDirectory(RootDirectory(relativePath));
            }
        }

        [Test]
        public void DownloadToTempCacheAsync_AcceptingIntegrityValidator_ReceivesWholePayloadAndPromotes()
        {
            var expected = PatternBodySource.Generate(4096);
            var relativePath = NewRelativePath();
            byte[] seen = null;
            string writtenPath = null;

            try
            {
                var transport = new MockTransport(HttpStatusCode.OK, body: expected);
                using var client = CreateClient(transport, maxBufferedBytes: 8192);

                AssertAsync.Run(async () =>
                {
                    writtenPath = await client.DownloadToTempCacheAsync(
                        "https://example.test/pack.bin",
                        relativePath,
                        new UnityAtomicWriteOptions
                        {
                            IntegrityValidator = payload =>
                            {
                                seen = payload.ToArray();
                                return true;
                            }
                        });
                });

                Assert.IsNotNull(seen, "the validator was called");
                CollectionAssert.AreEqual(expected, seen, "the validator receives the whole payload");
                CollectionAssert.AreEqual(expected, File.ReadAllBytes(writtenPath));
                AssertNoTempSiblings(writtenPath);
            }
            finally
            {
                TryDeleteDirectory(RootDirectory(relativePath));
            }
        }

        [Test]
        public void DownloadToTempCacheAsync_RejectingIntegrityValidator_ThrowsUHttpExceptionAndKeepsDestination()
        {
            var relativePath = NewRelativePath();
            var destination = Path.Combine(Application.temporaryCachePath, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            File.WriteAllText(destination, "old", Encoding.UTF8);

            try
            {
                var transport = new MockTransport(HttpStatusCode.OK, body: PatternBodySource.Generate(4096));
                using var client = CreateClient(transport, maxBufferedBytes: 8192);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() => client.DownloadToTempCacheAsync(
                    "https://example.test/pack.bin",
                    relativePath,
                    new UnityAtomicWriteOptions { IntegrityValidator = _ => false }));

                Assert.AreEqual(UHttpErrorType.Unknown, ex.HttpError.Type);
                StringAssert.Contains("custom integrity validator rejected payload", ex.HttpError.Message);
                Assert.AreEqual("old", File.ReadAllText(destination, Encoding.UTF8));
                AssertNoTempSiblings(destination);
            }
            finally
            {
                TryDeleteDirectory(RootDirectory(relativePath));
            }
        }

        [Test]
        public void DownloadToTempCacheAsync_IntegrityValidatorWithBodyAboveBufferedCap_ThrowsWithoutCallingValidator()
        {
            var relativePath = NewRelativePath();
            var destination = Path.Combine(Application.temporaryCachePath, relativePath);
            var validatorCalls = 0;

            try
            {
                var transport = new MockTransport(HttpStatusCode.OK, body: PatternBodySource.Generate(4096));
                using var client = CreateClient(transport, maxBufferedBytes: 1024);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() => client.DownloadToTempCacheAsync(
                    "https://example.test/pack.bin",
                    relativePath,
                    new UnityAtomicWriteOptions
                    {
                        IntegrityValidator = _ =>
                        {
                            validatorCalls++;
                            return true;
                        }
                    }));

                Assert.AreEqual(UHttpErrorType.Unknown, ex.HttpError.Type);
                StringAssert.Contains("MaxBufferedResponseBodySize", ex.HttpError.Message);
                Assert.AreEqual(0, validatorCalls, "the validator is not handed a payload above the cap");
                Assert.IsFalse(File.Exists(destination), "the destination is not created");
                AssertNoTempSiblings(destination);
            }
            finally
            {
                TryDeleteDirectory(RootDirectory(relativePath));
            }
        }

        private static UHttpClient CreateClient(IHttpTransport transport, long maxBufferedBytes)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true,
                MaxBufferedResponseBodySize = maxBufferedBytes
            });
        }

        private static string NewRelativePath()
        {
            return Path.Combine("turbohttp-tests", Guid.NewGuid().ToString("N"), "payload.bin");
        }

        private static string RootDirectory(string relativePath)
        {
            return Path.Combine(Application.temporaryCachePath, Path.GetDirectoryName(relativePath));
        }

        private static void AssertNoTempSiblings(string path)
        {
            var directory = Path.GetDirectoryName(path);
            if (!Directory.Exists(directory))
                return;

            var leftovers = Directory.GetFiles(directory, Path.GetFileName(path) + ".tmp-*");
            Assert.AreEqual(0, leftovers.Length, "temp files left behind: " + string.Join(", ", leftovers));
        }

        private static string Sha256Hex(byte[] payload)
        {
            using var sha256 = SHA256.Create();
            var hash = sha256.ComputeHash(payload);
            var sb = new StringBuilder(hash.Length * 2);
            for (var i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("X2"));
            return sb.ToString();
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        private sealed class BodySourceTransport : IHttpTransport
        {
            private readonly IResponseBodySource _body;

            internal BodySourceTransport(IResponseBodySource body)
            {
                _body = body;
            }

            public async Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                await handler.OnResponseStartAsync((int)HttpStatusCode.OK, new HttpHeaders(), _body, context)
                    .ConfigureAwait(false);
            }

            public void Dispose()
            {
            }
        }

        /// <summary>
        /// Generates a deterministic body on demand, so the test transport never holds it, and
        /// records how it was read.
        /// </summary>
        private sealed class PatternBodySource : IResponseBodySource
        {
            private readonly int _length;
            private readonly int _cancelOnRead;
            private readonly CancellationTokenSource _cts;
            private int _position;

            internal PatternBodySource(int length, int cancelOnRead = 0, CancellationTokenSource cts = null)
            {
                _length = length;
                _cancelOnRead = cancelOnRead;
                _cts = cts;
            }

            public int BytesRead => _position;
            public int ReadCalls { get; private set; }
            public int MaxReadRequest { get; private set; }
            public bool Released { get; private set; }
            public long? Length => null;

            public static byte[] Generate(int length)
            {
                var bytes = new byte[length];
                for (var i = 0; i < length; i++)
                    bytes[i] = PatternByte(i);
                return bytes;
            }

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ReadCalls++;
                MaxReadRequest = Math.Max(MaxReadRequest, destination.Length);
                if (_cts != null && ReadCalls == _cancelOnRead)
                    _cts.Cancel();
                ct.ThrowIfCancellationRequested();

                var n = Math.Min(Math.Min(destination.Length, 16 * 1024), _length - _position);
                var span = destination.Span;
                for (var i = 0; i < n; i++)
                    span[i] = PatternByte(_position + i);
                _position += n;
                return new ValueTask<int>(n);
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort() => Released = true;

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) =>
                new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync()
            {
                Released = true;
                return default;
            }

            private static byte PatternByte(int index) => (byte)((index * 31) + 7);
        }
    }
}
