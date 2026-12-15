using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http2
{
    internal enum Http2ResponseBodyEnqueueResult
    {
        Accepted,
        BufferFull,
        Aborted
    }

    internal struct Http2ResponseBodyChunk
    {
        public byte[] Buffer;
        public int Length;
        public int FlowControlledLength;
    }

    internal sealed class Http2ResponseBodySource : IResponseBodySource
    {
        private const int TerminalStateActive = 0;
        private const int TerminalStateCompleted = 1;
        private const int TerminalStateFaulted = 2;
        private const int TerminalStateAborted = 3;
        private const int TerminalStateDetached = 4;

        private readonly Http2Connection _connection;
        private readonly Http2Stream _stream;
        private readonly SingleReaderChannel<Http2ResponseBodyChunk> _queue;
        private readonly object _cleanupGate = new object();
        private readonly object _currentChunkGate = new object();
        private readonly TaskCompletionSource<HttpHeaders> _trailersSource =
            new TaskCompletionSource<HttpHeaders>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly long? _length;
        private readonly int _bufferCapacity;

        private Http2ResponseBodyChunk _currentChunk;
        private int _currentChunkOffset;
        // `_bufferedBytes` tracks payload bytes currently held in pooled chunk buffers.
        // Connection-level accounting separately tracks flow-controlled bytes, including padding.
        private int _bufferedBytes;
        private int _disposed;
        // Set by the caller's own DisposeAsync. Until then a body the transport faulted and then aborted
        // keeps reporting that fault instead of ObjectDisposedException (#691).
        private int _callerDisposed;
        private Exception _faultError;
        private int _hasReadData;
        // Set (before the trailers task completes) when the stream ended with a non-empty trailer
        // section; a detached body carries no trailers, so such a source never detaches (#539).
        private int _hasTrailers;
        private long _lastConsumptionTick;
        private int _terminalState;
        private Task _cleanupTask;

        internal Http2ResponseBodySource(
            Http2Connection connection,
            Http2Stream stream,
            long? length,
            bool completed)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _length = length;
            _bufferCapacity = connection.PerStreamReceiveBufferBytes;
            _queue = new SingleReaderChannel<Http2ResponseBodyChunk>(int.MaxValue);
            Interlocked.Exchange(ref _lastConsumptionTick, Http2MonotonicClock.GetTimestamp());

            if (completed)
            {
                Volatile.Write(ref _terminalState, TerminalStateCompleted);
                _queue.Complete();
                _trailersSource.TrySetResult(HttpHeaders.Empty);
            }
        }

        public long? Length => _length;

        internal int BufferCapacity => _bufferCapacity;

        internal long LastConsumptionTick => Interlocked.Read(ref _lastConsumptionTick);

        internal bool IsAborted => Volatile.Read(ref _terminalState) == TerminalStateAborted;

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            ThrowIfDisposed();
            data = default;
            return false;
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            body = default;

            lock (_cleanupGate)
            {
                if (_cleanupTask != null ||
                    Volatile.Read(ref _disposed) != 0 ||
                    Volatile.Read(ref _hasReadData) != 0 ||
                    Volatile.Read(ref _terminalState) != TerminalStateCompleted)
                {
                    return false;
                }

                var trailersTask = _trailersSource.Task;
                if (!trailersTask.IsCompleted ||
                    trailersTask.IsCanceled ||
                    trailersTask.IsFaulted)
                {
                    return false;
                }

                // RFC 9113 Section 8.1 / RFC 9110 Section 6.5: the trailing HEADERS frame belongs to the
                // message. DetachedBufferedBody has no trailers, so the collector must read them
                // through GetTrailersAsync on the non-detached path (#539).
                if (Volatile.Read(ref _hasTrailers) != 0)
                    return false;

                Volatile.Write(ref _terminalState, TerminalStateDetached);
                Interlocked.Exchange(ref _disposed, 1);
                _cleanupTask = Task.CompletedTask;
            }

            List<Http2ResponseBodyChunk> detachedChunks = null;
            var releasedDataBytes = 0;
            var releasedFlowControlledBytes = 0;
            var lifetimeReleased = false;

            try
            {
                lock (_currentChunkGate)
                {
                    var currentChunk = DetachCurrentChunk_NoLock();
                    AppendDetachedChunk(
                        currentChunk,
                        ref detachedChunks,
                        ref releasedDataBytes,
                        ref releasedFlowControlledBytes);
                }

                while (_queue.TryRead(out var chunk))
                {
                    AppendDetachedChunk(
                        chunk,
                        ref detachedChunks,
                        ref releasedDataBytes,
                        ref releasedFlowControlledBytes);
                }

                if (releasedDataBytes > 0)
                    Interlocked.Add(ref _bufferedBytes, -releasedDataBytes);

                if (releasedFlowControlledBytes > 0)
                {
                    // Detach releases already-buffered DATA bytes immediately; connection-level
                    // accounting and WINDOW_UPDATE triggering stay on the normal consumption path.
                    _connection.OnResponseBytesConsumed(releasedFlowControlledBytes);
                }

                _stream.ReleaseBodySourceLifetime();
                lifetimeReleased = true;

                if (detachedChunks == null || detachedChunks.Count == 0)
                    return true;

                if (detachedChunks.Count == 1)
                {
                    var chunk = detachedChunks[0];
                    body = new DetachedBufferedBody(
                        new ReadOnlyMemory<byte>(chunk.Buffer, 0, chunk.Length),
                        new ArrayPoolMemoryOwner<byte>(chunk.Buffer, chunk.Length));
                    return true;
                }

                var owner = new DetachedBufferedChunkOwner(detachedChunks.ToArray());
                body = new DetachedBufferedBody(owner.Sequence, owner);
                return true;
            }
            catch
            {
                if (detachedChunks != null)
                {
                    for (var i = 0; i < detachedChunks.Count; i++)
                    {
                        if (detachedChunks[i].Buffer != null)
                            ByteArrayPool.Return(detachedChunks[i].Buffer);
                    }
                }

                if (!lifetimeReleased)
                    _stream.ReleaseBodySourceLifetime();

                throw;
            }
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            if (destination.IsEmpty)
                return 0;

            while (true)
            {
                if (TryReadCurrentChunk(destination, out var bytesRead, out var completedChunk))
                {
                    if (completedChunk.Buffer != null)
                        await CompleteDetachedChunkAsync(completedChunk).ConfigureAwait(false);

                    if (bytesRead > 0)
                        return bytesRead;

                    continue;
                }

                Http2ResponseBodyChunk nextChunk;
                try
                {
                    if (!_queue.TryRead(out nextChunk))
                        nextChunk = await _queue.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException) when (Volatile.Read(ref _terminalState) == TerminalStateCompleted)
                {
                    return 0;
                }

                if (TrySetCurrentChunk(nextChunk))
                    continue;

                ReleaseDetachedChunk(nextChunk);
                ThrowIfDisposed();
            }
        }

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            // A body that already ended in a transport fault has nothing left to drain, as below.
            if (Volatile.Read(ref _disposed) != 0 && GetTransportFault() != null)
                return;

            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            int terminalState = Volatile.Read(ref _terminalState);
            if (terminalState == TerminalStateCompleted)
                return;

            if (terminalState == TerminalStateFaulted)
                return;

            await BeginCleanup(sendRst: !_connection.IsStreamClosedForReceive(_stream.StreamId))
                .ConfigureAwait(false);
        }

        public void Abort()
        {
            BeginCleanup(sendRst: !_connection.IsStreamClosedForReceive(_stream.StreamId));
        }

        public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            var trailersTask = _trailersSource.Task;
            if (trailersTask.IsCompleted)
                return await trailersTask.ConfigureAwait(false);

            if (!ct.CanBeCanceled)
                return await trailersTask.ConfigureAwait(false);

            var cancellationTcs = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(
                static state => ((TaskCompletionSource<bool>)state).TrySetResult(true),
                cancellationTcs);

            var completed = await Task.WhenAny(trailersTask, cancellationTcs.Task).ConfigureAwait(false);
            if (!ReferenceEquals(completed, trailersTask))
                throw new OperationCanceledException(ct);

            return await trailersTask.ConfigureAwait(false);
        }

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref _callerDisposed, 1);
            return new ValueTask(BeginCleanup(sendRst: !_connection.IsStreamClosedForReceive(_stream.StreamId)));
        }

        internal Http2ResponseBodyEnqueueResult TryEnqueueData(
            byte[] source,
            int offset,
            int length,
            int flowControlledLength)
        {
            if (length <= 0)
                return Http2ResponseBodyEnqueueResult.Accepted;

            if (Volatile.Read(ref _terminalState) == TerminalStateAborted)
                return Http2ResponseBodyEnqueueResult.Aborted;

            if (!TryReserveBufferedBytes(length))
                return Http2ResponseBodyEnqueueResult.BufferFull;

            var buffer = ByteArrayPool.Rent(length);
            try
            {
                Buffer.BlockCopy(source, offset, buffer, 0, length);
                var chunk = new Http2ResponseBodyChunk
                {
                    Buffer = buffer,
                    Length = length,
                    FlowControlledLength = flowControlledLength
                };

                var written = false;
                try
                {
                    written = _queue.TryWrite(chunk);
                }
                catch (InvalidOperationException)
                {
                    written = false;
                }

                if (written)
                {
                    _connection.OnResponseBytesBuffered(flowControlledLength);
                    buffer = null;
                    return Http2ResponseBodyEnqueueResult.Accepted;
                }
            }
            finally
            {
                if (buffer != null)
                    ByteArrayPool.Return(buffer);
            }

            Interlocked.Add(ref _bufferedBytes, -length);
            return Volatile.Read(ref _terminalState) == TerminalStateAborted
                ? Http2ResponseBodyEnqueueResult.Aborted
                : Http2ResponseBodyEnqueueResult.BufferFull;
        }

        internal void Complete()
        {
            if (Interlocked.CompareExchange(
                    ref _terminalState,
                    TerminalStateCompleted,
                    TerminalStateActive) != TerminalStateActive)
            {
                if (_trailersSource.Task.IsCompleted)
                    return;

                _trailersSource.TrySetResult(HttpHeaders.Empty);
                return;
            }

            _queue.Complete();
            _trailersSource.TrySetResult(HttpHeaders.Empty);
        }

        internal void SetTrailers(HttpHeaders trailers)
        {
            // Published before the trailers task completes, so a detach attempt that observes the
            // completed task also observes the flag.
            if (trailers != null && trailers.Count != 0)
                Volatile.Write(ref _hasTrailers, 1);

            _trailersSource.TrySetResult(trailers ?? HttpHeaders.Empty);
        }

        internal void Fault(Exception error)
        {
            if (error == null)
                error = new InvalidOperationException("HTTP/2 response body faulted.");

            if (Interlocked.CompareExchange(
                    ref _terminalState,
                    TerminalStateFaulted,
                    TerminalStateActive) != TerminalStateActive)
            {
                FaultTrailers(error);
                return;
            }

            // Published before the queue completes: a later transport abort (stall, #691) sets _disposed,
            // and ThrowIfDisposed reports this error to the reader instead of ObjectDisposedException.
            Volatile.Write(ref _faultError, error);
            _queue.Complete(error);
            FaultTrailers(error);
        }

        /// <summary>
        /// Faults the trailers task and marks its exception observed: most callers never ask for trailers,
        /// and an unobserved faulted task raises <see cref="TaskScheduler.UnobservedTaskException"/> when it
        /// is collected (Unity logs it as an error). <see cref="GetTrailersAsync"/> still throws it.
        /// </summary>
        private void FaultTrailers(Exception error)
        {
            if (_trailersSource.TrySetException(error))
                _ = _trailersSource.Task.Exception;
        }

        internal bool IsStalled(long nowTick, long stallTimeoutMs)
        {
            if (Volatile.Read(ref _terminalState) != TerminalStateActive)
                return false;

            if (Volatile.Read(ref _bufferedBytes) <= 0)
                return false;

            return Http2MonotonicClock.HasElapsedMilliseconds(
                LastConsumptionTick,
                nowTick,
                stallTimeoutMs);
        }

        // No reader token: the chunk is consumed, so its WINDOW_UPDATE must be sent even when the
        // read that consumed it is cancelled (#687, #689).
        private async ValueTask CompleteDetachedChunkAsync(Http2ResponseBodyChunk chunk)
        {
            if (chunk.Buffer != null)
            {
                ByteArrayPool.Return(chunk.Buffer);
                Interlocked.Add(ref _bufferedBytes, -chunk.Length);
                _connection.OnResponseBytesConsumed(chunk.FlowControlledLength);
            }

            await _connection.OnStreamChunkConsumedAsync(_stream, chunk.FlowControlledLength)
                .ConfigureAwait(false);
        }

        private Task BeginCleanup(bool sendRst)
        {
            lock (_cleanupGate)
            {
                if (_cleanupTask != null)
                    return _cleanupTask;

                var terminalState = Volatile.Read(ref _terminalState);
                if (terminalState != TerminalStateCompleted)
                {
                    Volatile.Write(ref _terminalState, TerminalStateAborted);
                }
                else
                {
                    sendRst = false;
                }

                Interlocked.Exchange(ref _disposed, 1);
                _cleanupTask = CleanupAsync(sendRst, terminalState);
                return _cleanupTask;
            }
        }

        private async Task CleanupAsync(bool sendRst, int terminalState)
        {
            try
            {
                ObjectDisposedException disposedError = null;
                if (terminalState != TerminalStateCompleted)
                {
                    disposedError = new ObjectDisposedException(nameof(Http2ResponseBodySource));
                    _queue.Complete(disposedError);
                }

                var released = ReleaseUnreadBuffers();
                if (released.FlowControlledBytes > 0)
                    _connection.OnResponseBytesReleased(released.FlowControlledBytes);

                if (disposedError != null && !_trailersSource.Task.IsCompleted)
                    FaultTrailers(disposedError);

                if (sendRst)
                    await _connection.AbortStreamFromBodySourceAsync(_stream).ConfigureAwait(false);
            }
            finally
            {
                _stream.ReleaseBodySourceLifetime();
            }
        }

        private ReleasedBufferCounts ReleaseUnreadBuffers()
        {
            var released = new ReleasedBufferCounts();

            Http2ResponseBodyChunk currentChunk;
            lock (_currentChunkGate)
            {
                currentChunk = DetachCurrentChunk_NoLock();
            }

            if (currentChunk.Buffer != null)
            {
                released.DataBytes += currentChunk.Length;
                released.FlowControlledBytes += currentChunk.FlowControlledLength;
                ByteArrayPool.Return(currentChunk.Buffer);
            }

            while (_queue.TryRead(out var chunk))
            {
                if (chunk.Buffer == null)
                    continue;

                released.DataBytes += chunk.Length;
                released.FlowControlledBytes += chunk.FlowControlledLength;
                ByteArrayPool.Return(chunk.Buffer);
            }

            if (released.DataBytes > 0)
                Interlocked.Add(ref _bufferedBytes, -released.DataBytes);

            return released;
        }

        private bool TryReserveBufferedBytes(int length)
        {
            if (length > _bufferCapacity)
                return false;

            // Keep the CAS because cleanup/abort can release bytes concurrently with the read loop.
            while (true)
            {
                var current = Volatile.Read(ref _bufferedBytes);
                if (current > _bufferCapacity - length)
                    return false;

                if (Interlocked.CompareExchange(ref _bufferedBytes, current + length, current) == current)
                    return true;
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) == 0)
                return;

            // ObjectDisposedException only after the caller's own Dispose (#691): a body the transport
            // faulted before aborting it (stall, cancellation, stream error) keeps reporting that fault.
            var fault = GetTransportFault();
            if (fault != null)
                ExceptionDispatchInfo.Capture(fault).Throw();

            throw new ObjectDisposedException(nameof(Http2ResponseBodySource));
        }

        private Exception GetTransportFault() =>
            Volatile.Read(ref _callerDisposed) == 0 ? Volatile.Read(ref _faultError) : null;

        private bool TryReadCurrentChunk(
            Memory<byte> destination,
            out int bytesRead,
            out Http2ResponseBodyChunk completedChunk)
        {
            lock (_currentChunkGate)
            {
                if (_currentChunk.Buffer == null)
                {
                    bytesRead = 0;
                    completedChunk = default;
                    return false;
                }

                var remaining = _currentChunk.Length - _currentChunkOffset;
                if (remaining <= 0)
                {
                    bytesRead = 0;
                    completedChunk = DetachCurrentChunk_NoLock();
                    return true;
                }

                bytesRead = Math.Min(destination.Length, remaining);
                new ReadOnlySpan<byte>(_currentChunk.Buffer, _currentChunkOffset, bytesRead)
                    .CopyTo(destination.Span);
                _currentChunkOffset += bytesRead;
                Volatile.Write(ref _hasReadData, 1);
                Interlocked.Exchange(ref _lastConsumptionTick, Http2MonotonicClock.GetTimestamp());

                completedChunk = _currentChunkOffset >= _currentChunk.Length
                    ? DetachCurrentChunk_NoLock()
                    : default;
                return true;
            }
        }

        private bool TrySetCurrentChunk(Http2ResponseBodyChunk chunk)
        {
            lock (_currentChunkGate)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    Volatile.Read(ref _terminalState) == TerminalStateAborted)
                {
                    return false;
                }

                _currentChunk = chunk;
                _currentChunkOffset = 0;
                return true;
            }
        }

        private void ReleaseDetachedChunk(Http2ResponseBodyChunk chunk)
        {
            if (chunk.Buffer == null)
                return;

            ByteArrayPool.Return(chunk.Buffer);
            Interlocked.Add(ref _bufferedBytes, -chunk.Length);
            _connection.OnResponseBytesReleased(chunk.FlowControlledLength);
        }

        private Http2ResponseBodyChunk DetachCurrentChunk_NoLock()
        {
            var chunk = _currentChunk;
            _currentChunk = default;
            _currentChunkOffset = 0;
            return chunk;
        }

        private static void AppendDetachedChunk(
            Http2ResponseBodyChunk chunk,
            ref List<Http2ResponseBodyChunk> detachedChunks,
            ref int releasedDataBytes,
            ref int releasedFlowControlledBytes)
        {
            if (chunk.Buffer == null)
                return;

            detachedChunks ??= new List<Http2ResponseBodyChunk>(4);
            detachedChunks.Add(chunk);
            releasedDataBytes += chunk.Length;
            releasedFlowControlledBytes += chunk.FlowControlledLength;
        }

        private sealed class DetachedBufferedChunkOwner : IDisposable, IAbandonableBufferOwner
        {
            private Http2ResponseBodyChunk[] _chunks;
            private readonly ReadOnlySequence<byte> _sequence;

            internal DetachedBufferedChunkOwner(Http2ResponseBodyChunk[] chunks)
            {
                _chunks = chunks ?? Array.Empty<Http2ResponseBodyChunk>();
                _sequence = BuildSequence(_chunks);
            }

            internal ReadOnlySequence<byte> Sequence => _sequence;

            public void Dispose()
            {
                var chunks = Interlocked.Exchange(ref _chunks, null);
                if (chunks == null)
                    return;

                for (var i = 0; i < chunks.Length; i++)
                {
                    if (chunks[i].Buffer != null)
                        ByteArrayPool.Return(chunks[i].Buffer);
                }
            }

            // Finalizer path of UHttpResponse (#582): the detached sequence may still be read, so the
            // chunk buffers are counted as abandoned and left to the GC instead of being returned.
            public void AbandonToGc()
            {
                var chunks = Interlocked.Exchange(ref _chunks, null);
                if (chunks == null)
                    return;

                for (var i = 0; i < chunks.Length; i++)
                {
                    if (chunks[i].Buffer != null)
                        ByteArrayPool.Abandon(chunks[i].Buffer);
                }
            }

            private static ReadOnlySequence<byte> BuildSequence(Http2ResponseBodyChunk[] chunks)
            {
                if (chunks == null || chunks.Length == 0)
                    return ReadOnlySequence<byte>.Empty;

                if (chunks.Length == 1)
                    return new ReadOnlySequence<byte>(new ReadOnlyMemory<byte>(chunks[0].Buffer, 0, chunks[0].Length));

                DetachedChunkSequenceSegment head = null;
                DetachedChunkSequenceSegment tail = null;
                long runningIndex = 0;

                for (var i = 0; i < chunks.Length; i++)
                {
                    var segment = new DetachedChunkSequenceSegment(
                        new ReadOnlyMemory<byte>(chunks[i].Buffer, 0, chunks[i].Length),
                        runningIndex);

                    if (head == null)
                    {
                        head = segment;
                    }
                    else
                    {
                        tail.SetNext(segment);
                    }

                    tail = segment;
                    runningIndex += chunks[i].Length;
                }

                return new ReadOnlySequence<byte>(head, 0, tail, tail.Memory.Length);
            }
        }

        private sealed class DetachedChunkSequenceSegment : ReadOnlySequenceSegment<byte>
        {
            internal DetachedChunkSequenceSegment(ReadOnlyMemory<byte> memory, long runningIndex)
            {
                Memory = memory;
                RunningIndex = runningIndex;
            }

            internal void SetNext(DetachedChunkSequenceSegment next)
            {
                Next = next;
            }
        }

        private struct ReleasedBufferCounts
        {
            public int DataBytes;
            public int FlowControlledBytes;
        }
    }
}
