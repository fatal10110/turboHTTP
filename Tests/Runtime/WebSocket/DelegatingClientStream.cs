using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The client's end of an <see cref="InMemoryWebSocketPeer"/> passed through unchanged; a test overrides the calls it
    /// needs to observe or script. Only the array overloads, which the connection uses, reach the inner stream.
    /// </summary>
    internal abstract class DelegatingClientStream : Stream
    {
        private readonly Stream _inner;
        private int _disposed;

        protected DelegatingClientStream(Stream inner) => _inner = inner;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Volatile.Write(ref _disposed, 1);
            if (disposing)
                _inner.Dispose();

            base.Dispose(disposing);
        }
    }
}
