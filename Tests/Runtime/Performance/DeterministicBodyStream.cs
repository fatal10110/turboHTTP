using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// A request body source that copies a fixed payload and completes every read synchronously without
    /// allocating, so an upload allocation gate measures only the transport (Phase 22a.6). Engine-free: the
    /// Unity gates and the .NET harness share it.
    /// </summary>
    internal sealed class DeterministicBodyStream : Stream
    {
        private readonly byte[] _payload;
        private int _offset;
        private bool _disposed;

        internal DeterministicBodyStream(byte[] payload)
        {
            _payload = payload ?? throw new ArgumentNullException(nameof(payload));
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _payload.Length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if (_disposed)
                throw new ObjectDisposedException(nameof(DeterministicBodyStream));

            return ReadCore(buffer.AsMemory(offset, count).Span);
        }

        public override int Read(Span<byte> buffer)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DeterministicBodyStream));

            return ReadCore(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Read(buffer, offset, count));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<int>(ReadCore(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush()
        {
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }

        private int ReadCore(Span<byte> destination)
        {
            if (_offset >= _payload.Length)
                return 0;

            var count = Math.Min(destination.Length, _payload.Length - _offset);
            new ReadOnlySpan<byte>(_payload, _offset, count).CopyTo(destination);
            _offset += count;
            return count;
        }
    }
}
