using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Files;
using TurboHTTP.Testing;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// #1363: FileDownloader and the streaming write behind the Unity download helpers report a checksum
    /// mismatch with one Core type, and a custom integrity check can read the payload as a stream. The Unity
    /// side is driven through <see cref="PathSafety"/>, which needs no engine call, so these tests also run in
    /// the Unity-free harness.
    /// </summary>
    public class SharedDownloadIntegrityTests
    {
        private const string Url = "https://test.com/file.bin";

        private string _root;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _root = TestTempPath.NewDirectory("turbohttp-shared-integrity-");
            _path = Path.Combine(_root, "payload.bin");
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_root, true);
        }

        [Test]
        public void Sha256Mismatch_FileDownloaderAndUnityWrite_AreCaughtAsTheSameCoreType()
        {
            var body = Pattern(100);
            var expected = new string('0', 64);

            var fromFiles = CatchChecksumMismatch(() => CreateDownloader(body).DownloadFileAsync(
                Url, _path, new DownloadOptions { ExpectedSha256 = expected }));
            var fromUnity = CatchChecksumMismatch(() => WriteStreamAsync(
                body, new UnityAtomicWriteOptions { ExpectedSha256Hex = expected }));

            Assert.IsInstanceOf<ChecksumMismatchException>(fromFiles, "existing catch blocks keep working");
            Assert.AreEqual(typeof(UHttpChecksumException), fromUnity.GetType());
            foreach (var ex in new[] { fromFiles, fromUnity })
            {
                Assert.AreEqual(UHttpErrorType.Unknown, ex.HttpError.Type);
                Assert.AreEqual("SHA256", ex.Algorithm);
                Assert.AreEqual(expected, ex.Expected);
                Assert.AreEqual(Sha256Hex(body), ex.Actual.ToLowerInvariant());
                StringAssert.StartsWith("SHA256 checksum mismatch. Expected: " + expected, ex.Message);
            }

            CollectionAssert.IsEmpty(Directory.GetFiles(_root), "nothing is published or left behind");
        }

        [Test]
        public void ChecksumMismatchException_KeepsItsConstructorAndProperties()
        {
            var ex = new ChecksumMismatchException("MD5", "aa", "bb");

            Assert.AreEqual("MD5", ex.Algorithm);
            Assert.AreEqual("aa", ex.Expected);
            Assert.AreEqual("bb", ex.Actual);
            Assert.AreEqual("MD5 checksum mismatch. Expected: aa, Actual: bb", ex.Message);
        }

        [Test]
        public void StreamValidator_ReadsTheStagedFileAboveTheBufferedLimit_ThenPromotes()
        {
            var body = Pattern(StreamingFileWriter.TransferBufferSize * 2 + 3);
            string seenHash = null;
            var publishedDuringValidation = true;
            var writable = true;
            var options = new UnityAtomicWriteOptions
            {
                ExpectedSha256Hex = Sha256Hex(body),
                IntegrityStreamValidator = (stream, token) =>
                {
                    publishedDuringValidation = File.Exists(_path);
                    writable = stream.CanWrite;
                    using (var sha256 = SHA256.Create())
                        seenHash = Hex(sha256.ComputeHash(stream));
                    return Task.FromResult(true);
                }
            };

            // A buffered limit of one byte: the whole-payload delegate would be refused.
            AssertAsync.Run(() => WriteStreamAsync(body, options, maxValidatorPayloadBytes: 1));

            Assert.AreEqual(Sha256Hex(body), seenHash);
            Assert.IsFalse(publishedDuringValidation, "the check runs before the file is published");
            Assert.IsFalse(writable);
            CollectionAssert.AreEqual(body, File.ReadAllBytes(_path));
            Assert.AreEqual(1, Directory.GetFiles(_root).Length, "no temp sibling is left");
        }

        [Test]
        public void StreamValidator_Rejects_KeepsTheDestinationAndSkipsTheBufferedValidator()
        {
            File.WriteAllText(_path, "old");
            var bufferedCalls = 0;
            var options = new UnityAtomicWriteOptions
            {
                IntegrityStreamValidator = (stream, token) => Task.FromResult(false),
                IntegrityValidator = payload =>
                {
                    bufferedCalls++;
                    return true;
                }
            };

            var ex = AssertAsync.ThrowsAsync<UHttpException>(() => WriteStreamAsync(Pattern(10), options));

            Assert.AreEqual(UHttpErrorType.Unknown, ex.HttpError.Type);
            StringAssert.Contains("custom integrity stream validator rejected payload", ex.Message);
            Assert.AreEqual(0, bufferedCalls);
            AssertOnlyOldDestination();
        }

        [Test]
        public void StreamValidator_Throws_FailsTheWriteAndKeepsTheDestination()
        {
            File.WriteAllText(_path, "old");
            var options = new UnityAtomicWriteOptions
            {
                IntegrityStreamValidator = (stream, token) => throw new InvalidDataException("bad signature")
            };

            var ex = AssertAsync.ThrowsAsync<InvalidDataException>(() => WriteStreamAsync(Pattern(10), options));

            Assert.AreEqual("bad signature", ex.Message);
            AssertOnlyOldDestination();
        }

        [Test]
        public void StreamValidator_CancelledDuringTheCheck_DoesNotPublish()
        {
            File.WriteAllText(_path, "old");
            using var cts = new CancellationTokenSource();
            var options = new UnityAtomicWriteOptions
            {
                IntegrityStreamValidator = (stream, token) =>
                {
                    cts.Cancel();
                    Assert.IsTrue(token.IsCancellationRequested, "the validator gets the write's token");
                    return Task.FromResult(true);
                }
            };

            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(() =>
                WriteStreamAsync(Pattern(10), options, cancellationToken: cts.Token));

            AssertOnlyOldDestination();
        }

        [Test]
        public void StreamValidator_BufferedWrite_ReadsThePayloadBeforeAnythingIsWritten()
        {
            var body = Pattern(64);
            byte[] seen = null;
            var filesDuringValidation = -1;
            var accept = true;
            var options = new UnityAtomicWriteOptions
            {
                IntegrityStreamValidator = async (stream, token) =>
                {
                    filesDuringValidation = Directory.GetFiles(_root).Length;
                    var copy = new MemoryStream();
                    await stream.CopyToAsync(copy, 16, token);
                    seen = copy.ToArray();
                    return accept;
                }
            };

            // A slice: the stream must show the payload only, not its backing array.
            var payload = new ReadOnlyMemory<byte>(body, 8, 40);
            AssertAsync.Run(() => PathSafety.WriteAtomicAsync(_path, payload, options, CancellationToken.None));

            CollectionAssert.AreEqual(payload.ToArray(), seen);
            Assert.AreEqual(0, filesDuringValidation);
            CollectionAssert.AreEqual(payload.ToArray(), File.ReadAllBytes(_path));

            accept = false;
            var ex = AssertAsync.ThrowsAsync<InvalidOperationException>(() =>
                PathSafety.WriteAtomicAsync(_path, new byte[] { 1 }, options, CancellationToken.None));
            StringAssert.Contains("custom integrity stream validator rejected payload", ex.Message);
            CollectionAssert.AreEqual(payload.ToArray(), File.ReadAllBytes(_path), "the destination is untouched");
        }

        private static UHttpChecksumException CatchChecksumMismatch(Func<Task> download)
        {
            return AssertAsync.ThrowsInstanceOfAsync<UHttpChecksumException>(download);
        }

        private async Task WriteStreamAsync(
            byte[] body,
            UnityAtomicWriteOptions options,
            long maxValidatorPayloadBytes = 0,
            CancellationToken cancellationToken = default)
        {
            using (var source = new MemoryStream(body, writable: false))
            {
                await PathSafety.WriteAtomicFromStreamAsync(
                    _root, _path, source, options, maxValidatorPayloadBytes, cancellationToken);
            }
        }

        private void AssertOnlyOldDestination()
        {
            Assert.AreEqual("old", File.ReadAllText(_path));
            Assert.AreEqual(1, Directory.GetFiles(_root).Length, "the temp file is deleted");
        }

        private static FileDownloader CreateDownloader(byte[] body)
        {
            return new FileDownloader(new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(HttpStatusCode.OK, new HttpHeaders(), body)
            }));
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * 31);
            return bytes;
        }

        private static string Sha256Hex(byte[] data)
        {
            using (var sha256 = SHA256.Create())
                return Hex(sha256.ComputeHash(data));
        }

        private static string Hex(byte[] hash)
        {
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
