using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// In-memory stream that records stream calls (#1147, #1149). A read returns bytes of one scripted segment only, as
    /// one TCP segment arrives; behind the last segment it returns 0 (EOF). Every write is recorded as one entry and can
    /// be made to fail. All calls complete synchronously.
    /// </summary>
    internal sealed class FrameIoRecordingStream : Stream
    {
        private readonly Queue<ArraySegment<byte>> _segments = new Queue<ArraySegment<byte>>();

        public FrameIoRecordingStream(params byte[][] segments)
        {
            foreach (var segment in segments)
                _segments.Enqueue(new ArraySegment<byte>(segment));
        }

        /// <summary>The byte count each read asked for, in order.</summary>
        public List<int> ReadRequests { get; } = new List<int>();

        /// <summary>A copy of the bytes of each write, in order.</summary>
        public List<byte[]> Writes { get; } = new List<byte[]>();

        /// <summary>Thrown by reads once the segments are used up; null: EOF.</summary>
        public Exception ReadFailure { get; set; }

        /// <summary>Called before each write with its zero-based index; may throw.</summary>
        public Action<int> OnWrite { get; set; }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>All written bytes, in order.</summary>
        public byte[] WrittenBytes()
        {
            using var all = new MemoryStream();
            foreach (var write in Writes)
                all.Write(write, 0, write.Length);

            return all.ToArray();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ReadRequests.Add(count);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<int>(cancellationToken);

            if (_segments.Count == 0)
                return ReadFailure != null ? Task.FromException<int>(ReadFailure) : Task.FromResult(0);

            var segment = _segments.Dequeue();
            int read = Math.Min(count, segment.Count);
            Buffer.BlockCopy(segment.Array, segment.Offset, buffer, offset, read);
            if (read == segment.Count)
                return Task.FromResult(read);

            // The rest of the segment stays first in line.
            var rest = new ArraySegment<byte>(segment.Array, segment.Offset + read, segment.Count - read);
            var later = _segments.ToArray();
            _segments.Clear();
            _segments.Enqueue(rest);
            foreach (var next in later)
                _segments.Enqueue(next);

            return Task.FromResult(read);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try
            {
                OnWrite?.Invoke(Writes.Count);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }

            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            Writes.Add(copy);
            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
