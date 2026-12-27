using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// The <see cref="Stream"/> over an <see cref="ISocketChannel"/>, for every socket mode that has one. It owns
    /// the channel and disposes it.
    /// </summary>
    /// <remarks>
    /// Asynchronous only: the synchronous <c>Read</c> and <c>Write</c> throw <see cref="NotSupportedException"/>.
    /// They could only block a thread on the channel's asynchronous operation, whose completion may need another
    /// one. No pipeline component calls them; the handshake and every read and write of both TLS providers use
    /// the asynchronous overloads.
    /// </remarks>
    internal sealed class SocketChannelStream : Stream
    {
        private const string AsyncOnly =
            "This connection's socket mode supports asynchronous I/O only. Use ReadAsync and WriteAsync.";

        private readonly ISocketChannel _channel;
        private readonly bool _disposeWaits;
        // volatile: CanRead/CanWrite are read from arbitrary threads (e.g. SslStream internals), and must see
        // the disposed state on ARM64 IL2CPP.
        private volatile bool _disposed;

        /// <param name="channel">The channel; the stream owns it.</param>
        /// <param name="disposeWaits">
        /// False: disposal only begins the channel's (<see cref="ISocketChannel.BeginDispose"/>) and never blocks,
        /// for an owner that disposes the stream inside token callbacks. The poll/select channel runs its
        /// caller's continuations on its poll thread, and one that releases the callback's registration there
        /// waits for the callback, so a callback that waits for that thread stalls for the whole bound.
        /// </param>
        public SocketChannelStream(ISocketChannel channel, bool disposeWaits = true)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            _disposeWaits = disposeWaits;
        }

        // ── Stream properties ──────────────────────────────────────────────────

        public override bool CanRead => !_disposed;
        public override bool CanWrite => !_disposed;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        // ── Read and write ─────────────────────────────────────────────────────
        // Not async: the channel's ValueTask is returned as it is, so the adapter allocates nothing (#845).

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            return _channel.ReceiveAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return _channel.ReceiveAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            return _channel.SendAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return _channel.SendAsync(buffer, cancellationToken);
        }

        // Nothing is buffered here, so both flushes have nothing to do.
        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        // ── Unsupported ────────────────────────────────────────────────────────

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException(AsyncOnly);

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException(AsyncOnly);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        // ── Disposal ───────────────────────────────────────────────────────────

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            if (disposing)
            {
                if (_disposeWaits)
                    _channel.Dispose();
                else
                    _channel.BeginDispose();
            }

            base.Dispose(disposing);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SocketChannelStream));
        }
    }
}
