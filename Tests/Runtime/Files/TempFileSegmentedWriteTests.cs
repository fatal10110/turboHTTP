using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Core;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// #954: a segmented body goes to the temp file segment by segment, from the body's own memory, never through
    /// one array for the whole body.
    /// </summary>
    [TestFixture]
    public class TempFileSegmentedWriteTests
    {
        private const int SegmentSize = 16 * 1024;

        [Test]
        public void SegmentedBody_IsWrittenFromItsOwnSegments()
        {
            var bytes = CreateBody(3 * SegmentSize + 100);
            var destination = new RecordingStream();

            // The two equal cuts put an empty segment in the middle.
            var body = SegmentedBody.Cut(bytes, SegmentSize, 2 * SegmentSize, 2 * SegmentSize, 3 * SegmentSize);
            UnityTempFileManager.WriteSegmentsAsync(destination, body, CancellationToken.None).GetAwaiter().GetResult();

            Assert.AreEqual(4, destination.Writes.Count, "one write per non-empty segment");
            var offset = 0;
            foreach (var write in destination.Writes)
            {
                Assert.AreSame(bytes, write.Array, "the segment's own array is written, not a copy");
                Assert.AreEqual(offset, write.Offset);
                Assert.LessOrEqual(write.Count, SegmentSize);
                offset += write.Count;
            }

            Assert.AreEqual(bytes.Length, offset);
        }

        [Test]
        public void CanceledBetweenSegments_StopsWriting()
        {
            using (var cancellation = new CancellationTokenSource())
            {
                var destination = new RecordingStream { AfterWrite = cancellation.Cancel };
                var body = SegmentedBody.CutEvery(CreateBody(4 * SegmentSize), SegmentSize);

                Assert.Catch<OperationCanceledException>(() => UnityTempFileManager
                    .WriteSegmentsAsync(destination, body, cancellation.Token).GetAwaiter().GetResult());
                Assert.AreEqual(1, destination.Writes.Count);
            }
        }

        [Test]
        public void SegmentedBody_FileHoldsTheWholeBody()
        {
            var bytes = CreateBody(5 * SegmentSize + 7);
            AssertFileContent(bytes, (manager, path) => manager.WriteBytesAsync(
                path,
                SegmentedBody.CutEvery(bytes, SegmentSize),
                CancellationToken.None));
        }

        [Test]
        public void ContiguousAndEmptyPayloads_AreWritten()
        {
            var bytes = CreateBody(SegmentSize + 1);
            AssertFileContent(bytes, (manager, path) => manager.WriteBytesAsync(path, bytes, CancellationToken.None));
            AssertFileContent(Array.Empty<byte>(), (manager, path) => manager.WriteBytesAsync(
                path,
                ReadOnlySequence<byte>.Empty,
                CancellationToken.None));
        }

        private static void AssertFileContent(byte[] expected, Func<UnityTempFileManager, string, Task> write)
        {
            var directory = Path.Combine(Path.GetTempPath(), "turbohttp-segmented-write", Guid.NewGuid().ToString("N"));
            var path = Path.Combine(directory, "body.bin");
            try
            {
                write(new UnityTempFileManager(), path).GetAwaiter().GetResult();
                CollectionAssert.AreEqual(expected, File.ReadAllBytes(path));
            }
            finally
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
            }
        }

        private static byte[] CreateBody(int length)
        {
            var bytes = new byte[length];
            for (var i = 0; i < length; i++)
                bytes[i] = (byte)(i * 31 + (i >> 8));
            return bytes;
        }

        private sealed class RecordingStream : Stream
        {
            internal List<ArraySegment<byte>> Writes { get; } = new List<ArraySegment<byte>>();

            internal Action AfterWrite { get; set; }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new ValueTask(Task.FromCanceled(cancellationToken));

                Assert.IsTrue(MemoryMarshal.TryGetArray(buffer, out var segment));
                Writes.Add(segment);
                AfterWrite?.Invoke();
                return default;
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
