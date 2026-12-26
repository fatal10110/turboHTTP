using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// A proxy connection's stream while CONNECT replies are read from it in blocks (#625): a reader gives
    /// the bytes it read past its message back with <see cref="Unread"/>, and every later read serves them
    /// before the inner stream, in wire order. Everything else passes straight through.
    /// <para>
    /// Reads and <see cref="Unread"/> belong to one reader at a time, as on any stream; a concurrent writer
    /// (a TLS or WebSocket session on top) never touches the unread bytes. The bytes are a plain array, not
    /// a pooled one, so an abandoned read or a late <see cref="Stream.Dispose()"/> has nothing to return.
    /// </para>
    /// </summary>
    internal sealed class ReadAheadStream : Stream, IAbandonedIoSettleTimeout
    {
        private readonly Stream _inner;
        private byte[] _unread = Array.Empty<byte>();
        private int _unreadOffset;
        private int _disposed;

        /// <summary>Wraps <paramref name="inner"/>; disposing this stream disposes it.</summary>
        internal ReadAheadStream(Stream inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        /// <summary>
        /// The stream for the next owner of the connection: this one while it holds unread bytes, else the
        /// inner stream, so the usual case (nothing arrived behind the reply) adds no layer to the tunnel.
        /// </summary>
        internal Stream Remaining => HasUnread ? this : _inner;

        TimeSpan? IAbandonedIoSettleTimeout.SettleTimeout => AbandonedSocketIo.SettleTimeoutOf(_inner);

        private bool HasUnread => _unreadOffset < _unread.Length;

        /// <summary>Puts <paramref name="bytes"/>, the last bytes read, back in front of the stream (copied).</summary>
        internal void Unread(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return;

            var rest = new ReadOnlySpan<byte>(_unread, _unreadOffset, _unread.Length - _unreadOffset);
            var combined = new byte[bytes.Length + rest.Length];
            bytes.CopyTo(combined);
            rest.CopyTo(new Span<byte>(combined, bytes.Length, rest.Length));
            _unread = combined;
            _unreadOffset = 0;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner.CanWrite;
        public override bool CanTimeout => _inner.CanTimeout;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int ReadTimeout
        {
            get => _inner.ReadTimeout;
            set => _inner.ReadTimeout = value;
        }

        public override int WriteTimeout
        {
            get => _inner.WriteTimeout;
            set => _inner.WriteTimeout = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            TryServeUnread(new Span<byte>(buffer, offset, count), out var served)
                ? served
                : _inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<int>(cancellationToken);

            return TryServeUnread(new Span<byte>(buffer, offset, count), out var served)
                ? Task.FromResult(served)
                : _inner.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
                return new ValueTask<int>(Task.FromCanceled<int>(cancellationToken));

            return TryServeUnread(buffer.Span, out var served)
                ? new ValueTask<int>(served)
                : _inner.ReadAsync(buffer, cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(buffer, cancellationToken);

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Volatile.Write(ref _disposed, 1);
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        // While bytes are unread the inner stream is not touched, not even for an empty destination: a
        // zero-byte read asks whether data is ready, and it is. After Dispose the inner stream answers.
        private bool TryServeUnread(Span<byte> destination, out int served)
        {
            served = 0;
            if (!HasUnread || Volatile.Read(ref _disposed) != 0)
                return false;

            served = Math.Min(destination.Length, _unread.Length - _unreadOffset);
            new ReadOnlySpan<byte>(_unread, _unreadOffset, served).CopyTo(destination);
            _unreadOffset += served;
            if (!HasUnread)
            {
                _unread = Array.Empty<byte>();
                _unreadOffset = 0;
            }

            return true;
        }
    }
}
