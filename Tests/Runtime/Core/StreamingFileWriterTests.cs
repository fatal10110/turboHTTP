using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// <see cref="StreamingFileWriter"/> copies in reads of at most its transfer buffer size, also when the
    /// shared pool hands out a larger array, and leaves a partial file to the caller (#1003). Its observer sees
    /// each chunk before and after the write and can refuse it (#1363).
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

        [Test]
        public void CopyAsync_AppendsAtTheDestinationPositionAndReportsEachChunkAroundItsWrite()
        {
            var body = Pattern(StreamingFileWriter.TransferBufferSize + 5);
            using var source = new RecordingStream(body, failAfterReads: int.MaxValue);
            using var destination = new MemoryStream();
            destination.WriteByte(0xEE);
            var observer = new RecordingObserver(destination, refuseChunk: int.MaxValue);
            long written = 0;

            AssertAsync.Run(async () =>
                written = await StreamingFileWriter.CopyAsync(source, destination, observer, CancellationToken.None));

            Assert.AreEqual(body.Length, written);
            Assert.AreEqual(body.Length + 1, destination.Length, "the copy starts at the current position");
            CollectionAssert.AreEqual(body, observer.Seen.ToArray());
            CollectionAssert.AreEqual(
                new long[]
                {
                    1,
                    1 + StreamingFileWriter.TransferBufferSize,
                    1 + StreamingFileWriter.TransferBufferSize,
                    1 + body.Length
                },
                observer.DestinationLengths,
                "each chunk is announced before its write and reported after it");
        }

        [Test]
        public void CopyAsync_ObserverRefusesAChunk_StopsWithThatChunkUnwritten()
        {
            using var source = new RecordingStream(
                Pattern(StreamingFileWriter.TransferBufferSize * 3),
                failAfterReads: int.MaxValue);
            using var destination = new MemoryStream();
            var observer = new RecordingObserver(destination, refuseChunk: 1);

            var ex = AssertAsync.ThrowsAsync<InvalidOperationException>(() =>
                StreamingFileWriter.CopyAsync(source, destination, observer, CancellationToken.None));

            Assert.AreEqual("refused", ex.Message);
            Assert.AreEqual(StreamingFileWriter.TransferBufferSize, destination.Length);
            Assert.AreEqual(StreamingFileWriter.TransferBufferSize, observer.Seen.Length);
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * 31);
            return bytes;
        }

        private sealed class RecordingObserver : IStreamingCopyObserver
        {
            private readonly Stream _destination;
            private readonly int _refuseChunk;
            private int _chunks;

            public RecordingObserver(Stream destination, int refuseChunk)
            {
                _destination = destination;
                _refuseChunk = refuseChunk;
            }

            public MemoryStream Seen { get; } = new MemoryStream();

            public List<long> DestinationLengths { get; } = new List<long>();

            public void BeforeWrite(int count)
            {
                DestinationLengths.Add(_destination.Length);
                if (_chunks++ == _refuseChunk)
                    throw new InvalidOperationException("refused");
            }

            public void AfterWrite(byte[] buffer, int count)
            {
                DestinationLengths.Add(_destination.Length);
                Seen.Write(buffer, 0, count);
            }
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
