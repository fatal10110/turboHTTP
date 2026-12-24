using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>Forward-only read stream over a streaming response body. Not seekable or writable; owned by its <see cref="UHttpStreamingResponse"/>. One reader at a time.</summary>
    public sealed class ResponseBodyStream : Stream
    {
        private const int MaxSpanReadBytes = 64 * 1024;

        private readonly UHttpStreamingResponse _owner;
        private long _bytesRead;
        private int _disposed;
        private int _endOfStreamReached;

        internal ResponseBodyStream(UHttpStreamingResponse owner)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        }

        /// <inheritdoc/>
        public override bool CanRead => Volatile.Read(ref _disposed) == 0 && !_owner.IsDisposed;

        /// <inheritdoc/>
        public override bool CanSeek => false;

        /// <inheritdoc/>
        public override bool CanWrite => false;

        /// <inheritdoc/>
        public override long Length
        {
            get
            {
                ThrowIfDisposed();

                var length = _owner.BodyLength;
                if (!length.HasValue)
                    throw new NotSupportedException("Response body length is not known.");

                return length.Value;
            }
        }

        /// <inheritdoc/>
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override void Flush()
        {
            ThrowIfDisposed();
        }

        /// <inheritdoc/>
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        /// <summary>
        /// Reads synchronously: blocks the calling thread until body bytes arrive, with no
        /// cancellation. Synchronous reads belong on worker threads; on Unity's main thread use
        /// <see cref="ReadAsync(Memory{byte}, CancellationToken)"/>. When a
        /// <see cref="SynchronizationContext"/> (or a non-default <see cref="TaskScheduler"/>) is
        /// current, the read runs on the thread pool before this thread blocks, so no continuation
        /// of the body source is posted to the blocked context (#555).
        /// </summary>
        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateReadArguments(buffer, offset, count);
            return ReadSynchronously(new Memory<byte>(buffer, offset, count));
        }

        /// <summary>
        /// Reads synchronously into <paramref name="buffer"/>, at most 64 KiB per call, through a pooled
        /// buffer. Same blocking rules as <see cref="Read(byte[], int, int)"/>: synchronous reads belong
        /// on worker threads.
        /// </summary>
        public override int Read(Span<byte> buffer)
        {
            ThrowIfDisposed();
            if (buffer.IsEmpty)
                return 0;

            // A span cannot cross the asynchronous read, so the bytes land in a pooled array first. The
            // read has completed (or failed) when ReadSynchronously returns, so the array is returned once.
            var rented = ByteArrayPool.Rent(Math.Min(buffer.Length, MaxSpanReadBytes));
            try
            {
                int read = ReadSynchronously(new Memory<byte>(rented, 0, Math.Min(buffer.Length, rented.Length)));
                new ReadOnlySpan<byte>(rented, 0, read).CopyTo(buffer);
                return read;
            }
            finally
            {
                ByteArrayPool.Return(rented);
            }
        }

        /// <inheritdoc/>
        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            ValidateReadArguments(buffer, offset, count);
            ThrowIfDisposed();
            return ReadCoreAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        /// <inheritdoc/>
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return ReadCoreAsync(buffer, cancellationToken);
        }

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                DisposeStreamCore();

            base.Dispose(disposing);
        }

        /// <inheritdoc/>
        public override ValueTask DisposeAsync()
        {
            DisposeStreamCore();
            GC.SuppressFinalize(this);
            return base.DisposeAsync();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0 || _owner.IsDisposed)
                throw new ObjectDisposedException(nameof(ResponseBodyStream));
        }

        internal bool HasReachedEndOfStream => Volatile.Read(ref _endOfStreamReached) != 0;

        /// <summary>
        /// The synchronous <see cref="Stream.Read(byte[], int, int)"/> bridge (#181), the one place this
        /// stream blocks on its asynchronous read. With a <see cref="SynchronizationContext"/> or a
        /// non-default <see cref="TaskScheduler"/> current (Unity's main thread), a body source that
        /// awaits without ConfigureAwait(false) would post its continuation to the context this thread
        /// is about to block, and deadlock; the read is started on the thread pool instead (#555).
        /// </summary>
        private int ReadSynchronously(Memory<byte> buffer)
        {
            ThrowIfDisposed();
            ValueTask<int> pending = SynchronizationContext.Current == null && TaskScheduler.Current == TaskScheduler.Default
                ? ReadCoreAsync(buffer, CancellationToken.None)
                : new ValueTask<int>(Task.Run(() => ReadCoreAsync(buffer, CancellationToken.None).AsTask()));
            return pending.GetAwaiter().GetResult();
        }

        private ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.IsEmpty)
                return new ValueTask<int>(0);

            var pending = _owner.ReadBodyAsync(buffer, cancellationToken);
            if (pending.IsCompletedSuccessfully)
                return new ValueTask<int>(ObserveReadResult(pending.Result));

            return AwaitReadCoreAsync(pending);
        }

        private async ValueTask<int> AwaitReadCoreAsync(ValueTask<int> pending)
        {
            return ObserveReadResult(await pending.ConfigureAwait(false));
        }

        private int ObserveReadResult(int read)
        {
            if (read <= 0)
            {
                MarkEndOfStream();
                return 0;
            }

            if (_owner.BodyLength.HasValue)
            {
                var totalRead = Interlocked.Add(ref _bytesRead, read);
                if (totalRead >= _owner.BodyLength.Value)
                    MarkEndOfStream();
            }

            return read;
        }

        private void MarkEndOfStream()
        {
            if (Interlocked.Exchange(ref _endOfStreamReached, 1) == 0)
                _owner.StopElapsedTime();
        }

        private void DisposeStreamCore()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (Volatile.Read(ref _endOfStreamReached) == 0)
                _owner.AbortBody();
        }

        private static void ValidateReadArguments(byte[] buffer, int offset, int count)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if ((uint)offset > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(offset));
            if ((uint)count > buffer.Length - offset)
                throw new ArgumentOutOfRangeException(nameof(count));
        }
    }
}
