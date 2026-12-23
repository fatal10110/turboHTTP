using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Http1
{
    // HTTP/1.1 body sources are single-consumer: one read at a time (_readInFlight refuses a second,
    // #639). Abort/Dispose may run while a read is pending: they never start another read, and the
    // reader fails the pending one with ObjectDisposedException and keeps its buffers out of the pool
    // (#656). Cancellation/error transitions are terminal.
    //
    // The framing lives in Http11BodyDecoder (pure, over the reader); this type owns the body's
    // lifecycle: the single-read gate, the dispose-drain policy, the read deadline and its error
    // mapping, the trailers task, and settling the connection exactly once through a callback (#675).
    internal sealed class Http11ResponseBodySource : IResponseBodySource
    {
        private const int DefaultDrainReadBytes = 64 * 1024;
        private const int BufferedDrainReuseThresholdBytes = 64 * 1024;
        private const int ChunkedDrainWireBudgetMultiplier = 5;
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

        // Settles a ConnectionLease: reusable = back to the pool, otherwise closed. Static, so the
        // lease path allocates no delegate.
        private static readonly Action<object, bool> SettleLease = static (state, reusable) =>
        {
            var lease = (ConnectionLease)state;
            if (reusable)
                lease.ReturnToPool();
            else
                lease.Dispose();
        };

        private readonly Http11BodyDecoder _decoder;
        private readonly Action<object, bool> _settleConnection;
        private readonly object _settleState;
        private readonly Http11ResponseBodyKind _bodyKind;
        private readonly bool _keepAlive;
        // Buffered collectors pass the request-timeout token here; streaming callers pass None
        // once headers are delivered so body reads are governed only by the consumer token.
        private readonly CancellationToken _transportReadToken;
        // The owning transport's lifetime (linked into _transportReadToken): once it is cancelled, a read
        // ended by _transportReadToken was ended by the transport's Dispose, not by the deadline (#858).
        private readonly CancellationToken _transportLifetimeToken;
        // The caller token already linked into _transportReadToken (default: none). A read with it needs no
        // second linked source (#642), until _requestScopeEnded: the dispatch then disposes the source of
        // _transportReadToken, which cuts that link.
        private readonly CancellationToken _linkedCallerToken;
        private readonly TimeSpan _requestTimeout;
        private readonly long? _length;
        private readonly TaskCompletionSource<HttpHeaders> _trailersSource;
        private readonly object _tokenLock = new object();
        private readonly int _drainReadBytes;
        private readonly int _bufferedDrainReuseThresholdBytes;
        // StreamingOptions.StreamingResponseIdleTimeoutMs for a streamed body (0: off). Each read arms
        // _idleReadTokenSource (linked to that read's token) for this long and disarms it when the read
        // returns; a read the timer ended is a Timeout and closes the body (#1227).
        private readonly int _idleReadTimeoutMs;
        // The lease's socket, for the chunked dispose drain's Socket.Available probe (#641); null when
        // the connection is settled through a callback.
        private readonly Socket _socket;

        private int _hasReadData;
        private int _readInFlight; // 1 while ReadAsync owns the reader (#639); Interlocked
        private int _terminalState; // 0 = active, 1 = completed, 2 = aborted/closed
        private CancellationTokenSource _cachedReadTokenSource;
        private CancellationToken _cachedCallerToken;
        private bool _hasCachedCallerToken;
        private bool _requestScopeEnded; // Volatile: written by the dispatch, read by the body's reader
        // Guarded by _tokenLock; disposed only under it, by Arm (replacing it) or a terminal transition.
        private CancellationTokenSource _idleReadTokenSource;
        private CancellationToken _idleReadParentToken;

        /// <summary>
        /// Most bytes one drain read discards: <see cref="StreamingOptions.DefaultStreamingReceiveBufferBytes"/>,
        /// 64 KiB without options (#637). They are discarded inside the reader: a drain rents no buffer (#638).
        /// </summary>
        internal int DrainReadBytes => _drainReadBytes;

        /// <summary>
        /// A body whose connection is <paramref name="lease"/>: returned to the pool after a complete
        /// keep-alive message with no unread byte, disposed otherwise. Takes ownership of the head's
        /// reader and of the lease.
        /// </summary>
        internal Http11ResponseBodySource(
            ParsedResponseHead head,
            ConnectionLease lease,
            CancellationToken transportReadToken,
            TimeSpan requestTimeout,
            StreamingOptions streamingOptions = null,
            CancellationToken transportLifetimeToken = default,
            int idleReadTimeoutMs = 0,
            CancellationToken linkedCallerToken = default)
            : this(
                head,
                SettleLease,
                lease ?? throw new ArgumentNullException(nameof(lease)),
                transportReadToken,
                requestTimeout,
                streamingOptions,
                transportLifetimeToken,
                idleReadTimeoutMs,
                linkedCallerToken)
        {
            _socket = lease.Connection?.Socket;
        }

        /// <summary>
        /// A body whose connection is settled through <paramref name="settleConnection"/>, called at
        /// most once with <paramref name="settleState"/>: <c>true</c> when the message completed on a
        /// keep-alive connection with no unread byte (reusable), <c>false</c> otherwise (close it).
        /// Null means the caller keeps the connection. Takes ownership of the head's reader.
        /// <paramref name="idleReadTimeoutMs"/> above 0 bounds how long one read may wait for body bytes
        /// (<see cref="StreamingOptions.StreamingResponseIdleTimeoutMs"/>, streamed bodies only).
        /// <paramref name="linkedCallerToken"/> is a token whose cancellation already cancels
        /// <paramref name="transportReadToken"/>, until <see cref="EndRequestScope"/>.
        /// </summary>
        internal Http11ResponseBodySource(
            ParsedResponseHead head,
            Action<object, bool> settleConnection,
            object settleState,
            CancellationToken transportReadToken,
            TimeSpan requestTimeout,
            StreamingOptions streamingOptions = null,
            CancellationToken transportLifetimeToken = default,
            int idleReadTimeoutMs = 0,
            CancellationToken linkedCallerToken = default)
        {
            if (head == null)
                throw new ArgumentNullException(nameof(head));

            _decoder = new Http11BodyDecoder(
                head.TransferReaderOwnership(), head.BodyKind, head.ContentLength, streamingOptions);
            _settleConnection = settleConnection;
            _settleState = settleState;
            _bodyKind = head.BodyKind;
            _keepAlive = head.KeepAlive;
            _transportReadToken = transportReadToken;
            _transportLifetimeToken = transportLifetimeToken;
            _linkedCallerToken = linkedCallerToken;
            _requestTimeout = requestTimeout;
            _idleReadTimeoutMs = idleReadTimeoutMs > 0 ? idleReadTimeoutMs : 0;
            _drainReadBytes = streamingOptions?.DefaultStreamingReceiveBufferBytes ?? DefaultDrainReadBytes;
            _bufferedDrainReuseThresholdBytes = streamingOptions?.BufferedDrainReuseThresholdBytes ?? BufferedDrainReuseThresholdBytes;
            if (head.BodyKind == Http11ResponseBodyKind.Chunked)
            {
                _trailersSource = new TaskCompletionSource<HttpHeaders>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (head.BodyKind == Http11ResponseBodyKind.ContentLength)
            {
                _length = head.ContentLength.GetValueOrDefault();
            }
            else if (head.BodyKind == Http11ResponseBodyKind.Empty)
            {
                _length = 0;
            }

            if (_decoder.IsComplete)
                CompleteBody();
        }

        public long? Length => _length;

        internal bool HasDeferredTrailersForTests => _trailersSource != null;

        internal bool HasLinkedReadSourceForTests
        {
            get
            {
                lock (_tokenLock)
                    return _cachedReadTokenSource != null;
            }
        }

        /// <summary>
        /// The dispatch is about to end and dispose the source of the transport read token: later reads
        /// observe their own token directly again.
        /// </summary>
        internal void EndRequestScope() => Volatile.Write(ref _requestScopeEnded, true);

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

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) =>
            ReadOrDiscardAsync(destination, destination.Length, ct);

        // A drain read: ReadAsync in every respect (gate, tokens, idle timer, failure mapping), but the
        // bytes are dropped inside the reader instead of copied out (#638).
        private ValueTask<int> DiscardAsync(int maxBytes, CancellationToken ct) =>
            ReadOrDiscardAsync(default, maxBytes, ct);

        // `destination` holds `count` bytes, or is empty when the bytes are discarded.
        private async ValueTask<int> ReadOrDiscardAsync(Memory<byte> destination, int count, CancellationToken ct)
        {
            ThrowIfClosed();
            Interlocked.Exchange(ref _hasReadData, 1);

            if (count == 0)
                return 0;

            if (Volatile.Read(ref _terminalState) == 1)
                return 0;

            if (Interlocked.CompareExchange(ref _readInFlight, 1, 0) != 0)
                throw new InvalidOperationException("Another read of this HTTP/1.1 response body is already in progress.");

            CancellationTokenSource idleSource = null;
            try
            {
                try
                {
                    if (_bodyKind == Http11ResponseBodyKind.Empty)
                        return 0;

                    var readToken = GetEffectiveReadToken(ct);
                    if (_idleReadTimeoutMs > 0)
                    {
                        idleSource = ArmIdleReadTimer(readToken);
                        if (idleSource != null)
                            readToken = idleSource.Token;
                    }

                    var pending = destination.IsEmpty
                        ? _decoder.DiscardAsync(count, readToken, ct)
                        : _decoder.ReadAsync(destination, readToken, ct);
                    var read = await pending.ConfigureAwait(false);
                    if (idleSource != null)
                        DisarmIdleReadTimer(idleSource);

                    if (_decoder.IsComplete)
                    {
                        TrySetTrailersResult(_decoder.Trailers);
                        CompleteBody();
                    }

                    return read;
                }
                catch (Exception ex)
                {
                    // One clause (#320) and the shared HTTP/1.1 mapping (#669): the transport read
                    // deadline makes an I/O fault or a cancellation the caller did not request a
                    // timeout; an unmapped exception escapes unchanged. A read the token cancelled
                    // (the decoder's OperationCanceledException, #345) always closes the body here.
                    Exception terminalException = MapReadFailure(ex, ct, idleSource);
                    if (terminalException == null)
                        throw;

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

            while (Volatile.Read(ref _terminalState) == 0)
            {
                var read = await DiscardAsync(_drainReadBytes, ct).ConfigureAwait(false);
                if (read == 0)
                    break;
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

            // A chunked body has no known remainder: only what is already available is drained, and the
            // body closes as soon as a read would wait for the peer (#641). An idle SSE or long-poll body
            // must not hold its connection permit, or the caller, for the 2 s drain timeout.
            if (_bodyKind == Http11ResponseBodyKind.Chunked)
            {
                await DisposeChunkedAsync().ConfigureAwait(false);
                return;
            }

            CancellationTokenSource timeoutCts = null;
            try
            {
                timeoutCts = CreateDrainTimeoutSource();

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
                    return _decoder.RemainingContentLength <= _bufferedDrainReuseThresholdBytes;

                case Http11ResponseBodyKind.Chunked:
                    // Unread decoded length is not known up front for chunked bodies. Opt into
                    // the drain attempt here; DisposeChunkedAsync drains only bytes already
                    // available, within the 64 KB wire budget (#641).
                    return true;

                default:
                    return false;
            }
        }

        private async ValueTask<bool> DrainWithinBudgetAsync(CancellationToken ct)
        {
            if (_bodyKind == Http11ResponseBodyKind.ContentLength &&
                _decoder.RemainingContentLength > _bufferedDrainReuseThresholdBytes)
            {
                return false;
            }

            long remainingBudget = _bufferedDrainReuseThresholdBytes;
            while (Volatile.Read(ref _terminalState) == 0)
            {
                if (remainingBudget <= 0)
                    return false;

                var maxDecodedRead = GetMaxDrainReadBytes(remainingBudget);
                if (maxDecodedRead <= 0)
                    return false;

                var toRead = (int)Math.Min(_drainReadBytes, maxDecodedRead);
                var read = await DiscardAsync(toRead, ct).ConfigureAwait(false);
                if (read == 0)
                    return true;

                remainingBudget -= GetDrainBudgetCharge(read);
            }

            return Volatile.Read(ref _terminalState) == 1;
        }

        /// <summary>
        /// Dispose of a chunked body (#641): drains only data already available and stops as soon as a
        /// read would wait for the peer, within the wire budget. A read is awaited only when it completed
        /// at once (the reader's buffered bytes, or a stream that returned synchronously) or when the
        /// socket already holds bytes for it (Socket.Available): those need no peer, and the 2 s drain
        /// timeout bounds a TLS record whose rest has not arrived. A complete message settled the
        /// connection reusable; otherwise the body is closed. A read that would wait is left pending:
        /// <see cref="CloseBody"/> disposes the reader, which fails it at once (#656) and leaves the buffer
        /// it reads into, the reader's own (#638), to the GC. The body is closed before the timeout source
        /// is disposed.
        /// </summary>
        private async ValueTask DisposeChunkedAsync()
        {
            long remainingBudget = _bufferedDrainReuseThresholdBytes;
            CancellationTokenSource timeoutCts = null;
            try
            {
                while (Volatile.Read(ref _terminalState) == 0)
                {
                    var maxDecodedRead = GetMaxDrainReadBytes(remainingBudget);
                    if (maxDecodedRead <= 0)
                        break;

                    // Probed before the read starts, so a read that may be awaited carries the timeout.
                    var readToken = CancellationToken.None;
                    bool socketHasBytes = HasSocketBytesAvailable();
                    if (socketHasBytes)
                    {
                        timeoutCts ??= CreateDrainTimeoutSource();
                        readToken = timeoutCts.Token;
                    }

                    var toRead = (int)Math.Min(_drainReadBytes, maxDecodedRead);
                    var pending = DiscardAsync(toRead, readToken);
                    if (!pending.IsCompleted && !socketHasBytes)
                    {
                        // Consumes the ValueTask once and observes the fault the dispose gives it, so it
                        // never reaches TaskScheduler.UnobservedTaskException.
                        AbandonableTask.Observe(pending.AsTask());
                        break;
                    }

                    var read = await pending.ConfigureAwait(false);
                    if (read == 0)
                        break;

                    remainingBudget -= GetDrainBudgetCharge(read);
                }

                if (Volatile.Read(ref _terminalState) != 1)
                    CloseUndrainedBody();
            }
            catch
            {
                CloseUndrainedBody();
            }
            finally
            {
                timeoutCts?.Dispose();
            }
        }

        private void CloseUndrainedBody()
        {
            TrySetTrailersException(CreateDisposedTrailersException());
            CloseBody();
        }

        /// <summary>
        /// True when the kernel already holds bytes for this connection, so a read needs no more peer
        /// data (#641). Under TLS they are ciphertext and may end mid-record; the drain timeout bounds that.
        /// </summary>
        private bool HasSocketBytesAvailable()
        {
            var socket = _socket;
            if (socket == null)
                return false;

            try
            {
                return socket.Available > 0;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        private CancellationTokenSource CreateDrainTimeoutSource()
        {
            var source = _transportReadToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_transportReadToken)
                : new CancellationTokenSource();
            source.CancelAfter(DrainTimeout);
            return source;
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
            if (!_transportReadToken.CanBeCanceled)
                return ct;
            if (!ct.CanBeCanceled || ct == _transportReadToken ||
                (ct == _linkedCallerToken && !Volatile.Read(ref _requestScopeEnded)))
                return _transportReadToken;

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

        /// <summary>
        /// Arms the idle-read timer for one read over <paramref name="readToken"/>: reuses the source
        /// linked to the same token unless its timer already fired, else replaces it. Null once the body
        /// reached a terminal state (the read then fails or returns on its own). Reads are serialized by
        /// _readInFlight; _tokenLock orders this against a terminal transition's dispose.
        /// </summary>
        private CancellationTokenSource ArmIdleReadTimer(CancellationToken readToken)
        {
            lock (_tokenLock)
            {
                if (Volatile.Read(ref _terminalState) != 0)
                    return null;

                var source = _idleReadTokenSource;
                if (source == null || source.IsCancellationRequested || _idleReadParentToken != readToken)
                {
                    source?.Dispose();
                    source = readToken.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(readToken)
                        : new CancellationTokenSource();
                    _idleReadTokenSource = source;
                    _idleReadParentToken = readToken;
                }

                source.CancelAfter(_idleReadTimeoutMs);
                return source;
            }
        }

        /// <summary>
        /// Stops the timer a completed read armed. A timer that fired after the bytes arrived leaves the
        /// source cancelled; the next read replaces it instead of failing.
        /// </summary>
        private void DisarmIdleReadTimer(CancellationTokenSource source)
        {
            lock (_tokenLock)
            {
                if (ReferenceEquals(_idleReadTokenSource, source) && !source.IsCancellationRequested)
                    source.CancelAfter(Timeout.Infinite);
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
            // the TLS stream are not visible here: the pool checks them when the lease returns
            // (TcpConnectionPool.EnqueueConnection: BouncyCastle's input queues, #1173; SslStream's
            // internal plaintext buffer stays best effort, see TcpConnectionPool.HasUnexpectedData).
            bool unreadBytes = _decoder.HasUnreadBufferedBytes;
            _decoder.Dispose();
            _settleConnection?.Invoke(_settleState, _keepAlive && !unreadBytes);
        }

        private void CloseBody()
        {
            if (Interlocked.CompareExchange(ref _terminalState, 2, 0) != 0)
                return;

            DisposeCachedReadTokenSource();
            _decoder.Dispose();
            _settleConnection?.Invoke(_settleState, false);
        }

        private void ThrowIfClosed()
        {
            if (Volatile.Read(ref _terminalState) == 2)
                throw new ObjectDisposedException(nameof(Http11ResponseBodySource));
        }

        private void DisposeCachedReadTokenSource()
        {
            CancellationTokenSource toDispose;
            CancellationTokenSource idleToDispose;
            lock (_tokenLock)
            {
                toDispose = _cachedReadTokenSource;
                _cachedReadTokenSource = null;
                _cachedCallerToken = default;
                _hasCachedCallerToken = false;
                idleToDispose = _idleReadTokenSource;
                _idleReadTokenSource = null;
                _idleReadParentToken = default;
            }

            idleToDispose?.Dispose();
            toDispose?.Dispose();
        }

        /// <summary>
        /// Maps a body-read failure: a cancellation or I/O fault while the transport read deadline (and
        /// not <paramref name="ct"/>) is cancelled is a timeout, any other cancellation passes through, and
        /// the rest goes through <see cref="Http11Failure.TryMap"/>. Null means "not ours, rethrow".
        /// A read the idle-read timer (<paramref name="idleSource"/>) ended, and nothing else did, is the
        /// idle-read Timeout (#1227). Once the transport is disposed, a cancelled read or a closed
        /// connection is its <see cref="TransportFailure.TransportDisposed"/>, whichever of the two the read
        /// met first, unless <paramref name="ct"/> fired or the consumer closed the body itself (#656).
        /// </summary>
        private Exception MapReadFailure(Exception ex, CancellationToken ct, CancellationTokenSource idleSource)
        {
            bool deadline = _transportReadToken.CanBeCanceled &&
                _transportReadToken.IsCancellationRequested &&
                !ct.IsCancellationRequested;
            // Dispose closes the connection before or after it cancels the read token, and a streamed body
            // has no such token: a read that starts then fails with the stream's ObjectDisposedException.
            if (_transportLifetimeToken.IsCancellationRequested &&
                !ct.IsCancellationRequested &&
                Volatile.Read(ref _terminalState) != 2 &&
                (ex is OperationCanceledException || ex is ObjectDisposedException ||
                 ex is IOException || ex is SocketException))
                return TransportFailure.TransportDisposed(ex);
            bool idle = !deadline &&
                idleSource != null &&
                idleSource.IsCancellationRequested &&
                !ct.IsCancellationRequested;
            if (idle && (ex is OperationCanceledException || ex is IOException ||
                         ex is SocketException || ex is ObjectDisposedException))
                return CreateIdleReadTimeoutException(ex);
            if (ex is OperationCanceledException)
                return deadline ? CreateTimeoutException(ex) : ex;
            if (deadline && (ex is IOException || ex is SocketException))
                return CreateTimeoutException(ex);
            return Http11Failure.TryMap(ex);
        }

        private UHttpException CreateIdleReadTimeoutException(Exception inner)
        {
            return new UHttpException(new UHttpError(
                UHttpErrorType.Timeout,
                $"Streamed response body read timed out: no data arrived for {_idleReadTimeoutMs} ms " +
                "(StreamingOptions.StreamingResponseIdleTimeoutMs)",
                inner));
        }

        private UHttpException CreateTimeoutException(Exception inner)
        {
            if (_transportLifetimeToken.IsCancellationRequested)
            {
                // The transport was disposed: the deadline did not fire, so this is not a Timeout (#858).
                return TransportFailure.TransportDisposed(inner);
            }

            return RequestTimeoutError.Create(_requestTimeout, inner);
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
