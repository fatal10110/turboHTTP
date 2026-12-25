using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// Stream decorator that can hold one chosen write until the test releases it, so a test can
    /// cancel a request while a frame is half written. Like a socket write, a held write honours the
    /// cancellation token it was called with: cancelling that token fails the write without writing
    /// its bytes. It can also signal when a read starts after a given byte count. Reads, flushes and
    /// all other writes pass straight through.
    /// </summary>
    internal sealed class GatedWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly object _gate = new object();
        private Func<int, bool> _blockPredicate;
        private TaskCompletionSource<bool> _blocked;
        private TaskCompletionSource<bool> _release;
        private bool _holdUntilReleased;
        private bool _holdAfterWrite;
        private long _bytesRead;
        private long _readWaitThreshold;
        private TaskCompletionSource<bool> _readWaiter;

        public GatedWriteStream(Stream inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        /// <summary>
        /// Holds the first subsequent write for which <paramref name="predicate"/> (called with the
        /// write's byte count, in write order) returns true. Returns a task that completes once that
        /// write is held.
        /// </summary>
        public Task BlockWrite(Func<int, bool> predicate) => BlockWrite(predicate, holdUntilReleased: false);

        /// <summary>
        /// Like <see cref="BlockWrite(Func{int, bool})"/>. With <paramref name="holdUntilReleased"/>
        /// the held write ignores its cancellation token and the disposal of this stream, as a real
        /// socket write may: only <see cref="Release"/> ends it.
        /// </summary>
        public Task BlockWrite(Func<int, bool> predicate, bool holdUntilReleased)
        {
            lock (_gate)
            {
                _blockPredicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
                _holdUntilReleased = holdUntilReleased;
                _holdAfterWrite = false;
                _blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _blocked.Task;
            }
        }

        /// <summary>
        /// Holds the return of the first subsequent write for which <paramref name="predicate"/> returns true,
        /// after its bytes reached the peer: the peer can answer the frame while its writer is still inside the
        /// call. Only <see cref="Release"/> or the disposal of this stream ends the hold. Returns a task that
        /// completes once the bytes were written.
        /// </summary>
        public Task HoldAfterWrite(Func<int, bool> predicate)
        {
            lock (_gate)
            {
                var held = BlockWrite(predicate, holdUntilReleased: false);
                _holdAfterWrite = true;
                return held;
            }
        }

        /// <summary>
        /// Returns a task that completes once a read is started after at least
        /// <paramref name="totalBytes"/> bytes have been read through this stream in total. A frame
        /// reader that reads exact lengths starts its next read only after it has handled the
        /// previous frame, so this proves the frames that end at <paramref name="totalBytes"/> were
        /// processed.
        /// </summary>
        public Task WaitForReadStartedAfter(long totalBytes)
        {
            lock (_gate)
            {
                _readWaitThreshold = totalBytes;
                _readWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _readWaiter.Task;
            }
        }

        /// <summary>Lets the held write (if any) proceed.</summary>
        public void Release()
        {
            TaskCompletionSource<bool> release;
            lock (_gate)
                release = _release;
            release?.TrySetResult(true);
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanWrite => _inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            OnReadStarting();
            int read = _inner.Read(buffer, offset, count);
            Interlocked.Add(ref _bytesRead, read);
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            OnReadStarting();
            int read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _bytesRead, read);
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteGatedAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => WriteGatedAsync(buffer, cancellationToken);

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                bool holdUntilReleased;
                lock (_gate)
                    holdUntilReleased = _holdUntilReleased;
                if (!holdUntilReleased)
                    Release();
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void OnReadStarting()
        {
            TaskCompletionSource<bool> waiter = null;
            lock (_gate)
            {
                if (_readWaiter != null && Interlocked.Read(ref _bytesRead) >= _readWaitThreshold)
                {
                    waiter = _readWaiter;
                    _readWaiter = null;
                }
            }

            waiter?.TrySetResult(true);
        }

        private async ValueTask WriteGatedAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> release = null;
            TaskCompletionSource<bool> written = null;
            bool holdUntilReleased = false;
            lock (_gate)
            {
                if (_blockPredicate != null && _blockPredicate(buffer.Length))
                {
                    _blockPredicate = null;
                    release = _release;
                    holdUntilReleased = _holdUntilReleased;
                    if (_holdAfterWrite)
                        written = _blocked;
                    else
                        _blocked.TrySetResult(true);
                }
            }

            if (written != null)
            {
                await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                written.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return;
            }

            if (release != null && holdUntilReleased)
            {
                await release.Task.ConfigureAwait(false);
            }
            else if (release != null)
            {
                using (cancellationToken.Register(() => release.TrySetCanceled()))
                {
                    await release.Task.ConfigureAwait(false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }
}
