using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    internal readonly struct ObservedResponseBodyCompletion
    {
        internal ObservedResponseBodyCompletion(
            long totalBytesObserved,
            bool completedNaturally,
            bool aborted,
            Exception error)
        {
            TotalBytesObserved = totalBytesObserved;
            CompletedNaturally = completedNaturally;
            Aborted = aborted;
            Error = error;
        }

        internal long TotalBytesObserved { get; }
        internal bool CompletedNaturally { get; }
        internal bool Aborted { get; }
        internal Exception Error { get; }
    }

    /// <summary>
    /// Forwards the inner body unchanged and reports the bytes read and the completion to the Logging, Metrics
    /// and Monitor handlers. It is a <see cref="IPassThroughResponseBodySource"/>: an observe-only plugin may
    /// forward it without <c>MutateResponses</c> (#1235), so it must never change what a reader sees.
    /// </summary>
    internal sealed class ObservedResponseBodySource : IResponseBodySource, IPassThroughResponseBodySource
    {
        private readonly IResponseBodySource _inner;
        private readonly Action<ReadOnlyMemory<byte>> _onChunkRead;
        private readonly Action<ObservedResponseBodyCompletion> _onDispose;
        private readonly Action _onAbort;

        // Serialises the chunk and dispose callbacks (#1062). The handlers' callbacks share pooled capture and
        // preview buffers that the dispose callback returns, so a chunk callback must never run while (or
        // after) the dispose callback runs: a chunk callback checks _disposed under this lock and is skipped
        // once disposal started, and the dispose callback takes the lock, so it waits for a chunk callback
        // already in flight. Nothing is awaited while it is held.
        private readonly object _callbackLock = new object();

        private long _totalBytesObserved;
        private int _completedNaturally;
        private int _aborted;
        private Exception _error;
        private int _disposed;

        internal ObservedResponseBodySource(
            IResponseBodySource inner,
            Action<ReadOnlyMemory<byte>> onChunkRead,
            Action<ObservedResponseBodyCompletion> onDispose,
            Action onAbort = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _onChunkRead = onChunkRead;
            _onDispose = onDispose;
            _onAbort = onAbort;
        }

        public long? Length => _inner.Length;

        IResponseBodySource IPassThroughResponseBodySource.Inner => _inner;

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            ThrowIfDisposed();
            return _inner.TryGetBufferedData(out data);
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            ThrowIfDisposed();

            if (!_inner.TryDetachBufferedBody(out body))
                return false;

            ObserveDetachedBody(body.Sequence);
            Volatile.Write(ref _completedNaturally, 1);
            CompleteObservation();
            return true;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ThrowIfDisposed();

            try
            {
                var read = await _inner.ReadAsync(destination, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    Volatile.Write(ref _completedNaturally, 1);
                    return 0;
                }

                Interlocked.Add(ref _totalBytesObserved, read);
                InvokeChunkCallback(destination.Slice(0, read));
                return read;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Interlocked.CompareExchange(ref _error, ex, null);
                Abort();
                throw;
            }
        }

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            ThrowIfDisposed();

            byte[] rented = null;
            try
            {
                rented = ByteArrayPool.Rent(16 * 1024);
                while (await ReadAsync(rented, ct).ConfigureAwait(false) != 0)
                {
                }
            }
            finally
            {
                if (rented != null)
                    ByteArrayPool.Return(rented);
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) != 0)
                return;

            try
            {
                _inner.Abort();
            }
            finally
            {
                InvokeAbortCallback();
            }
        }

        public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            ThrowIfDisposed();

            try
            {
                return await _inner.GetTrailersAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Interlocked.CompareExchange(ref _error, ex, null);
                Abort();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _error, ex, null);
                throw;
            }
            finally
            {
                InvokeDisposeCallback();
            }
        }

        private void ObserveDetachedBody(ReadOnlySequence<byte> body)
        {
            if (body.IsEmpty)
                return;

            foreach (var segment in body)
            {
                if (segment.IsEmpty)
                    continue;

                Interlocked.Add(ref _totalBytesObserved, segment.Length);
                InvokeChunkCallback(segment);
            }
        }

        private void CompleteObservation()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            InvokeDisposeCallback();
        }

        private void InvokeChunkCallback(ReadOnlyMemory<byte> chunk)
        {
            var onChunkRead = _onChunkRead;
            if (onChunkRead == null)
                return;

            lock (_callbackLock)
            {
                // Disposal started (DisposeAsync or a detached body's completion): the dispose callback may
                // already have returned the buffers this callback writes into (#1062).
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                onChunkRead(chunk);
            }
        }

        // Runs once, on the first Abort. A dropped streamed response reaches Abort from its finalizer
        // (UHttpStreamingResponse.AbortDroppedBody, #583) and never disposes this source, so an observer
        // holding shared state (the Monitor's in-flight capture reservation, #1055) releases it here. It may
        // run on the finalizer thread, so it must not throw.
        private void InvokeAbortCallback()
        {
            var onAbort = _onAbort;
            if (onAbort == null)
                return;

            try
            {
                onAbort();
            }
            catch (Exception)
            {
                // An observer must never change the abort outcome, and an exception on the finalizer thread
                // would end the process.
            }
        }

        private void InvokeDisposeCallback()
        {
            var onDispose = _onDispose;
            if (onDispose == null)
                return;

            // Waits for a chunk callback in flight; later chunk callbacks see _disposed and are skipped.
            lock (_callbackLock)
            {
                try
                {
                    onDispose(new ObservedResponseBodyCompletion(
                        Interlocked.Read(ref _totalBytesObserved),
                        Volatile.Read(ref _completedNaturally) != 0,
                        Volatile.Read(ref _aborted) != 0,
                        Volatile.Read(ref _error)));
                }
                catch (Exception)
                {
                    // An observer must never change the dispose outcome the caller sees (#1053): the body is
                    // already released, and Metrics/Monitor record their own failures.
                }
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ObservedResponseBodySource));
        }
    }
}
