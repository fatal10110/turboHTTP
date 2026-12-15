using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http1
{
    // HTTP/1.1 body sources are single-consumer: one read at a time (_readInFlight refuses a second,
    // #639). Abort/Dispose may run while a read is pending: they never start another read, and the
    // reader fails the pending one with ObjectDisposedException and keeps its buffers out of the pool
    // (#656). Cancellation/error transitions are terminal.
    internal sealed class Http11ResponseBodySource : IResponseBodySource
    {
        private const int MaxChunkLineLength = 256;
        private const int DefaultDrainBufferBytes = 64 * 1024;
        private const int BufferedDrainReuseThresholdBytes = 64 * 1024;
        private const int ChunkedDrainWireBudgetMultiplier = 5;
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

        private readonly Http11ResponseParser.BufferedStreamReader _reader;
        private readonly ConnectionLease _lease;
        private readonly Http11ResponseBodyKind _bodyKind;
        private readonly bool _keepAlive;
        // Buffered collectors pass the request-timeout token here; streaming callers pass None
        // once headers are delivered so body reads are governed only by the consumer token.
        private readonly CancellationToken _transportReadToken;
        // The owning transport's lifetime (linked into _transportReadToken): once it is cancelled, a read
        // ended by _transportReadToken was ended by the transport's Dispose, not by the deadline (#858).
        private readonly CancellationToken _transportLifetimeToken;
        private readonly double _requestTimeoutSeconds;
        private readonly long? _length;
        private readonly TaskCompletionSource<HttpHeaders> _trailersSource;
        private readonly object _tokenLock = new object();
        private readonly int _drainBufferBytes;
        private readonly int _bufferedDrainReuseThresholdBytes;

        private long _remainingContentLength;
        private long _chunkBytesRemaining;
        private bool _awaitingChunkTerminator;
        private bool _awaitingChunkTrailers;
        private int _hasReadData;
        private int _readInFlight; // 1 while ReadAsync owns the reader (#639); Interlocked
        private int _terminalState; // 0 = active, 1 = completed, 2 = aborted/closed
        private CancellationTokenSource _cachedReadTokenSource;
        private CancellationToken _cachedCallerToken;
        private bool _hasCachedCallerToken;

        internal Http11ResponseBodySource(
            ParsedResponseHead head,
            ConnectionLease lease,
            CancellationToken transportReadToken,
            TimeSpan requestTimeout,
            StreamingOptions streamingOptions = null,
            CancellationToken transportLifetimeToken = default)
        {
            if (head == null)
                throw new ArgumentNullException(nameof(head));
            if (lease == null)
                throw new ArgumentNullException(nameof(lease));

            _reader = head.TransferReaderOwnership();
            _lease = lease;
            _bodyKind = head.BodyKind;
            _keepAlive = head.KeepAlive;
            _transportReadToken = transportReadToken;
            _transportLifetimeToken = transportLifetimeToken;
            _requestTimeoutSeconds = requestTimeout.TotalSeconds;
            _drainBufferBytes = streamingOptions?.DefaultStreamingReceiveBufferBytes ?? DefaultDrainBufferBytes;
            _bufferedDrainReuseThresholdBytes = streamingOptions?.BufferedDrainReuseThresholdBytes ?? BufferedDrainReuseThresholdBytes;
            if (head.BodyKind == Http11ResponseBodyKind.Chunked)
            {
                _trailersSource = new TaskCompletionSource<HttpHeaders>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (head.BodyKind == Http11ResponseBodyKind.ContentLength)
            {
                _remainingContentLength = head.ContentLength.GetValueOrDefault();
                _length = head.ContentLength.GetValueOrDefault();
            }
            else if (head.BodyKind == Http11ResponseBodyKind.Empty)
            {
                _length = 0;
            }

            if (_bodyKind == Http11ResponseBodyKind.Empty ||
                (_bodyKind == Http11ResponseBodyKind.ContentLength && _remainingContentLength == 0))
            {
                CompleteBody();
            }
        }

        public long? Length => _length;

        internal bool HasDeferredTrailersForTests => _trailersSource != null;

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = default;
            return false;
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            ThrowIfClosed();

            if (Volatile.Read(ref _hasReadData) != 0)
            {
                body = default;
                return false;
            }

            if (Volatile.Read(ref _terminalState) == 1 &&
                (_bodyKind == Http11ResponseBodyKind.Empty ||
                 (_bodyKind == Http11ResponseBodyKind.ContentLength &&
                  _length.GetValueOrDefault() == 0)))
            {
                // Empty-body cases reach terminal completion through CompleteBody(), which already
                // returned the connection lease to the pool (or disposed it for non-keepalive).
                body = default;
                return true;
            }

            body = default;
            return false;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ThrowIfClosed();
            Interlocked.Exchange(ref _hasReadData, 1);

            if (destination.IsEmpty)
                return 0;

            if (Volatile.Read(ref _terminalState) == 1)
                return 0;

            if (Interlocked.CompareExchange(ref _readInFlight, 1, 0) != 0)
                throw new InvalidOperationException("Another read of this HTTP/1.1 response body is already in progress.");

            try
            {
                try
                {
                    switch (_bodyKind)
                    {
                        case Http11ResponseBodyKind.Empty:
                            return 0;

                        case Http11ResponseBodyKind.ContentLength:
                            return await ReadContentLengthAsync(destination, ct).ConfigureAwait(false);

                        case Http11ResponseBodyKind.Chunked:
                            return await ReadChunkedAsync(destination, ct).ConfigureAwait(false);

                        case Http11ResponseBodyKind.ReadToEnd:
                            return await ReadToEndAsync(destination, ct).ConfigureAwait(false);

                        default:
                            throw new InvalidOperationException($"Unsupported HTTP/1.1 body kind: {_bodyKind}");
                    }
                }
                catch (OperationCanceledException ex)
                {
                    Exception terminalException = ex;
                    if (_transportReadToken.CanBeCanceled &&
                        _transportReadToken.IsCancellationRequested &&
                        !ct.IsCancellationRequested)
                    {
                        terminalException = CreateTimeoutException(ex);
                    }

                    TrySetTrailersException(terminalException);
                    CloseBody();
                    throw terminalException;
                }
                catch (FormatException ex)
                {
                    var wrapped = new UHttpException(new UHttpError(
                        UHttpErrorType.NetworkError,
                        $"Malformed HTTP response: {ex.Message}",
                        ex));
                    TrySetTrailersException(wrapped);
                    CloseBody();
                    throw wrapped;
                }
                catch (NotSupportedException ex)
                {
                    var wrapped = new UHttpException(new UHttpError(
                        UHttpErrorType.NetworkError,
                        $"Unsupported HTTP response: {ex.Message}",
                        ex));
                    TrySetTrailersException(wrapped);
                    CloseBody();
                    throw wrapped;
                }
                catch (IOException ex)
                {
                    Exception terminalException;
                    if (_transportReadToken.CanBeCanceled &&
                        _transportReadToken.IsCancellationRequested &&
                        !ct.IsCancellationRequested)
                    {
                        terminalException = CreateTimeoutException(ex);
                    }
                    else
                    {
                        terminalException = new UHttpException(
                            new UHttpError(UHttpErrorType.NetworkError, ex.Message, ex));
                    }

                    TrySetTrailersException(terminalException);
                    CloseBody();
                    throw terminalException;
                }
                catch (SocketException ex)
                {
                    Exception terminalException;
                    if (_transportReadToken.CanBeCanceled &&
                        _transportReadToken.IsCancellationRequested &&
                        !ct.IsCancellationRequested)
                    {
                        terminalException = CreateTimeoutException(ex);
                    }
                    else
                    {
                        terminalException = new UHttpException(
                            new UHttpError(UHttpErrorType.NetworkError, ex.Message, ex));
                    }

                    TrySetTrailersException(terminalException);
                    CloseBody();
                    throw terminalException;
                }
            }
            finally
            {
                Volatile.Write(ref _readInFlight, 0);
            }
        }

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            ThrowIfClosed();

            if (Volatile.Read(ref _terminalState) == 1)
                return;

            Interlocked.Exchange(ref _hasReadData, 1);

            var buffer = ByteArrayPool.Rent(_drainBufferBytes);
            try
            {
                while (Volatile.Read(ref _terminalState) == 0)
                {
                    var read = await ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read == 0)
                        break;
                }
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }
        }

        public void Abort()
        {
            TrySetTrailersException(CreateDisposedTrailersException());
            CloseBody();
        }

        public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            if (_trailersSource == null)
            {
                // Non-chunked HTTP/1.1 responses cannot carry trailers, so closed sources keep
                // the existing synchronous ObjectDisposedException behavior instead of a deferred TCS.
                ThrowIfClosed();
                if (Volatile.Read(ref _terminalState) == 0)
                    return DrainThenReturnEmptyAsync(ct);

                return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
            }

            if (Volatile.Read(ref _terminalState) == 0)
                return DrainThenGetTrailersAsync(ct);

            return new ValueTask<HttpHeaders>(_trailersSource.Task);
        }

        public async ValueTask DisposeAsync()
        {
            var state = Volatile.Read(ref _terminalState);
            if (state != 0)
                return;

            // A read still owns the reader (#639): draining would start a second read on it. Abort
            // instead; the reader fails the pending read with ObjectDisposedException (#656).
            if (Volatile.Read(ref _readInFlight) != 0 || !ShouldAttemptDisposeDrain())
            {
                TrySetTrailersException(CreateDisposedTrailersException());
                CloseBody();
                return;
            }

            CancellationTokenSource timeoutCts = null;
            try
            {
                timeoutCts = _transportReadToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(_transportReadToken)
                    : new CancellationTokenSource();
                timeoutCts.CancelAfter(DrainTimeout);

                var drained = await DrainWithinBudgetAsync(timeoutCts.Token).ConfigureAwait(false);
                if (!drained)
                {
                    TrySetTrailersException(CreateDisposedTrailersException());
                    CloseBody();
                }
            }
            catch
            {
                TrySetTrailersException(CreateDisposedTrailersException());
                CloseBody();
            }
            finally
            {
                timeoutCts?.Dispose();
            }
        }

        private async ValueTask<int> ReadContentLengthAsync(Memory<byte> destination, CancellationToken ct)
        {
            var remainingContentLength = Interlocked.Read(ref _remainingContentLength);
            if (remainingContentLength == 0)
                return 0;

            var effectiveToken = GetEffectiveReadToken(ct);
            var toRead = (int)Math.Min(destination.Length, remainingContentLength);
            var read = await ReadFromReaderAsync(destination.Slice(0, toRead), effectiveToken, ct).ConfigureAwait(false);
            if (read == 0)
                throw new IOException("Unexpected end of stream");

            if (Interlocked.Add(ref _remainingContentLength, -read) == 0)
                CompleteBody();

            return read;
        }

        private async ValueTask<int> ReadChunkedAsync(Memory<byte> destination, CancellationToken ct)
        {
            while (true)
            {
                if (_chunkBytesRemaining > 0)
                {
                    var readToken = GetEffectiveReadToken(ct);
                    var toRead = (int)Math.Min(destination.Length, _chunkBytesRemaining);
                    var read = await ReadFromReaderAsync(destination.Slice(0, toRead), readToken, ct).ConfigureAwait(false);
                    if (read == 0)
                        throw new IOException("Unexpected end of stream");

                    _chunkBytesRemaining -= read;
                    if (_chunkBytesRemaining == 0)
                        _awaitingChunkTerminator = true;

                    return read;
                }

                if (_awaitingChunkTerminator)
                {
                    var terminatorToken = GetEffectiveReadToken(ct);
                    await ReadExpectedCrlfAsync(terminatorToken, ct).ConfigureAwait(false);
                    _awaitingChunkTerminator = false;
                    continue;
                }

                if (_awaitingChunkTrailers)
                {
                    var trailers = await ReadChunkedTrailersAsync(ct).ConfigureAwait(false);
                    TrySetTrailersResult(trailers);
                    CompleteBody();
                    return 0;
                }

                var effectiveToken = GetEffectiveReadToken(ct);
                var chunkSize = await ReadChunkSizeAsync(
                        effectiveToken,
                        ct,
                        MaxChunkLineLength)
                    .ConfigureAwait(false);
                if (chunkSize == 0)
                {
                    _awaitingChunkTrailers = true;
                    continue;
                }

                // No size cap on a streamed body: nothing accumulates here. Buffered responses are
                // capped where they are collected (UHttpClientOptions.MaxBufferedResponseBodySize).
                _chunkBytesRemaining = chunkSize;
            }
        }

        private async ValueTask<int> ReadToEndAsync(Memory<byte> destination, CancellationToken ct)
        {
            var effectiveToken = GetEffectiveReadToken(ct);
            var read = await ReadFromReaderAsync(destination, effectiveToken, ct).ConfigureAwait(false);
            if (read == 0)
            {
                CompleteBody();
                return 0;
            }

            return read;
        }

        private async ValueTask<HttpHeaders> ReadChunkedTrailersAsync(CancellationToken ct)
        {
            var effectiveToken = GetEffectiveReadToken(ct);
            HttpHeaders trailers = null;
            int totalTrailerBytes = 0;
            while (true)
            {
                var line = await ReadLineAsync(
                        effectiveToken,
                        ct,
                        Http11ResponseParser.MaxHeaderLineLength)
                    .ConfigureAwait(false);
                if (line == null)
                {
                    // RFC 9112 Sections 7.1, 8: the trailer section ends with an empty line.
                    throw new IOException("Unexpected end of stream in HTTP response trailers");
                }

                if (line.Length == 0)
                    break;

                totalTrailerBytes += line.Length;
                if (totalTrailerBytes > Http11ResponseParser.MaxTotalTrailerBytes)
                    throw new FormatException("Response trailers exceed maximum size");

                trailers ??= new HttpHeaders();
                // Match the buffered parser path: invalid/prohibited trailers are ignored for
                // interoperability once the chunk framing itself has been validated.
                Http11ResponseParser.AddResponseTrailer(trailers, line);
            }

            return trailers == null || trailers.Count == 0
                ? HttpHeaders.Empty
                : trailers;
        }

        private async ValueTask<HttpHeaders> DrainThenReturnEmptyAsync(CancellationToken ct)
        {
            await DrainAsync(ct).ConfigureAwait(false);
            return HttpHeaders.Empty;
        }

        private async ValueTask<HttpHeaders> DrainThenGetTrailersAsync(CancellationToken ct)
        {
            await DrainAsync(ct).ConfigureAwait(false);
            return await _trailersSource.Task.ConfigureAwait(false);
        }

        private bool ShouldAttemptDisposeDrain()
        {
            if (!_keepAlive)
                return false;

            switch (_bodyKind)
            {
                case Http11ResponseBodyKind.ContentLength:
                    return Interlocked.Read(ref _remainingContentLength) <= _bufferedDrainReuseThresholdBytes;

                case Http11ResponseBodyKind.Chunked:
                    // Unread decoded length is not known up front for chunked bodies. Opt into
                    // the drain attempt here and let DrainWithinBudgetAsync enforce the 64 KB cap.
                    return true;

                default:
                    return false;
            }
        }

        private async ValueTask<bool> DrainWithinBudgetAsync(CancellationToken ct)
        {
            if (_bodyKind == Http11ResponseBodyKind.ContentLength &&
                Interlocked.Read(ref _remainingContentLength) > _bufferedDrainReuseThresholdBytes)
            {
                return false;
            }

            var buffer = ByteArrayPool.Rent(Math.Min(_drainBufferBytes, _bufferedDrainReuseThresholdBytes));
            long remainingBudget = _bufferedDrainReuseThresholdBytes;
            try
            {
                while (Volatile.Read(ref _terminalState) == 0)
                {
                    if (remainingBudget <= 0)
                        return false;

                    var maxDecodedRead = GetMaxDrainReadBytes(remainingBudget);
                    if (maxDecodedRead <= 0)
                        return false;

                    var toRead = (int)Math.Min(buffer.Length, maxDecodedRead);
                    var read = await ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read == 0)
                        return true;

                    remainingBudget -= GetDrainBudgetCharge(read);
                }

                return Volatile.Read(ref _terminalState) == 1;
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }
        }

        private ValueTask<int> ReadFromReaderAsync(
            Memory<byte> destination,
            CancellationToken effectiveToken,
            CancellationToken callerToken)
        {
            return AwaitReaderOperationAsync(
                _reader.ReadAsync(destination, effectiveToken),
                effectiveToken,
                callerToken);
        }

        private ValueTask<long> ReadChunkSizeAsync(
            CancellationToken effectiveToken,
            CancellationToken callerToken,
            int maxLength)
        {
            return AwaitReaderOperationAsync(
                _reader.ReadChunkSizeAsync(effectiveToken, maxLength),
                effectiveToken,
                callerToken);
        }

        private ValueTask<string> ReadLineAsync(
            CancellationToken effectiveToken,
            CancellationToken callerToken,
            int maxLength)
        {
            return AwaitReaderOperationAsync(
                new ValueTask<string>(_reader.ReadLineAsync(effectiveToken, maxLength)),
                effectiveToken,
                callerToken);
        }

        private ValueTask ReadExpectedCrlfAsync(
            CancellationToken effectiveToken,
            CancellationToken callerToken)
        {
            return AwaitReaderOperationAsync(
                _reader.ReadExpectedCrlfAsync(effectiveToken),
                effectiveToken,
                callerToken);
        }

        private async ValueTask<T> AwaitReaderOperationAsync<T>(
            ValueTask<T> pending,
            CancellationToken effectiveToken,
            CancellationToken callerToken)
        {
            if (!effectiveToken.CanBeCanceled || pending.IsCompleted)
                return await pending.ConfigureAwait(false);

            // The reader races a pending read against effectiveToken itself (#345): Mono and IL2CPP
            // may never end a socket read after the connection is closed, so closing the body on
            // the token is no longer what ends the wait. The body is closed once the read gave up.
            try
            {
                return await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCanceledRead(ex, effectiveToken))
            {
                CloseBody();
                throw CreateCanceledReadException(effectiveToken, callerToken);
            }
        }

        private async ValueTask AwaitReaderOperationAsync(
            ValueTask pending,
            CancellationToken effectiveToken,
            CancellationToken callerToken)
        {
            if (!effectiveToken.CanBeCanceled || pending.IsCompleted)
            {
                await pending.ConfigureAwait(false);
                return;
            }

            // The reader races a pending read against effectiveToken itself (#345): Mono and IL2CPP
            // may never end a socket read after the connection is closed, so closing the body on
            // the token is no longer what ends the wait. The body is closed once the read gave up.
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCanceledRead(ex, effectiveToken))
            {
                CloseBody();
                throw CreateCanceledReadException(effectiveToken, callerToken);
            }
        }

        // One filtered clause, not one per exception type: under IL2CPP an exception thrown by an
        // earlier clause of a filtered try is caught by a later one (#320).
        private static bool IsCanceledRead(Exception ex, CancellationToken effectiveToken) =>
            effectiveToken.IsCancellationRequested &&
            (ex is OperationCanceledException || ex is ObjectDisposedException || ex is IOException);

        private static OperationCanceledException CreateCanceledReadException(
            CancellationToken effectiveToken,
            CancellationToken callerToken)
        {
            if (callerToken.CanBeCanceled && callerToken.IsCancellationRequested)
                return new OperationCanceledException(callerToken);

            return new OperationCanceledException(effectiveToken);
        }

        private long GetDrainBudgetCharge(int decodedBytesRead)
        {
            if (decodedBytesRead <= 0)
                return 0;

            if (_bodyKind != Http11ResponseBodyKind.Chunked)
                return decodedBytesRead;

            // Chunked drains need to budget for on-wire framing, not just decoded payload bytes.
            // A 1-byte chunk consumes 5 bytes on the wire ("1\\r\\n" + data + "\\r\\n"), so use
            // that worst-case multiplier to keep the keep-alive reuse probe conservative.
            return (long)decodedBytesRead * ChunkedDrainWireBudgetMultiplier;
        }

        private long GetMaxDrainReadBytes(long remainingBudget)
        {
            if (_bodyKind != Http11ResponseBodyKind.Chunked)
                return remainingBudget;

            if (remainingBudget < ChunkedDrainWireBudgetMultiplier)
                return 0;

            return remainingBudget / ChunkedDrainWireBudgetMultiplier;
        }

        private CancellationToken GetEffectiveReadToken(CancellationToken ct)
        {
            if (!_transportReadToken.CanBeCanceled || !ct.CanBeCanceled || ct == _transportReadToken)
                return _transportReadToken.CanBeCanceled ? _transportReadToken : ct;

            lock (_tokenLock)
            {
                if (_cachedReadTokenSource != null &&
                    _hasCachedCallerToken &&
                    _cachedCallerToken == ct)
                {
                    return _cachedReadTokenSource.Token;
                }

                _cachedReadTokenSource?.Dispose();
                _cachedReadTokenSource = CancellationTokenSource.CreateLinkedTokenSource(ct, _transportReadToken);
                _cachedCallerToken = ct;
                _hasCachedCallerToken = true;
                return _cachedReadTokenSource.Token;
            }
        }

        private void CompleteBody()
        {
            if (Interlocked.CompareExchange(ref _terminalState, 1, 0) != 0)
                return;

            DisposeCachedReadTokenSource();

            // RFC 9112 Section 9.3: bytes past a self-delimited message leave the connection state
            // unknown (a desync or a smuggled response), so it is closed, not reused (#643). Read
            // before Dispose, which leaves _start/_end as they are. Bytes still in the kernel or in
            // TLS are not visible here; TcpConnectionPool.HasUnexpectedData stays best effort.
            bool unreadBytes = _reader.HasBufferedData;
            _reader.Dispose();
            if (_keepAlive && !unreadBytes)
            {
                _lease.ReturnToPool();
                return;
            }

            _lease.Dispose();
        }

        private void CloseBody()
        {
            if (Interlocked.CompareExchange(ref _terminalState, 2, 0) != 0)
                return;

            DisposeCachedReadTokenSource();
            _reader.Dispose();
            _lease.Dispose();
        }

        private void ThrowIfClosed()
        {
            if (Volatile.Read(ref _terminalState) == 2)
                throw new ObjectDisposedException(nameof(Http11ResponseBodySource));
        }

        private void DisposeCachedReadTokenSource()
        {
            CancellationTokenSource toDispose;
            lock (_tokenLock)
            {
                toDispose = _cachedReadTokenSource;
                _cachedReadTokenSource = null;
                _cachedCallerToken = default;
                _hasCachedCallerToken = false;
            }

            toDispose?.Dispose();
        }

        private UHttpException CreateTimeoutException(Exception inner)
        {
            if (_transportLifetimeToken.IsCancellationRequested)
            {
                // The transport was disposed: the deadline did not fire, so this is not a Timeout (#858).
                return new UHttpException(new UHttpError(
                    UHttpErrorType.NetworkError,
                    "The transport was disposed while the request was in flight.",
                    inner));
            }

            return new UHttpException(new UHttpError(
                UHttpErrorType.Timeout,
                $"Request timed out after {_requestTimeoutSeconds}s",
                inner));
        }

        private void TrySetTrailersResult(HttpHeaders trailers)
        {
            if (_trailersSource == null)
                return;

            _trailersSource.TrySetResult(trailers ?? HttpHeaders.Empty);
        }

        private void TrySetTrailersException(Exception exception)
        {
            if (_trailersSource == null || exception == null)
                return;

            // Marked observed: most callers never ask for trailers, and an unobserved faulted task raises
            // TaskScheduler.UnobservedTaskException when it is collected (Unity logs it as an error).
            // GetTrailersAsync still throws the exception.
            if (_trailersSource.TrySetException(exception))
                _ = _trailersSource.Task.Exception;
        }

        private static ObjectDisposedException CreateDisposedTrailersException()
        {
            return new ObjectDisposedException(nameof(Http11ResponseBodySource));
        }
    }
}
