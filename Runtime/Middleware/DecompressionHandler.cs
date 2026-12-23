using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    internal sealed class DecompressionHandler : IHttpHandler
    {
        /// <summary>
        /// Most content codings a response may stack (#783), counted over every <c>Content-Encoding</c> field line;
        /// <c>identity</c> does not count. Real servers apply one coding, rarely two; a longer chain only multiplies
        /// decoder state and work, so it fails before any decoder is created.
        /// </summary>
        internal const int MaxContentCodings = 3;

        private const int PartialContentStatusCode = 206;

        // The chain of a single coding, nearly every compressed response (#775). Shared: never written.
        private static readonly CompressionKind[] s_gzipChain = { CompressionKind.Gzip };
        private static readonly CompressionKind[] s_deflateChain = { CompressionKind.Deflate };

        private readonly IHttpHandler _inner;
        // The one size limit (#773): it caps the decoded body and, through the budget, the compressed input too.
        private readonly long _maxDecompressedBodySizeBytes;
        private readonly long _maxIntermediateBytes;
        private readonly CancellationToken _cancellationToken;

        // Written by OnRequestStart, read by OnResponseStartAsync of the same dispatch.
        private int _isHeadRequest;

        internal enum CompressionKind
        {
            Gzip,
            Deflate
        }

        private enum CompressionResolution
        {
            PassThrough,
            Decode,
            TooManyCodings
        }

        /// <param name="inner">The next handler.</param>
        /// <param name="maxDecompressedBodySizeBytes">
        /// Decoded-size limit. The same value caps the compressed input (a known Content-Length is checked before
        /// decoding); there is no separate compressed-size setting.
        /// </param>
        /// <param name="cancellationToken">
        /// The dispatch token, observed while a buffered body is decoded inside <see cref="OnResponseStartAsync"/>.
        /// </param>
        internal DecompressionHandler(
            IHttpHandler inner,
            long maxDecompressedBodySizeBytes,
            CancellationToken cancellationToken = default)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (maxDecompressedBodySizeBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDecompressedBodySizeBytes),
                    maxDecompressedBodySizeBytes,
                    "Must be > 0.");
            }

            _maxDecompressedBodySizeBytes = maxDecompressedBodySizeBytes;
            // #774: the inner layers of a chain may together inflate MaxContentCodings times the decoded limit, room
            // for every inner layer of an allowed chain even when a coding grows its input (incompressible data).
            _maxIntermediateBytes = maxDecompressedBodySizeBytes > long.MaxValue / MaxContentCodings
                ? long.MaxValue
                : maxDecompressedBodySizeBytes * MaxContentCodings;
            _cancellationToken = cancellationToken;
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            Volatile.Write(ref _isHeadRequest, request != null && request.Method == HttpMethod.HEAD ? 1 : 0);
            _inner.OnRequestStart(request, context);
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            CompressionKind[] compressionChain = null;
            var resolution = CompressionResolution.PassThrough;
            if (body != null && statusCode != PartialContentStatusCode && !HasNoContent(statusCode, body, context))
                resolution = ResolveCompression(headers, out compressionChain);

            if (resolution == CompressionResolution.PassThrough)
            {
                // RFC 9110 sections 6.4.1, 9.3.2, 15.4.5: HEAD responses and 1xx/204/304 carry no content, so
                // Content-Encoding describes the selected representation, not bytes on the wire. Forward the
                // response and its headers untouched instead of failing to decode an empty body.
                // RFC 9110 sections 14.2 and 15.3.7: a 206 carries a part of the (coded) selected representation,
                // which cannot be decoded on its own; it is forwarded undecoded with Content-Encoding,
                // Content-Range and Content-Length intact (#784).
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            if (resolution == CompressionResolution.TooManyCodings)
            {
                // #783: fail before any decoder (and its buffers) exists; the body is never read.
                body.Abort();
                _inner.OnResponseError(
                    CreateDecompressionError(
                        new InvalidDataException(
                            $"Content-Encoding lists more than {MaxContentCodings} content codings.")),
                    context);
                return;
            }

            if (body.Length.HasValue && body.Length.Value > _maxDecompressedBodySizeBytes)
            {
                body.Abort();
                _inner.OnResponseError(
                    CreateDecompressionError(
                        new DecompressionLimitException(
                            $"Compressed response body exceeded the maximum size ({_maxDecompressedBodySizeBytes} bytes).")),
                    context);
                return;
            }

            var forwardHeaders = headers?.Clone() ?? new HttpHeaders();
            forwardHeaders.Remove("Content-Encoding");
            forwardHeaders.Remove("Content-Length");

            if (body.TryGetBufferedData(out var compressed))
            {
                SegmentedResponseBodySource bufferedBody = null;
                try
                {
                    var trailers = await body.GetTrailersAsync(CancellationToken.None).ConfigureAwait(false);
                    var decompressed = DecompressBufferedBody(
                        compressed,
                        compressionChain,
                        _maxDecompressedBodySizeBytes,
                        CreateBudget(_cancellationToken));
                    try
                    {
                        bufferedBody = new SegmentedResponseBodySource(decompressed, trailers);
                    }
                    catch
                    {
                        decompressed.Dispose();
                        throw;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is IOException)
                {
                    body.Abort();
                    _inner.OnResponseError(CreateDecompressionError(ex), context);
                    return;
                }
                finally
                {
                    try
                    {
                        await body.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // The decoded segments are not handed on: return them before the failure propagates.
                        bufferedBody?.Abort();
                        throw;
                    }
                }

                try
                {
                    await _inner.OnResponseStartAsync(statusCode, forwardHeaders, bufferedBody, context)
                        .ConfigureAwait(false);
                    bufferedBody = null;
                }
                catch
                {
                    if (bufferedBody != null)
                        await bufferedBody.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                return;
            }

            var decompressedBody = new DecompressionBodySource(
                body,
                compressionChain,
                _maxDecompressedBodySizeBytes,
                CreateBudget(CancellationToken.None));

            try
            {
                await _inner.OnResponseStartAsync(
                        statusCode,
                        forwardHeaders,
                        decompressedBody,
                        context)
                    .ConfigureAwait(false);
                decompressedBody = null;
            }
            catch
            {
                decompressedBody?.Abort();
                throw;
            }
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            _inner.OnResponseError(error, context);
        }

        private bool HasNoContent(int statusCode, IResponseBodySource body, RequestContext context)
        {
            if (statusCode < 200 || statusCode == 204 || statusCode == 304)
                return true;

            if (Volatile.Read(ref _isHeadRequest) != 0 ||
                (context?.Request != null && context.Request.Method == HttpMethod.HEAD))
            {
                return true;
            }

            if (body.Length.HasValue && body.Length.Value == 0)
                return true;

            return body.TryGetBufferedData(out var buffered) && buffered.IsEmpty;
        }

        private DecompressionBudget CreateBudget(CancellationToken cancellationToken)
        {
            return new DecompressionBudget(_maxDecompressedBodySizeBytes, _maxIntermediateBytes, cancellationToken);
        }

        /// <summary>
        /// Decodes a buffered body into pooled 16 KB segments (#74): no growing contiguous buffer and no final
        /// copy, so the peak is the decoded size plus one segment. The limit is checked before a segment is
        /// added; at the limit a one-byte probe tells a complete body from one that would exceed it. The caller
        /// owns the returned buffer; on failure its segments are returned here. The budget bounds the input and
        /// intermediate work of every layer and carries the dispatch token, checked before every source read
        /// and every output step (#774).
        /// </summary>
        private static SegmentedBuffer DecompressBufferedBody(
            ReadOnlyMemory<byte> compressed,
            CompressionKind[] compressionChain,
            long maxDecompressedBodySizeBytes,
            DecompressionBudget budget)
        {
            var output = new SegmentedBuffer();
            try
            {
                // Every gzip/zlib layer validates its trailers and reads its input to the end (InflateLayerStream).
                using var compressedStream = new ReadOnlySequenceStream(new ReadOnlySequence<byte>(compressed));
                using var decompressionStream = CreateDecompressionStream(
                    compressedStream,
                    compressionChain,
                    budget,
                    compressed.Length);

                DecodeToEnd(decompressionStream, output, maxDecompressedBodySizeBytes, budget);
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Reads <paramref name="decoder"/> to its end into <paramref name="output"/>, straight into the segment
        /// arrays: a decoder without a span override would rent an array and copy every span read (#778).
        /// </summary>
        /// <exception cref="DecompressionLimitException">The decoded body exceeds the limit.</exception>
        internal static void DecodeToEnd(
            Stream decoder,
            SegmentedBuffer output,
            long maxDecompressedBodySizeBytes,
            DecompressionBudget budget)
        {
            while (true)
            {
                budget.ThrowIfCancellationRequested();
                var remainingBudget = maxDecompressedBodySizeBytes - output.Length;
                if (remainingBudget <= 0)
                {
                    if (decoder.Read(new byte[1], 0, 1) > 0)
                    {
                        throw new DecompressionLimitException(
                            $"Response decompression exceeded the maximum size ({maxDecompressedBodySizeBytes} bytes).");
                    }

                    return;
                }

                if (!MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)output.GetWriteMemory(), out var segment))
                    throw new InvalidOperationException("Segmented buffer memory must be array-backed.");

                var read = decoder.Read(segment.Array, segment.Offset, (int)Math.Min(segment.Count, remainingBudget));
                if (read <= 0)
                    return;

                output.Advance(read);
            }
        }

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
                _decompressionStream = CreateDecompressionStream(_compressedStream, compressionChain, budget, inner.Length);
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
                        throw CreateDecompressionError(ex);
                    }
                    catch (IOException ex)
                    {
                        Abort();
                        throw CreateDecompressionError(ex);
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
                throw CreateDecompressionError(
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

            private sealed class BodySourceStream : Stream
            {
                private readonly IResponseBodySource _inner;
                private readonly DecompressionBudget _budget;
                private int _disposed;

                internal BodySourceStream(IResponseBodySource inner, DecompressionBudget budget)
                {
                    _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                    _budget = budget ?? throw new ArgumentNullException(nameof(budget));
                }

                public override bool CanRead => Volatile.Read(ref _disposed) == 0;

                public override bool CanSeek => false;

                public override bool CanWrite => false;

                public override long Length => throw new NotSupportedException();

                public override long Position
                {
                    get => throw new NotSupportedException();
                    set => throw new NotSupportedException();
                }

                public override void Flush()
                {
                }

                public override Task FlushAsync(CancellationToken cancellationToken)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }

                // Asynchronous only (#788): the decoder awaits ReadAsync and never reads this stream synchronously, so
                // there is no synchronous bridge that could park a thread on a pending network read.
                public override int Read(byte[] buffer, int offset, int count)
                {
                    throw new NotSupportedException("The compressed body is read asynchronously only.");
                }

                public override int Read(Span<byte> buffer)
                {
                    throw new NotSupportedException("The compressed body is read asynchronously only.");
                }

                public override Task<int> ReadAsync(
                    byte[] buffer,
                    int offset,
                    int count,
                    CancellationToken cancellationToken)
                {
                    ValidateReadArguments(buffer, offset, count);
                    ThrowIfDisposed();
                    return _inner.ReadAsync(
                            new Memory<byte>(buffer, offset, count),
                            cancellationToken)
                        .AsTask();
                }

                public override ValueTask<int> ReadAsync(
                    Memory<byte> buffer,
                    CancellationToken cancellationToken = default)
                {
                    ThrowIfDisposed();
                    return _inner.ReadAsync(buffer, cancellationToken);
                }

                public override long Seek(long offset, SeekOrigin origin)
                {
                    throw new NotSupportedException();
                }

                public override void SetLength(long value)
                {
                    throw new NotSupportedException();
                }

                public override void Write(byte[] buffer, int offset, int count)
                {
                    throw new NotSupportedException();
                }

                public override void Write(ReadOnlySpan<byte> buffer)
                {
                    throw new NotSupportedException();
                }

                public override Task WriteAsync(
                    byte[] buffer,
                    int offset,
                    int count,
                    CancellationToken cancellationToken)
                {
                    throw new NotSupportedException();
                }

                public override ValueTask WriteAsync(
                    ReadOnlyMemory<byte> buffer,
                    CancellationToken cancellationToken = default)
                {
                    throw new NotSupportedException();
                }

                protected override void Dispose(bool disposing)
                {
                    Interlocked.Exchange(ref _disposed, 1);
                    base.Dispose(disposing);
                }

                public override ValueTask DisposeAsync()
                {
                    Interlocked.Exchange(ref _disposed, 1);
                    return default;
                }

                private void ThrowIfDisposed()
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        throw new ObjectDisposedException(nameof(BodySourceStream));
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

        private static Stream CreateDecompressionStream(
            Stream compressedStream,
            CompressionKind[] compressionChain,
            DecompressionBudget budget,
            long? compressedLength)
        {
            // Content-Encoding lists codings in the order they were applied (RFC 9110 section 8.4), so the last
            // one wraps the wire bytes. The caller owns compressedStream; every decoder created here owns the
            // decoder below it, so disposing the returned stream releases the whole chain. The first decoder reads
            // the wire bytes; every later one reads intermediate output, both charged to the shared budget.
            Stream current = compressedStream;
            var wire = true;
            for (int i = compressionChain.Length - 1; i >= 0; i--)
            {
                // Only the wire length is known (it sizes the input buffer); a layer's decoded length is not.
                current = CreateSingleDecompressionStream(
                    current,
                    compressionChain[i],
                    wire,
                    budget,
                    wire ? compressedLength : null);
                wire = false;
            }

            return current;
        }

        private static Stream CreateSingleDecompressionStream(
            Stream compressedStream,
            CompressionKind compression,
            bool wire,
            DecompressionBudget budget,
            long? sourceLength)
        {
            // Only the wire stream is owned by the caller (leaveOpen); every decoder owns the decoder below it.
            switch (compression)
            {
                case CompressionKind.Gzip:
                    // Member-aware gzip decoder (RFC 1952 section 2.2): checks every member's CRC32 + ISIZE itself,
                    // because Unity's Mono GZipStream can report a truncated member as a clean end of stream.
                    return new InflateLayerStream(compressedStream, leaveOpen: wire, gzip: true, budget, wire, sourceLength);
                case CompressionKind.Deflate:
                    // RFC 9110 section 8.4.1.2: zlib (RFC 1950) with its Adler-32 checked; raw DEFLATE as fallback.
                    return new InflateLayerStream(compressedStream, leaveOpen: wire, gzip: false, budget, wire, sourceLength);
                default:
                    throw new InvalidOperationException("Compression mode is not active.");
            }
        }

        /// <summary>
        /// Maps a decode failure to the error type Core uses for the same class (#781, #780): a limit derived from
        /// the configured maximum decompressed size (<see cref="DecompressionLimitException"/>) is
        /// <see cref="UHttpErrorType.LimitExceeded"/>, like a buffered body over
        /// <c>MaxBufferedResponseBodySize</c> (not retryable: the same response exceeds it again). Every other
        /// failure is malformed response content (a truncated or corrupt coding, a coding chain over
        /// <see cref="MaxContentCodings"/>, a failed read of the coded body) and is
        /// <see cref="UHttpErrorType.NetworkError"/>, the type the transport gives a malformed or truncated
        /// identity response, so retry policies treat a cut gzip body like a cut identity body. The message carries
        /// the decoder's own reason (for example "GZIP payload is truncated."); decoder messages hold no body bytes.
        /// </summary>
        private static UHttpException CreateDecompressionError(Exception ex)
        {
            if (IsLimitFailure(ex))
            {
                return new UHttpException(
                    new UHttpError(
                        UHttpErrorType.LimitExceeded,
                        "Response decompression exceeded a size limit: " + ex.Message,
                        ex));
            }

            return new UHttpException(
                new UHttpError(UHttpErrorType.NetworkError, "Response decompression failed: " + ex.Message, ex));
        }

        private static bool IsLimitFailure(Exception ex)
        {
            // A wrapping stream may report the limit of the layer below as its inner exception.
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is DecompressionLimitException)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Builds the coding chain from every <c>Content-Encoding</c> field line in order: RFC 9110 section 5.3
        /// combines field lines of one name into a single comma-separated list, and section 8.4 lists the codings
        /// in the order they were applied (#782). Any coding this handler cannot decode passes the response through
        /// untouched; a chain longer than <see cref="MaxContentCodings"/> (<c>identity</c> not counted) resolves to
        /// <see cref="CompressionResolution.TooManyCodings"/> without growing past the cap (#783).
        /// </summary>
        private static CompressionResolution ResolveCompression(
            HttpHeaders headers,
            out CompressionKind[] compressionChain)
        {
            compressionChain = Array.Empty<CompressionKind>();
            if (headers == null)
                return CompressionResolution.PassThrough;

            var fieldLines = headers.GetFieldValues("Content-Encoding");
            if (fieldLines.Count == 0)
                return CompressionResolution.PassThrough;

            Span<CompressionKind> resolved = stackalloc CompressionKind[MaxContentCodings];
            var count = 0;
            // The shared list rule (#654): every field line, OWS-only trimming, empty members ignored.
            var codings = new HttpFieldListTokenizer(fieldLines);
            while (codings.MoveNext())
            {
                if (!TryParseCompressionKind(codings.Current, out var compression))
                {
                    // An unknown coding anywhere in the combined list: the body cannot be decoded here.
                    return CompressionResolution.PassThrough;
                }

                if (compression.HasValue)
                {
                    // Keep scanning past the cap: an unknown coding later in the list still passes through.
                    if (count < MaxContentCodings)
                    {
                        resolved[count] = compression.Value;
                        count++;
                    }
                    else
                    {
                        count = MaxContentCodings + 1;
                    }
                }
            }

            if (count == 0)
                return CompressionResolution.PassThrough;

            if (count > MaxContentCodings)
                return CompressionResolution.TooManyCodings;

            if (count == 1)
                compressionChain = resolved[0] == CompressionKind.Gzip ? s_gzipChain : s_deflateChain;
            else
                compressionChain = resolved.Slice(0, count).ToArray();

            return CompressionResolution.Decode;
        }

        private static bool TryParseCompressionKind(ReadOnlySpan<char> token, out CompressionKind? compression)
        {
            if (token.Equals("gzip".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                token.Equals("x-gzip".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                compression = CompressionKind.Gzip;
                return true;
            }

            if (token.Equals("deflate".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                compression = CompressionKind.Deflate;
                return true;
            }

            if (token.Equals("identity".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                compression = null;
                return true;
            }

            compression = null;
            return false;
        }
    }
}
