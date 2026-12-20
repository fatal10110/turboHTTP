using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tools.Fuzz
{
    /// <summary>
    /// A read-only view of a stream whose every read returns at most <c>maxRead</c> bytes, so a frame header,
    /// a length field or a status line arrives in several reads as TCP may segment it (#890). The targets take
    /// the size from the first input byte (<see cref="Targets.ReadSize"/>), as h1-chunked-body does.
    /// </summary>
    internal sealed class ReadLimitedStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _maxRead;

        public ReadLimitedStream(Stream inner, int maxRead)
        {
            if (maxRead < 1)
                throw new ArgumentOutOfRangeException(nameof(maxRead), maxRead, "At least one byte per read.");
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _maxRead = maxRead;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, Math.Min(count, _maxRead));

        public override int Read(Span<byte> buffer) =>
            _inner.Read(buffer.Slice(0, Math.Min(buffer.Length, _maxRead)));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, Math.Min(count, _maxRead), cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer.Slice(0, Math.Min(buffer.Length, _maxRead)), cancellationToken);

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
