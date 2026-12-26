using System;
using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Http2
{
    internal enum Http2ResponseBodyEnqueueResult
    {
        Accepted,
        BufferFull,
        Aborted,
        // More than Http2ResponseBodySource.MaxUnconsumedTinyDataFrames tiny or empty DATA frames arrived
        // since the reader last took a chunk: the stream is reset with ENHANCE_YOUR_CALM (RFC 9113 Section 10.5).
        TooManySmallFrames
    }

    internal struct Http2ResponseBodyChunk
    {
        public byte[] Buffer;
        // Start of the payload in Buffer: 1 for a padded frame's buffer taken over from the read loop (#724).
        public int Offset;
        public int Length;
        public int FlowControlledLength;
    }

    /// <summary>
    /// The body of one HTTP/2 response as handlers, interceptors and callers hold it. A small object per response:
    /// the state is in the pooled exchange (<see cref="Http2ExchangeBody"/>), and this handle names the rental it
    /// belongs to (#732). Each call takes a lease for that rental. Once the exchange was returned to the pool the
    /// lease fails, the call gets the result of an ended body from what the handle itself kept, and the next
    /// request that reuses the exchange never sees it.
    /// </summary>
    internal sealed class Http2ResponseBodySource : IResponseBodySource
    {
        private const long NoLength = -1;

        // Small-frame bounds (RFC 9113 Section 10.5, #723). The flow-control window and _bufferCapacity count
        // payload bytes, not objects: without coalescing, a peer sending 1-byte DATA frames to a slow reader
        // pins one pooled array and one queue slot per byte. A DATA payload shorter than
        // SmallDataFrameBytes that arrives while the reader still has an earlier chunk queued is copied
        // into a staged CoalescedChunkBytes buffer instead (later payloads that fit are appended), which
        // joins the queue when a payload no longer fits or when the stream ends. Every queued chunk is then
        // a payload of at least SmallDataFrameBytes, a staged chunk holding more than
        // CoalescedChunkBytes - SmallDataFrameBytes bytes or followed by such a payload, or one of at most
        // two small chunks published while the queue was empty: at most 2 pooled arrays and queue slots
        // per SmallDataFrameBytes of buffered payload, plus 3. A payload that is its own chunk keeps the frame's
        // buffer (#724) only when that is at most twice the payload plus a frame header, the most ArrayPool's
        // rounding made of a copy; else it is copied to a buffer of its size. So neither padding nor a scarce
        // pool bucket pins more memory per buffered byte than the copy did.
        internal const int SmallDataFrameBytes = 1024;
        internal const int CoalescedChunkBytes = 4096;
        // A DATA payload shorter than this (the smallest ArrayPool bucket) is a tiny frame; an empty DATA
        // frame without END_STREAM counts as one too (the CVE-2019-9518 empty-frame flood). More than
        // MaxUnconsumedTinyDataFrames of them since the reader last took a chunk resets the stream with
        // ENHANCE_YOUR_CALM: a reader that keeps consuming never reaches it.
        internal const int TinyDataFrameBytes = 16;
        internal const int MaxUnconsumedTinyDataFrames = 1024;

        private readonly Http2Stream _stream;
        private readonly int _rentalGeneration;
        private readonly long _length;
        private int _disposed;
        // Set by the caller's own DisposeAsync. Until then a body the transport faulted and then aborted
        // keeps reporting that fault instead of ObjectDisposedException (#691).
        private int _callerDisposed;
        private Exception _faultError;
        private Task _cleanupTask;

        /// <summary>
        /// Opens the body of <paramref name="stream"/>, which the caller holds, for one response. With
        /// <paramref name="completed"/> the response ended with its header block.
        /// </summary>
        internal Http2ResponseBodySource(
            Http2Connection connection,
            Http2Stream stream,
            long? length,
            bool completed,
            ArrayPool<Http2ResponseBodyChunk> queueSegmentPool = null)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));

            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _rentalGeneration = stream.RentalGeneration;
            _length = length ?? NoLength;
            stream.Body.Start(this, connection, completed, queueSegmentPool);
        }

        public long? Length => _length == NoLength ? (long?)null : _length;

        // --- Reader side: any thread, at any time, also after the exchange was returned to the pool and reused. ---

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            ThrowIfDisposed();
            data = default;
            return false;
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            body = default;
            if (!TryLease(out var lease))
                return false;

            using (lease)
                return lease.Stream.Body.TryDetachBufferedBody(out body);
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            // Not async: the read is one state machine, and it releases the lease when it ends.
            return TryLease(out var lease)
                ? lease.Stream.Body.ReadAndReleaseLeaseAsync(destination, ct)
                : new ValueTask<int>(Task.FromException<int>(CreateEndedError()));
        }

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            // A body that already ended in a transport fault has nothing left to drain, as below.
            if (IsDisposed && GetTransportFault() != null)
                return;

            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            if (!TryLease(out var lease))
            {
                // Returned since the check above.
                if (GetTransportFault() != null)
                    return;

                throw CreateEndedError();
            }

            Task cleanup;
            using (lease)
            {
                if (lease.Stream.Body.HasEnded)
                    return;

                cleanup = lease.Stream.Body.BeginCleanup();
            }

            await cleanup.ConfigureAwait(false);
        }

        public void Abort()
        {
            if (!TryLease(out var lease))
                return;

            using (lease)
                _ = lease.Stream.Body.BeginCleanup();
        }

        public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            if (!TryLease(out var lease))
                throw CreateEndedError();

            Task<HttpHeaders> trailersTask;
            using (lease)
            {
                if (lease.Stream.Body.TryGetTrailers(out var trailers, out trailersTask))
                    return trailers;
            }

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
            if (!TryLease(out var lease))
                return new ValueTask(CleanupTask ?? Task.CompletedTask);

            using (lease)
                return new ValueTask(lease.Stream.Body.BeginCleanup());
        }

        // --- Producer side: the read loop, the stall scan and the dispatch. They hold the stream, so the lease always
        // succeeds for them; it keeps the rule that nothing reaches the exchange through this handle without one. ---

        internal bool IsAborted
        {
            get
            {
                if (!TryLease(out var lease))
                    return true;

                using (lease)
                    return lease.Stream.Body.IsAborted;
            }
        }

        // Tests check the accounting with these two.
        internal int BufferCapacity
        {
            get
            {
                if (!TryLease(out var lease))
                    return 0;

                using (lease)
                    return lease.Stream.Body.BufferCapacity;
            }
        }

        internal int BufferedBytes
        {
            get
            {
                if (!TryLease(out var lease))
                    return 0;

                using (lease)
                    return lease.Stream.Body.BufferedBytes;
            }
        }

        internal Http2ResponseBodyEnqueueResult OnEmptyDataFrame()
        {
            if (!TryLease(out var lease))
                return Http2ResponseBodyEnqueueResult.Aborted;

            using (lease)
                return lease.Stream.Body.OnEmptyDataFrame();
        }

        /// <inheritdoc cref="Http2ExchangeBody.TryEnqueueData"/>
        internal Http2ResponseBodyEnqueueResult TryEnqueueData(
            byte[] source,
            int offset,
            int length,
            int flowControlledLength,
            Http2FrameReadLease sourceLease = null)
        {
            if (!TryLease(out var lease))
                return Http2ResponseBodyEnqueueResult.Aborted;

            using (lease)
                return lease.Stream.Body.TryEnqueueData(source, offset, length, flowControlledLength, sourceLease);
        }

        internal void Complete()
        {
            if (!TryLease(out var lease))
                return;

            using (lease)
                lease.Stream.Body.Complete();
        }

        internal void SetTrailers(HttpHeaders trailers)
        {
            if (!TryLease(out var lease))
                return;

            using (lease)
                lease.Stream.Body.SetTrailers(trailers);
        }

        /// <inheritdoc cref="Http2ExchangeBody.Fault"/>
        internal void Fault(Exception error)
        {
            if (!TryLease(out var lease))
                return;

            using (lease)
                lease.Stream.Body.Fault(error);
        }

        internal bool IsStalled(long nowTick, long stallTimeoutMs)
        {
            if (!TryLease(out var lease))
                return false;

            using (lease)
                return lease.Stream.Body.IsStalled(nowTick, stallTimeoutMs);
        }

        // --- The body's outcome, written by Http2ExchangeBody and kept here when the exchange is reused. ---

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>The transport failure that ended the body, set at most once.</summary>
        internal Exception FaultError
        {
            get => Volatile.Read(ref _faultError);
            set => Volatile.Write(ref _faultError, value);
        }

        /// <summary>Set before the lifetime reference of the call that ended the body is released.</summary>
        internal Task CleanupTask => Volatile.Read(ref _cleanupTask);

        /// <summary>The body ended by cleanup or detach; <paramref name="cleanup"/> is null while cleanup starts.</summary>
        internal void MarkDisposed(Task cleanup = null)
        {
            Interlocked.Exchange(ref _disposed, 1);
            if (cleanup != null)
                Volatile.Write(ref _cleanupTask, cleanup);
        }

        internal void ThrowIfDisposed()
        {
            if (IsDisposed)
                ExceptionDispatchInfo.Capture(CreateEndedError()).Throw();
        }

        // ObjectDisposedException only after the caller's own Dispose (#691): a body the transport
        // faulted before aborting it (stall, cancellation, stream error) keeps reporting that fault.
        private Exception CreateEndedError() =>
            GetTransportFault() ?? new ObjectDisposedException(nameof(Http2ResponseBodySource));

        private Exception GetTransportFault() => Volatile.Read(ref _callerDisposed) == 0 ? FaultError : null;

        // Fails only after the exchange was returned, so after MarkDisposed: cleanup and detach are the only
        // releases of the body's lifetime reference.
        private bool TryLease(out Http2StreamLease lease) =>
            Http2StreamLease.TryAcquire(_stream, _rentalGeneration, out lease);
    }
}
