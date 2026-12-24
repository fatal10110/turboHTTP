using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    internal sealed class DecompressionBodySource : IResponseBodySource
    {
        private const int DecodeToEndBufferBytes = 16 * 1024;

        private readonly IResponseBodySource _inner;
        private readonly long _maxDecompressedBodySizeBytes;
        private readonly BodySourceStream _compressedStream;
        private readonly Stream _decompressionStream;
        private readonly DecompressionBudget _budget;

        // Lifecycle (#779, #777): Open -> Disposing (DisposeAsync) -> Closed, or Open/Disposing -> Closed (Abort).
        // DisposeAsync hands the inner source its own DisposeAsync (which may drain the connection under the
        // transport's bound); an Abort while that runs still reaches the inner source, once.
        private const int LifecycleOpen = 0;
        private const int LifecycleDisposing = 1;
        private const int LifecycleClosed = 2;

        private long _bytesRead;
        private int _completed;
        private int _lifecycle;
        private int _disposed;

        // #776: the decoder chain has one owner at a time. A read in flight owns it until it unwinds; Abort and
        // DisposeAsync release it only when no read is in flight, else the read releases it on its way out.
        // Both sides write with a full fence (Interlocked) before they read the other side's field, so at least
        // one of them sees the other and the chain is always released, exactly once (_streamsReleased).
        private int _readsInFlight;
        private int _streamsReleased;

        internal DecompressionBodySource(
            IResponseBodySource inner,
            CompressionKind[] compressionChain,
            long maxDecompressedBodySizeBytes,
            DecompressionBudget budget)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _budget = budget ?? throw new ArgumentNullException(nameof(budget));
            if (compressionChain == null)
                throw new ArgumentNullException(nameof(compressionChain));
            if (maxDecompressedBodySizeBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDecompressedBodySizeBytes),
                    maxDecompressedBodySizeBytes,
                    "Must be > 0.");
            }

            _maxDecompressedBodySizeBytes = maxDecompressedBodySizeBytes;
            // No read-ahead stream in between: the wire layer buffers its own input, and every read reaches the
            // inner source through BodySourceStream.ReadAsync (#788).
            _compressedStream = new BodySourceStream(inner, budget);
            _decompressionStream = DecompressionHandler.CreateDecompressionStream(_compressedStream, compressionChain, budget, inner.Length);
        }

        public long? Length
        {
            get
            {
                ThrowIfDisposed();
                return null;
            }
        }

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            ThrowIfDisposed();
            data = default;
            return false;
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            ThrowIfDisposed();
            body = default;
            return false;
        }

        /// <summary>Test view (#776): true once the decoder chain was released.</summary>
        internal bool DecoderReleased => Volatile.Read(ref _streamsReleased) != 0;

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            if (destination.IsEmpty)
                return 0;

            if (Volatile.Read(ref _completed) != 0)
                return 0;

            // #776: publish the read before using the chain, then re-check: an Abort that ran before this
            // increment released the chain and set _disposed first, so the check below stops this read.
            Interlocked.Increment(ref _readsInFlight);
            try
            {
                ThrowIfDisposed();

                // Synchronous source reads inside the chain have no token argument; they observe this read's (#774).
                _budget.CancellationToken = ct;
                try
                {
                    var remainingBudget = _maxDecompressedBodySizeBytes - Interlocked.Read(ref _bytesRead);
                    if (remainingBudget <= 0)
                        return await ProbePastLimitAsync(ct).ConfigureAwait(false);

                    var boundedDestination = destination.Slice(
                        0,
                        (int)Math.Min(destination.Length, remainingBudget));

                    var read = await ReadFromDecompressionStreamAsync(boundedDestination, ct).ConfigureAwait(false);

                    // An Abort or dispose while this read was in flight ends it with an exception (#776).
                    ThrowIfDisposed();
                    if (read == 0)
                    {
                        Volatile.Write(ref _completed, 1);
                        return 0;
                    }

                    var totalRead = Interlocked.Add(ref _bytesRead, read);
                    if (totalRead > _maxDecompressedBodySizeBytes)
                        ThrowLimitExceeded();

                    return read;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (UHttpException)
                {
                    Abort();
                    throw;
                }
                catch (InvalidDataException ex)
                {
                    Abort();
                    throw DecompressionHandler.CreateDecompressionError(ex);
                }
                catch (IOException ex)
                {
                    Abort();
                    throw DecompressionHandler.CreateDecompressionError(ex);
                }
            }
            finally
            {
                // The last read out releases the chain when an Abort or dispose came while it was in flight.
                if (Interlocked.Decrement(ref _readsInFlight) == 0 &&
                    Volatile.Read(ref _lifecycle) != LifecycleOpen)
                {
                    ReleaseStreams();
                }
            }
        }

        /// <summary>
        /// Discards the rest of the body without decoding it (#777): the decoded bytes would be thrown away, so
        /// the inner source drains its own framing (and decides about connection reuse) instead of the decoder
        /// inflating the remainder. The skipped part is not validated, like an early dispose.
        /// </summary>
        public async ValueTask DrainAsync(CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            if (Volatile.Read(ref _completed) != 0)
                return;

            await _inner.DrainAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref _completed, 1);
        }

        public void Abort()
        {
            var previous = Interlocked.CompareExchange(ref _lifecycle, LifecycleClosed, LifecycleOpen);
            if (previous == LifecycleOpen)
            {
                // #776: aborting the inner source ends a pending read; the decoder chain is released here only
                // when no read is in flight, else by that read as it unwinds (never under a running inflater).
                Interlocked.Exchange(ref _disposed, 1);
                try
                {
                    _inner.Abort();
                }
                finally
                {
                    ReleaseStreamsIfIdle();
                }

                return;
            }

            // While DisposeAsync waits on the inner source's own dispose (which may drain the connection), Abort
            // still tears the inner source down (#779). DisposeAsync already released (or handed off) the
            // decoder streams.
            if (previous == LifecycleDisposing &&
                Interlocked.CompareExchange(ref _lifecycle, LifecycleClosed, LifecycleDisposing) == LifecycleDisposing)
            {
                _inner.Abort();
            }
        }

        /// <summary>
        /// Trailers end the message, so a body not read to its end is decoded to the end first: its CRC32/ISIZE
        /// or Adler-32 trailer is checked and a truncated or corrupt body fails here instead of yielding the
        /// trailers of a body that did not decode (#777 keeps decode-to-end only on this path).
        /// </summary>
        public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            if (Volatile.Read(ref _completed) == 0)
                await DecodeToEndAsync(ct).ConfigureAwait(false);

            return await _inner.GetTrailersAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Releases the decoder and delegates to the inner source's <see cref="IResponseBodySource.DisposeAsync"/>
        /// (#777): the transport decides between a bounded drain for reuse and closing the connection (RFC 9112
        /// section 9.3), and nothing is inflated after the consumer stopped reading.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _lifecycle, LifecycleDisposing, LifecycleOpen) != LifecycleOpen)
                return;

            Interlocked.Exchange(ref _disposed, 1);
            ReleaseStreamsIfIdle();

            var disposed = false;
            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
                disposed = true;
            }
            catch
            {
                // Handled below: a dispose that cannot complete aborts the inner source.
            }

            // An Abort while the inner source disposed already ended it.
            if (Interlocked.CompareExchange(ref _lifecycle, LifecycleClosed, LifecycleDisposing) != LifecycleDisposing)
                return;

            // Abort is the terminal transport-side release primitive when DisposeAsync could not complete.
            if (!disposed)
                _inner.Abort();
        }

        private async ValueTask DecodeToEndAsync(CancellationToken ct)
        {
            var buffer = ByteArrayPool.Rent(DecodeToEndBufferBytes);
            try
            {
                while (await ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false) != 0)
                {
                }
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }
        }

        private async ValueTask<int> ProbePastLimitAsync(CancellationToken ct)
        {
            var overflowProbe = new byte[1];
            var read = await ReadFromDecompressionStreamAsync(overflowProbe, ct).ConfigureAwait(false);
            ThrowIfDisposed();
            if (read == 0)
            {
                Volatile.Write(ref _completed, 1);
                return 0;
            }

            ThrowLimitExceeded();
            return 0;
        }

        private void ThrowLimitExceeded()
        {
            Abort();
            throw DecompressionHandler.CreateDecompressionError(
                new DecompressionLimitException(
                    $"Response decompression exceeded the maximum size ({_maxDecompressedBodySizeBytes} bytes)."));
        }

        private ValueTask<int> ReadFromDecompressionStreamAsync(
            Memory<byte> destination,
            CancellationToken ct)
        {
            // The decoder awaits the inner source and runs the platform inflater only over buffered input
            // (#788, #791), so no thread waits on the network and no offload is needed on a pumping thread.
            return _decompressionStream.ReadAsync(destination, ct);
        }

        private void ReleaseStreamsIfIdle()
        {
            if (Volatile.Read(ref _readsInFlight) == 0)
                ReleaseStreams();
        }

        private void ReleaseStreams()
        {
            if (Interlocked.Exchange(ref _streamsReleased, 1) != 0)
                return;

            // Disposal runs after the body outcome is already decided: a truncation or trailer failure was
            // thrown from ReadAsync (and surfaced to the consumer) before Abort() reaches this point, so a
            // dispose-time failure cannot mask it. Record it in the diagnostic sink instead of swallowing it
            // silently (#180).
            try
            {
                _decompressionStream.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP][Decompression] Decompression stream dispose failed", ex);
            }

            try
            {
                _compressedStream.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP][Decompression] Compressed stream dispose failed", ex);
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(DecompressionBodySource));
        }
    }
}
