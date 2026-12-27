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
    /// <summary>
    /// The response body of an <see cref="Http2Stream"/>: received DATA, trailers and how the body ended. One object
    /// per stream object, pooled and reused with it (#732). <see cref="Start"/> opens it for one response,
    /// <see cref="Reset"/> runs when the exchange goes back to <see cref="Http2StreamPool"/>. Nobody else
    /// holds this object: readers and the read loop have the response's own <see cref="Http2ResponseBodySource"/>,
    /// which takes a lease for each call. So everything here runs under a lease of the current exchange, and no call
    /// can still be running when the exchange is reused.
    /// </summary>
    internal sealed class Http2ExchangeBody
    {
        private const int TerminalStateActive = 0;
        private const int TerminalStateCompleted = 1;
        private const int TerminalStateFaulted = 2;
        private const int TerminalStateAborted = 3;
        private const int TerminalStateDetached = 4;

        private readonly Http2Stream _stream;
        private readonly SingleReaderChannel<Http2ResponseBodyChunk> _queue =
            new SingleReaderChannel<Http2ResponseBodyChunk>(int.MaxValue);
        // Not merged: cleanup holds _cleanupGate while it takes the others, and the read loop takes the staged-chunk
        // and trailers gates, which must not wait for a cleanup that is writing RST_STREAM.
        private readonly object _cleanupGate = new object();
        private readonly object _currentChunkGate = new object();
        private readonly object _trailersGate = new object();

        // Set by Start for one response, cleared by Reset.
        private Http2Connection _connection;
        // The response's handle: it keeps what the caller sees after the exchange was returned (the fault, the
        // cleanup task, disposed).
        private Http2ResponseBodySource _source;
        private int _streamId;
        private int _bufferCapacity;
        // StreamingOptions.StreamingResponseIdleTimeoutMs for a streamed response (0: off, #1227). A read
        // that waits for the next chunk arms _idleReadTokenSource (linked to the reader's token) for this
        // long; when it fires first, the body faults with a Timeout and the stream is reset (CANCEL).
        private int _idleReadTimeoutMs;
        // The caller reads this body itself and may leave it unread (#406); a buffered response is collected at once.
        // Written in Start and Reset only.
        private bool _isStreamed;
        // Guarded by _idleReadGate; disposed only under it, by the arm (replacing it) or by cleanup.
        private readonly object _idleReadGate = new object();
        private CancellationTokenSource _idleReadTokenSource;
        private CancellationToken _idleReadParentToken;

        // Guarded by _trailersGate. The first outcome wins; the task exists only when a caller asked for the
        // trailers before that (#732). It belongs to this response and is never reused.
        private bool _trailersSettled;
        private HttpHeaders _trailers;
        private Exception _trailersError;
        private TaskCompletionSource<HttpHeaders> _trailersWaiter;

        private Http2ResponseBodyChunk _currentChunk;
        private int _currentChunkOffset;
        // Coalescing (#723). _stagedChunk is the open small-payload chunk not yet in _queue; it is newer
        // than every queued chunk. Guarded by _stagedChunkGate, which also orders the producer's
        // stage-or-publish decision against the reader's "queue empty, take the staged chunk" check.
        private readonly object _stagedChunkGate = new object();
        private Http2ResponseBodyChunk _stagedChunk;
        // Chunks written to _queue and not yet taken by the reader. Incremented by the producer under
        // _stagedChunkGate before TryWrite, decremented (Interlocked) by whoever takes the chunk. A stale
        // high value only makes the producer stage, and the reader always checks the staged chunk under
        // the gate before it waits, so data is never stranded.
        private int _queuedChunkCount;
        // Tiny DATA frames since the reader last took a chunk (Interlocked).
        private int _unconsumedTinyFrames;
        // `_bufferedBytes` tracks payload bytes currently held in pooled chunk buffers.
        // Connection-level accounting separately tracks flow-controlled bytes, including padding.
        private int _bufferedBytes;
        private int _hasReadData;
        private long _lastConsumptionTick;
        private int _terminalState;

        internal Http2ExchangeBody(Http2Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        /// <summary>
        /// Opens the body for the response of <paramref name="source"/>, before that is published. With
        /// <paramref name="completed"/> the response has no body. <paramref name="segmentPool"/> replaces the pool of
        /// the queue's segment arrays (tests pass their own).
        /// </summary>
        internal void Start(
            Http2ResponseBodySource source,
            Http2Connection connection,
            bool completed,
            ArrayPool<Http2ResponseBodyChunk> segmentPool)
        {
            _source = source;
            _connection = connection;
            _streamId = _stream.StreamId;
            _bufferCapacity = connection.PerStreamReceiveBufferBytes;
            _isStreamed = _stream.IsStreamingResponseRequested;
            _idleReadTimeoutMs = _isStreamed ? connection.StreamingResponseIdleTimeoutMs : 0;
            if (segmentPool != null)
                _queue.Reset(segmentPool);
            Interlocked.Exchange(ref _lastConsumptionTick, Http2MonotonicClock.GetTimestamp());

            if (completed)
            {
                Volatile.Write(ref _terminalState, TerminalStateCompleted);
                _queue.Complete();
                SettleTrailers(HttpHeaders.Empty, null);
            }
        }

        /// <summary>
        /// Drops everything of the last response. Called only by <see cref="Http2Stream.PrepareForPool"/>, when no
        /// lifetime reference is left. What stays is this object, its gates and the empty queue: no buffer, no
        /// segment array.
        /// </summary>
        internal void Reset()
        {
            // Cleanup or a detach already released the buffers and the timer; a body that was never handed out has
            // none.
            _queue.Reset();
            DisposeIdleReadTimer();
            _connection = null;
            _source = null;
            _streamId = 0;
            _bufferCapacity = 0;
            _idleReadTimeoutMs = 0;
            _isStreamed = false;
            _trailersSettled = false;
            _trailers = null;
            _trailersError = null;
            _trailersWaiter = null;
            _currentChunk = default;
            _currentChunkOffset = 0;
            _stagedChunk = default;
            _queuedChunkCount = 0;
            _unconsumedTinyFrames = 0;
            _bufferedBytes = 0;
            _hasReadData = 0;
            _lastConsumptionTick = 0;
            Volatile.Write(ref _terminalState, TerminalStateActive);
        }

        internal int BufferCapacity => _bufferCapacity;

        // Payload bytes held in pooled chunks (queued, staged or being read); tests check the accounting.
        internal int BufferedBytes => Volatile.Read(ref _bufferedBytes);

        internal long LastConsumptionTick => Interlocked.Read(ref _lastConsumptionTick);

        internal bool IsAborted => Volatile.Read(ref _terminalState) == TerminalStateAborted;

        /// <summary>True once the peer's side of the body ended, completely or with a failure.</summary>
        internal bool HasEnded
        {
            get
            {
                int terminalState = Volatile.Read(ref _terminalState);
                return terminalState == TerminalStateCompleted || terminalState == TerminalStateFaulted;
            }
        }

        internal bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            body = default;

            lock (_cleanupGate)
            {
                if (_source.CleanupTask != null ||
                    _source.IsDisposed ||
                    Volatile.Read(ref _hasReadData) != 0 ||
                    Volatile.Read(ref _terminalState) != TerminalStateCompleted)
                {
                    return false;
                }

                // RFC 9113 Section 8.1 / RFC 9110 Section 6.5: the trailing HEADERS frame belongs to the
                // message. DetachedBufferedBody has no trailers, so the collector must read them
                // through GetTrailersAsync on the non-detached path (#539).
                lock (_trailersGate)
                {
                    if (!_trailersSettled || _trailersError != null || _trailers.Count != 0)
                        return false;
                }

                Volatile.Write(ref _terminalState, TerminalStateDetached);
                _source.MarkDisposed(Task.CompletedTask);
                UntrackEndedBody();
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

                while (TryTakeNextChunk(out var chunk))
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
                        new ReadOnlyMemory<byte>(chunk.Buffer, chunk.Offset, chunk.Length),
                        new ArrayPoolMemoryOwner<byte>(chunk.Buffer, chunk.Buffer.Length));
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

        /// <summary>
        /// Reads from the body and then releases the lease that <see cref="Http2ResponseBodySource.ReadAsync"/> took
        /// for this call: a read that waits keeps the exchange out of the pool until it has its result.
        /// </summary>
        internal async ValueTask<int> ReadAndReleaseLeaseAsync(Memory<byte> destination, CancellationToken ct)
        {
            try
            {
                _source.ThrowIfDisposed();
                ct.ThrowIfCancellationRequested();

                if (destination.IsEmpty)
                    return 0;

                while (true)
                {
                    // One chunk local for both the finished and the next chunk: unoptimized builds keep every local
                    // in the state machine they allocate per read (#1518).
                    if (TryReadCurrentChunk(destination, out var bytesRead, out var chunk))
                    {
                        if (chunk.Buffer != null)
                            CompleteDetachedChunk(chunk);

                        if (bytesRead > 0)
                            return bytesRead;

                        continue;
                    }

                    // The staged chunk is checked under _stagedChunkGate before waiting: once this finds
                    // nothing, the producer publishes the next payload instead of staging it.
                    if (!TryTakeNextChunk(out chunk))
                    {
                        if (!(await ReadNextChunkAsync(ct).ConfigureAwait(false)).TryGetItem(out chunk))
                        {
                            if (Volatile.Read(ref _terminalState) == TerminalStateCompleted)
                                return 0;

                            // The queue completed normally, but a detach or an abort racing that completion took the
                            // body, so this reader may not have seen all of it.
                            _source.ThrowIfDisposed();
                            throw new ObjectDisposedException(nameof(Http2ResponseBodySource));
                        }

                        OnQueuedChunkTaken();
                    }

                    if (TrySetCurrentChunk(chunk))
                        continue;

                    ReleaseDetachedChunk(chunk);
                    _source.ThrowIfDisposed();
                }
            }
            finally
            {
                _stream.ReleaseLease();
            }
        }

        // Not async, and awaited once in ReadAndReleaseLeaseAsync: a second await expression there adds 32 bytes to a state
        // machine that unoptimized (development) builds allocate on every read (#1518).
        // Internal for tests: this is where a read learns that the body ended, and that must be a result without an
        // item, not an exception (#722). Mono and IL2CPP cannot report an exception that was caught (#1912).
        internal ValueTask<SingleReaderChannel<Http2ResponseBodyChunk>.ReadResult> ReadNextChunkAsync(CancellationToken ct) =>
            _idleReadTimeoutMs > 0 ? ReadNextChunkWithIdleTimeoutAsync(ct) : _queue.ReadAsync(ct);

        /// <summary>
        /// Waits for the next queued chunk for at most the idle-read timeout (#1227). The timer runs only
        /// while this read waits. When it fires first (and not the reader's token), the body is faulted
        /// with a <see cref="UHttpErrorType.Timeout"/> and aborted, which resets the stream with CANCEL
        /// and releases its buffers, and the reader gets that fault.
        /// </summary>
        private async ValueTask<SingleReaderChannel<Http2ResponseBodyChunk>.ReadResult> ReadNextChunkWithIdleTimeoutAsync(
            CancellationToken ct)
        {
            var idleSource = ArmIdleReadTimer(ct);
            if (idleSource == null)
                return await _queue.ReadAsync(ct).ConfigureAwait(false);

            SingleReaderChannel<Http2ResponseBodyChunk>.ReadResult next;
            try
            {
                next = await _queue.ReadAsync(idleSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && idleSource.IsCancellationRequested)
            {
                var error = CreateIdleReadTimeoutError(_idleReadTimeoutMs);
                Fault(error);
                _ = BeginCleanup();
                // A fault that lost to a concurrent terminal transition still reports the timeout here.
                throw _source.FaultError ?? error;
            }

            DisarmIdleReadTimer(idleSource);
            return next;
        }

        internal static UHttpException CreateIdleReadTimeoutError(int idleReadTimeoutMs)
        {
            return new UHttpException(new UHttpError(
                UHttpErrorType.Timeout,
                $"Streamed response body read timed out: no data arrived for {idleReadTimeoutMs} ms " +
                "(StreamingOptions.StreamingResponseIdleTimeoutMs)"));
        }

        private CancellationTokenSource ArmIdleReadTimer(CancellationToken ct)
        {
            lock (_idleReadGate)
            {
                if (_source.IsDisposed)
                    return null;

                var source = _idleReadTokenSource;
                if (source == null || source.IsCancellationRequested || _idleReadParentToken != ct)
                {
                    source?.Dispose();
                    source = ct.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                        : new CancellationTokenSource();
                    _idleReadTokenSource = source;
                    _idleReadParentToken = ct;
                }

                source.CancelAfter(_idleReadTimeoutMs);
                return source;
            }
        }

        // A timer that fired after the chunk arrived leaves the source cancelled; the next read replaces it.
        private void DisarmIdleReadTimer(CancellationTokenSource source)
        {
            lock (_idleReadGate)
            {
                if (ReferenceEquals(_idleReadTokenSource, source) && !source.IsCancellationRequested)
                    source.CancelAfter(Timeout.Infinite);
            }
        }

        private void DisposeIdleReadTimer()
        {
            CancellationTokenSource toDispose;
            lock (_idleReadGate)
            {
                toDispose = _idleReadTokenSource;
                _idleReadTokenSource = null;
                _idleReadParentToken = default;
            }

            toDispose?.Dispose();
        }

        /// <summary>
        /// Gives the trailers when the body ended (or throws its failure). Otherwise returns false with a task of
        /// this response, which the caller may await without a lease.
        /// </summary>
        internal bool TryGetTrailers(out HttpHeaders trailers, out Task<HttpHeaders> pending)
        {
            pending = null;
            Exception error;
            lock (_trailersGate)
            {
                trailers = _trailers;
                error = _trailersError;
                if (!_trailersSettled)
                {
                    _trailersWaiter ??= new TaskCompletionSource<HttpHeaders>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    pending = _trailersWaiter.Task;
                    return false;
                }
            }

            if (error != null)
                ExceptionDispatchInfo.Capture(error).Throw();
            return true;
        }

        // Counts an empty DATA frame without END_STREAM (padded or not) as a tiny frame: it carries no
        // payload but costs per-frame work, so a flood of them reaches the same ENHANCE_YOUR_CALM bound
        // (RFC 9113 Section 10.5). Read loop only.
        internal Http2ResponseBodyEnqueueResult OnEmptyDataFrame()
        {
            return Interlocked.Increment(ref _unconsumedTinyFrames) > Http2ResponseBodySource.MaxUnconsumedTinyDataFrames
                ? Http2ResponseBodyEnqueueResult.TooManySmallFrames
                : Http2ResponseBodyEnqueueResult.Accepted;
        }

        /// <summary>
        /// Adds one DATA payload to the body. With <paramref name="sourceLease"/>, the owner of
        /// <paramref name="source"/>, the payload's buffer is taken over instead of copied unless the payload
        /// is coalesced or its buffer is oversized (#724); without it the payload is always copied. Whatever
        /// the result, the buffer has one owner afterwards: this body or still the lease.
        /// </summary>
        internal Http2ResponseBodyEnqueueResult TryEnqueueData(
            byte[] source,
            int offset,
            int length,
            int flowControlledLength,
            Http2FrameReadLease sourceLease = null)
        {
            if (length <= 0)
                return Http2ResponseBodyEnqueueResult.Accepted;

            if (Volatile.Read(ref _terminalState) == TerminalStateAborted)
                return Http2ResponseBodyEnqueueResult.Aborted;

            // RFC 9113 Section 10.5: a stream of tiny DATA frames that the reader is not consuming costs
            // per-frame work for almost no payload; past the bound the stream is reset (ENHANCE_YOUR_CALM).
            if (length < Http2ResponseBodySource.TinyDataFrameBytes &&
                Interlocked.Increment(ref _unconsumedTinyFrames) > Http2ResponseBodySource.MaxUnconsumedTinyDataFrames)
            {
                return Http2ResponseBodyEnqueueResult.TooManySmallFrames;
            }

            if (!TryReserveBufferedBytes(length))
                return Http2ResponseBodyEnqueueResult.BufferFull;

            byte[] buffer = null;
            var accepted = false;
            try
            {
                lock (_stagedChunkGate)
                {
                    var staged = _stagedChunk;
                    if (staged.Buffer != null && staged.Buffer.Length - staged.Length >= length)
                    {
                        Buffer.BlockCopy(source, offset, staged.Buffer, staged.Length, length);
                        _stagedChunk.Length = staged.Length + length;
                        _stagedChunk.FlowControlledLength = staged.FlowControlledLength + flowControlledLength;
                        accepted = true;
                    }
                    else if (staged.Buffer == null || TryPublishStagedChunk_NoLock())
                    {
                        // Stage only behind a chunk the reader has not taken yet: a reader that waits on
                        // an empty queue gets the payload published at once.
                        var stage = length < Http2ResponseBodySource.SmallDataFrameBytes &&
                                    Volatile.Read(ref _queuedChunkCount) > 0 &&
                                    Volatile.Read(ref _terminalState) == TerminalStateActive;

                        var chunkOffset = 0;
                        if (!stage && sourceLease != null &&
                            source.Length <= 2 * (length + Http2Constants.FrameHeaderSize))
                        {
                            buffer = sourceLease.TakePayload();
                            chunkOffset = offset;
                        }
                        else
                        {
                            buffer = ByteArrayPool.Rent(stage ? Http2ResponseBodySource.CoalescedChunkBytes : length);
                            Buffer.BlockCopy(source, offset, buffer, 0, length);
                        }

                        var chunk = new Http2ResponseBodyChunk
                        {
                            Buffer = buffer,
                            Offset = chunkOffset,
                            Length = length,
                            FlowControlledLength = flowControlledLength
                        };

                        if (stage)
                        {
                            _stagedChunk = chunk;
                            accepted = true;
                        }
                        else
                        {
                            accepted = TryPublish_NoLock(chunk);
                        }

                        if (accepted)
                            buffer = null;
                    }
                }

                if (accepted)
                {
                    _connection.OnResponseBytesBuffered(flowControlledLength);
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
            // The staged chunk is the newest data: it joins the queue before the queue completes. If the
            // body is already aborted or faulted the write fails and cleanup releases it.
            lock (_stagedChunkGate)
            {
                if (_stagedChunk.Buffer != null)
                    TryPublishStagedChunk_NoLock();
            }

            if (Interlocked.CompareExchange(
                    ref _terminalState,
                    TerminalStateCompleted,
                    TerminalStateActive) != TerminalStateActive)
            {
                SettleTrailers(HttpHeaders.Empty, null);
                return;
            }

            _queue.Complete();
            SettleTrailers(HttpHeaders.Empty, null);
            TrackEndedBody();
        }

        // Last in Complete and Fault: the stall scan may abort the body as soon as it is recorded (#406).
        private void TrackEndedBody()
        {
            if (!_isStreamed || Volatile.Read(ref _bufferedBytes) <= 0)
                return;

            _connection.EndedBodies.Add(_streamId, _stream);
            // A cleanup or a detach that ran in between removed nothing: both mark the body disposed first.
            if (_source.IsDisposed)
                UntrackEndedBody();
        }

        private void UntrackEndedBody()
        {
            if (_isStreamed)
                _connection.EndedBodies.Remove(_streamId);
        }

        internal void SetTrailers(HttpHeaders trailers) => SettleTrailers(trailers ?? HttpHeaders.Empty, null);

        /// <summary>
        /// Ends the body with a transport failure. A body exists only after the response started, so the
        /// request may have been processed: a REFUSED_STREAM or GOAWAY replay marker
        /// (<see cref="Http2RetryableRequestException"/>) is dropped and the reader sees a plain
        /// <see cref="UHttpException"/> with the same error (RFC 9113 Section 8.7, #1216), as the dispatch
        /// does in <see cref="Http2Connection.ClassifyDispatchFailure(Exception, bool, bool)"/>.
        /// </summary>
        internal void Fault(Exception error)
        {
            if (error == null)
                error = new InvalidOperationException("HTTP/2 response body faulted.");
            else if (error is Http2RetryableRequestException retryable)
                error = new UHttpException(retryable.HttpError);

            if (Interlocked.CompareExchange(
                    ref _terminalState,
                    TerminalStateFaulted,
                    TerminalStateActive) != TerminalStateActive)
            {
                SettleTrailers(null, error);
                return;
            }

            // Published before the queue completes: a later transport abort (stall, #691) marks the body disposed,
            // and Http2ResponseBodySource.ThrowIfDisposed reports this error to the reader instead of
            // ObjectDisposedException.
            _source.FaultError = error;
            _queue.Complete(error);
            SettleTrailers(null, error);
            // What arrived before the failure stays readable, so it stays buffered until the caller reads or disposes it.
            TrackEndedBody();
        }

        /// <summary>
        /// Records the trailers or why there are none; the first call wins. A waiter's faulted task is marked
        /// observed: a caller that cancelled its wait never looks at it, and an unobserved faulted task raises
        /// <see cref="TaskScheduler.UnobservedTaskException"/> when it is collected (Unity logs it as an error).
        /// </summary>
        private void SettleTrailers(HttpHeaders trailers, Exception error)
        {
            TaskCompletionSource<HttpHeaders> waiter;
            lock (_trailersGate)
            {
                if (_trailersSettled)
                    return;

                _trailersSettled = true;
                _trailers = trailers;
                _trailersError = error;
                waiter = _trailersWaiter;
            }

            if (waiter == null)
                return;

            if (error == null)
            {
                waiter.TrySetResult(trailers);
                return;
            }

            waiter.TrySetException(error);
            _ = waiter.Task.Exception;
        }

        internal bool IsStalled(long nowTick, long stallTimeoutMs)
        {
            return Volatile.Read(ref _terminalState) == TerminalStateActive && IsUnreadSince(nowTick, stallTimeoutMs);
        }

        private bool IsUnreadSince(long nowTick, long timeoutMs) =>
            Volatile.Read(ref _bufferedBytes) > 0 &&
            Http2MonotonicClock.HasElapsedMilliseconds(LastConsumptionTick, nowTick, timeoutMs);

        /// <summary>
        /// Drops a body that ended, completely or with a failure, and whose buffered data nobody read for the stall
        /// timeout (#406). The reader gets the failure that ended the body, or the stall error when it had arrived
        /// completely. For the stall scan of a connection whose buffer budget is used up: otherwise such a body is
        /// kept until the caller reads or disposes it. The caller holds a lease.
        /// </summary>
        internal void AbortEndedBodyIfStalled(long nowTick, long stallTimeoutMs)
        {
            lock (_cleanupGate)
            {
                if (_source.IsDisposed ||
                    !HasEnded ||
                    !IsUnreadSince(nowTick, stallTimeoutMs))
                {
                    return;
                }

                // In this order, and all before the buffers go: a reader that finds the queue empty then gets the
                // error instead of taking a cut body for a whole one. Fault set FaultError before the body was recorded.
                if (Volatile.Read(ref _terminalState) == TerminalStateCompleted)
                    _source.FaultError = Http2Connection.CreateStallTimeoutError(stallTimeoutMs);
                _source.MarkDisposed();
                Volatile.Write(ref _terminalState, TerminalStateAborted);
            }

            _ = BeginCleanup();
        }

        // Not async and never waits (#725): the read that finished the chunk returns its bytes at once, and a
        // cancelled reader does not lose their credit (#687, #689).
        private void CompleteDetachedChunk(Http2ResponseBodyChunk chunk)
        {
            if (chunk.Buffer != null)
            {
                ByteArrayPool.Return(chunk.Buffer);
                Interlocked.Add(ref _bufferedBytes, -chunk.Length);
                _connection.OnResponseBytesConsumed(chunk.FlowControlledLength);
            }

            _connection.OnStreamBytesConsumed(_stream, _streamId, chunk.FlowControlledLength);
        }

        /// <summary>
        /// Ends the body: releases what is unread, resets a stream that may still receive, and releases the body's
        /// lifetime reference. The first call does it; later ones get its task. The caller's own reference keeps the
        /// exchange out of the pool until the task is recorded on the handle.
        /// </summary>
        internal Task BeginCleanup()
        {
            bool sendRst = !_connection.IsStreamClosedForReceive(_streamId);
            lock (_cleanupGate)
            {
                if (_source.CleanupTask != null)
                    return _source.CleanupTask;

                var terminalState = Volatile.Read(ref _terminalState);
                if (terminalState != TerminalStateCompleted)
                {
                    Volatile.Write(ref _terminalState, TerminalStateAborted);
                }
                else
                {
                    sendRst = false;
                }

                _source.MarkDisposed();
                UntrackEndedBody();
                var cleanup = CleanupAsync(sendRst, terminalState);
                _source.MarkDisposed(cleanup);
                return cleanup;
            }
        }

        private async Task CleanupAsync(bool sendRst, int terminalState)
        {
            try
            {
                DisposeIdleReadTimer();

                ObjectDisposedException disposedError = null;
                if (terminalState != TerminalStateCompleted)
                {
                    disposedError = new ObjectDisposedException(nameof(Http2ResponseBodySource));
                    _queue.Complete(disposedError);
                }

                var released = ReleaseUnreadBuffers();
                if (released.FlowControlledBytes > 0)
                    _connection.OnResponseBytesReleased(released.FlowControlledBytes);

                if (disposedError != null)
                    SettleTrailers(null, disposedError);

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

            while (TryTakeNextChunk(out var chunk))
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

        // Writes a chunk to the queue in order with the staged chunk (both under _stagedChunkGate).
        private bool TryPublish_NoLock(Http2ResponseBodyChunk chunk)
        {
            Interlocked.Increment(ref _queuedChunkCount);
            try
            {
                if (_queue.TryWrite(chunk))
                    return true;
            }
            catch (InvalidOperationException)
            {
                // Completed or faulted: the body is no longer read.
            }

            Interlocked.Decrement(ref _queuedChunkCount);
            return false;
        }

        // On failure the staged chunk stays staged; the cleanup that completed the queue releases it.
        private bool TryPublishStagedChunk_NoLock()
        {
            if (!TryPublish_NoLock(_stagedChunk))
                return false;

            _stagedChunk = default;
            return true;
        }

        // Takes the oldest unread chunk: the queue first, then the staged chunk, which is newer than
        // everything queued. The check runs under _stagedChunkGate so the producer, which stages only
        // while a queued chunk is untaken, never stages behind a reader that already found nothing.
        private bool TryTakeNextChunk(out Http2ResponseBodyChunk chunk)
        {
            lock (_stagedChunkGate)
            {
                if (_queue.TryRead(out chunk))
                {
                    OnQueuedChunkTaken();
                    return true;
                }

                if (_stagedChunk.Buffer == null)
                    return false;

                chunk = _stagedChunk;
                _stagedChunk = default;
                Interlocked.Exchange(ref _unconsumedTinyFrames, 0);
                return true;
            }
        }

        private void OnQueuedChunkTaken()
        {
            Interlocked.Decrement(ref _queuedChunkCount);
            Interlocked.Exchange(ref _unconsumedTinyFrames, 0);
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
                new ReadOnlySpan<byte>(_currentChunk.Buffer, _currentChunk.Offset + _currentChunkOffset, bytesRead)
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
                if (_source.IsDisposed ||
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
                    return new ReadOnlySequence<byte>(new ReadOnlyMemory<byte>(chunks[0].Buffer, chunks[0].Offset, chunks[0].Length));

                DetachedChunkSequenceSegment head = null;
                DetachedChunkSequenceSegment tail = null;
                long runningIndex = 0;

                for (var i = 0; i < chunks.Length; i++)
                {
                    var segment = new DetachedChunkSequenceSegment(
                        new ReadOnlyMemory<byte>(chunks[i].Buffer, chunks[i].Offset, chunks[i].Length),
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
