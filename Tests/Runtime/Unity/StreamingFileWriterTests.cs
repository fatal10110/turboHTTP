using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="StreamingFileWriter"/> copies in reads of at most its transfer buffer size, also when the
    /// shared pool hands out a larger array, and leaves a partial file to the caller (#1003, #978).
    /// </summary>
    [TestFixture]
    public class StreamingFileWriterTests
    {
        private string _root;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _root = TestTempPath.NewDirectory("turbohttp-stream-writer-");
            _path = Path.Combine(_root, "payload.bin");
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_root, true);
        }

        [Test]
        public void CopyToNewFileAsync_WritesAndHashesTheBodyInBoundedReads()
        {
            var body = Pattern(StreamingFileWriter.TransferBufferSize * 3 + 17);
            using var source = new RecordingStream(body, failAfterReads: int.MaxValue);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha256 = SHA256.Create();
            long written = 0;

            AssertAsync.Run(async () =>
                written = await StreamingFileWriter.CopyToNewFileAsync(source, _path, hash, CancellationToken.None));

            Assert.AreEqual(body.Length, written);
            CollectionAssert.AreEqual(body, File.ReadAllBytes(_path));
            CollectionAssert.AreEqual(sha256.ComputeHash(body), hash.GetHashAndReset());
            Assert.AreEqual(StreamingFileWriter.TransferBufferSize, source.LargestRead);
        }

        [Test]
        public void CopyToNewFileAsync_SourceFails_ThrowsAndLeavesThePartialFile()
        {
            var body = Pattern(StreamingFileWriter.TransferBufferSize * 2);
            using var source = new RecordingStream(body, failAfterReads: 1);

            AssertAsync.ThrowsAsync<IOException>(() =>
                StreamingFileWriter.CopyToNewFileAsync(source, _path, null, CancellationToken.None));

            Assert.AreEqual(StreamingFileWriter.TransferBufferSize, new FileInfo(_path).Length);
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * 31);
            return bytes;
        }

        private sealed class RecordingStream : MemoryStream
        {
            private readonly int _failAfterReads;
            private int _reads;

            public RecordingStream(byte[] body, int failAfterReads)
                : base(body, writable: false)
            {
                _failAfterReads = failAfterReads;
            }

            public int LargestRead { get; private set; }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_reads++ >= _failAfterReads)
                    throw new IOException("connection reset");

                LargestRead = Math.Max(LargestRead, buffer.Length);
                return base.ReadAsync(buffer, cancellationToken);
            }
        }
    }
}
