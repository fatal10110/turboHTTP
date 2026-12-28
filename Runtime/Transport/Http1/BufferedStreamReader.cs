#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// Buffered reader over the connection stream for one HTTP/1.1 response. It starts in the head
    /// phase (<see cref="ReadLinesAsync{T}"/>, <see cref="EnsureBufferedAsync"/>); once the final head is
    /// parsed the owner calls <see cref="BeginBody"/>, and only then may the body be read. A stream that
    /// ends inside the message is always the one fault of <see cref="CreateTruncatedMessageException"/>,
    /// wherever the cut falls (RFC 9112 Section 8).
    /// </summary>
    internal sealed class BufferedStreamReader : IDisposable, IValueTaskSource<int>, IValueTaskSource<bool>
    {
        /// <summary>
        /// Parses one line of <paramref name="length"/> bytes, its LF included, into
        /// <paramref name="state"/>; returns true when it is the last line to read. The bytes are the
        /// reader's own and valid only during the call. An array range, not a span: the Latin-1 fallback of
        /// <see cref="EncodingHelper"/> copies a span.
        /// </summary>
        internal delegate bool LineParser<T>(ref T state, byte[] source, int offset, int length, int maxLength);

        private const int DefaultBufferSize = 4096;
        private const int MaxBodyReadBufferBytes = 64 * 1024;

        private const string TruncatedMessage = "Unexpected end of stream";
        private const string LineTooLongMessage = "HTTP header line exceeds maximum length";

        private const int ReadIdle = 0;
        private const int ReadPending = 1;
        private const int ReadAbandoned = 2;
        private const int ReadStarting = 3;

        private static readonly Action<object> s_abandonRead =
            static state => ((BufferedStreamReader)state).AbandonRead();

        private static readonly Action<object> s_closeOnCancel =
            static state => ((BufferedStreamReader)state).AbandonReadAndClose();

        private static readonly WaitCallback s_failAbandonedRead =
            static state => ((BufferedStreamReader)state).FailAbandonedRead();

        // Cached: a method group conversion allocates a delegate per call in C# 9.
        private static readonly LineParser<long> s_parseChunkSizeLine = ParseChunkSizeLine;

        private readonly Stream _stream;
        private readonly byte[] _buffer;
        private int _start;
        private int _end;
        private int _disposed;
        private bool _inBody; // set once by the reading flow (BeginBody), which hands it on through its awaits

        // Every pending stream read, of the head (#293) and of the body (#345, #656), is raced,
        // without a per-read Task, closure or TaskCompletionSource (#120), against its token and
        // against Dispose. This reader is
        // the IValueTaskSource of the race; the reading flow owns _readCore/_readAwaiter/
        // _readToken/_readRegistration from Idle->Starting until the read's completion,
        // and _readState (Interlocked) decides whether the read's completion, the token or
        // Dispose wins. Starting/Pending also mean "a read owns the reader": a second read is
        // refused (#639) and Dispose leaves the buffers to the GC (#656).
        private ManualResetValueTaskSourceCore<int> _readCore;
        private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _readAwaiter;
        private CancellationToken _readToken;
        private CancellationTokenRegistration _readRegistration;
        private Action _onReadCompleted;
        private int _readState;

        // Set by CloseOnCancel before the first read, then read-only: its registration also abandons the reads of
        // the head phase, so they need none of their own (#120).
        private PooledConnection _closedOnCancel;

        // Written by whichever of AbandonRead/Dispose wins the Pending->Abandoned CAS, before it
        // queues FailAbandonedRead (the queue publishes it).
        private bool _readAbandonedByDispose;

        // #369: the abandoned read's entry in AbandonedSocketIo. Interlocked: AbandonRead
        // (token callback) stores it, the read's completion swaps in Entry.Ended and ends it;
        // whichever of the two runs second ends the entry.
        private AbandonedSocketIo.Entry _abandonedRead;

        // Reader-owned target for large body reads that can be abandoned: an abandoned read must
        // never write into caller memory (often a pooled buffer the caller returns on cancel). Rented
        // once per body, on its first large read, at MaxBodyReadBufferBytes whatever that read asked
        // for: a small first read (the rest of a small chunk) must not cap every later one (#659).
        private byte[] _bodyBuffer;

        // #1176: reader methods running now (Interlocked), and whether the buffers were released
        // (Interlocked; Dispose or the last running method's exit releases them, once).
        private int _activeOperations;
        private int _buffersReleased;

        /// <summary>
        /// Test seam (#1176): runs inside <see cref="ReadAsync(Memory{byte}, CancellationToken)"/>
        /// after the operation entered and right before bytes already buffered are copied out.
        /// Null outside tests.
        /// </summary>
        internal Action BeforeBufferedCopyForTest;

        public BufferedStreamReader(Stream stream, int bufferSize = DefaultBufferSize)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            if (bufferSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "Must be > 0.");
            _buffer = ByteArrayPool.Rent(bufferSize);
        }

        /// <summary>
        /// True when bytes were read from the stream but not consumed yet. After a response whose
        /// length the framing defined, such bytes mean the connection state is unknown (RFC 9112
        /// Section 9.3), so it must not be reused (#643). Read it before <see cref="Dispose"/>.
        /// </summary>
        internal bool HasBufferedData => _end > _start;

        /// <summary>
        /// Releases the buffers. A body read still pending (#656) is failed with
        /// <see cref="ObjectDisposedException"/> at once, even when the platform never ends the
        /// socket read: it may still write into the reader's buffers, so they go to the GC instead
        /// of the pool, and its later end disposes the stream. Safe to call while another thread
        /// reads: while a reader method still runs (a buffered copy included, #1176) the pool
        /// return is left to that method's exit, so no method ever touches a returned buffer.
        /// The buffers are released exactly once.
        /// </summary>
        public void Dispose()
        {
            // Full fence: an operation that enters after this sees _disposed (EnterOperation), or
            // this sees its count below; a body read that starts after this sees _disposed, or
            // this sees its state.
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            bool abandon = TryAbandonReadOnDispose();

            // A buffer that goes to the GC is safe at once even while a method still reads it;
            // a pool return waits for the last running method (ExitOperation).
            if (abandon)
                ReleaseBuffers(abandon: true);
            else if (Volatile.Read(ref _activeOperations) == 0)
                ReleaseBuffers(abandon: false);
        }

        // Runs once, from Dispose or from the exit of the last operation that was running when
        // Dispose ran. Whoever loses the race does nothing.
        private void ReleaseBuffers(bool abandon)
        {
            if (Interlocked.Exchange(ref _buffersReleased, 1) != 0)
                return;

            // A read abandoned on cancellation or dispose (#293, #345, #656) may still write into the
            // reader's buffers: they go to the GC instead of the pool.
            if (abandon || Volatile.Read(ref _readState) != ReadIdle)
            {
                ByteArrayPool.Abandon(_buffer);
                ByteArrayPool.Abandon(_bodyBuffer);
                return;
            }

            ByteArrayPool.Return(_buffer);
            if (_bodyBuffer != null)
                ByteArrayPool.Return(_bodyBuffer);
        }

        // #1176: every method that reads or writes _buffer/_bodyBuffer runs between these two.
        // Interlocked full fence, then the _disposed check (Dekker with Dispose): either this sees
        // _disposed and refuses to start, or Dispose sees the count and leaves the pool return to
        // the last ExitOperation. Two Interlocked operations per call, no allocation.
        private void EnterOperation()
        {
            Interlocked.Increment(ref _activeOperations);
            if (Volatile.Read(ref _disposed) != 0)
            {
                ExitOperation();
                throw CreateAbandonedReadException();
            }
        }

        private void ExitOperation()
        {
            if (Interlocked.Decrement(ref _activeOperations) == 0 && Volatile.Read(ref _disposed) != 0)
                ReleaseBuffers(abandon: false);
        }

        private bool TryAbandonReadOnDispose()
        {
            int state = Volatile.Read(ref _readState);
            while (state == ReadPending || state == ReadStarting)
            {
                int seen = Interlocked.CompareExchange(ref _readState, ReadAbandoned, state);
                if (seen != state)
                {
                    state = seen;
                    continue;
                }

                // A read that was still starting sees Abandoned and fails itself without
                // touching the stream; a pending one is failed here.
                if (state == ReadPending)
                    BeginAbandonedRead(byDispose: true);
                return true;
            }

            return state == ReadAbandoned;
        }

        /// <summary>
        /// One registration for the whole head phase (#120): when <paramref name="ct"/> fires, a pending read is
        /// abandoned and <paramref name="connection"/>, which the reader's stream belongs to, is closed
        /// (<see cref="ConnectionCancellation.Close"/>). Until <see cref="BeginBody"/> every read must use the same
        /// token; it registers nothing itself. Call it once, before the first read, and dispose the result before
        /// the connection is pooled or handed to a response body source.
        /// </summary>
        internal CancellationTokenRegistration CloseOnCancel(PooledConnection connection, CancellationToken ct)
        {
            if (!ct.CanBeCanceled)
                return default;

            _closedOnCancel = connection;
            return ct.Register(s_closeOnCancel, this);
        }

        private void AbandonReadAndClose()
        {
            // The read first: its caller sees the cancellation, not the closed connection.
            AbandonRead();
            ConnectionCancellation.Close(_closedOnCancel);
        }

        /// <summary>
        /// Ends the head phase: the final response head was parsed and what follows is its body. From
        /// here on the body may be read. Not called after an interim (1xx) head: another head follows.
        /// Call it while no read is running. Idempotent.
        /// </summary>
        internal void BeginBody()
        {
            _inBody = true;
        }

        /// <summary>
        /// The one fault of a stream that ended before the message was complete (RFC 9112 Section 8).
        /// </summary>
        internal static IOException CreateTruncatedMessageException() =>
            new IOException(TruncatedMessage);

        // The bytes after an interim or unfinished head are the next head, not a body.
        private void ThrowIfInHead()
        {
            if (!_inBody)
                throw new InvalidOperationException("The HTTP/1.1 body cannot be read before BeginBody.");
        }

        /// <summary>
        /// Waits until at least one byte is buffered. Returns false when the stream ended first. Await the result
        /// once, before any other call: that await is what makes the received bytes visible to the reader.
        /// </summary>
        /// <remarks>
        /// The one wait of a warm request, so it has no state machine (#120): a pending wait is this reader's own
        /// <see cref="IValueTaskSource{TResult}"/>. It touches no buffer outside the read, which
        /// <see cref="_readState"/> guards, so it does not count as a running operation (#1176).
        /// </remarks>
        public ValueTask<bool> EnsureBufferedAsync(CancellationToken ct)
        {
            if (_end > _start && Volatile.Read(ref _disposed) == 0)
                return new ValueTask<bool>(true);

            ValueTask<int> read;
            try
            {
                read = FillBufferAsync(ct);
            }
            catch (Exception ex)
            {
                return new ValueTask<bool>(Task.FromException<bool>(ex));
            }

            // A read that is not completed is always the race of this reader, whose version stays until the next read.
            return read.IsCompleted ? EndFillAsync(read) : new ValueTask<bool>(this, _readCore.Version);
        }

        private async ValueTask<bool> EndFillAsync(ValueTask<int> read)
        {
            _end = await read.ConfigureAwait(false);
            return _end > 0;
        }

        /// <summary>Reads one chunk-size line (RFC 9112 Section 7.1) and returns the chunk size.</summary>
        public ValueTask<long> ReadChunkSizeAsync(CancellationToken ct, int maxLength)
        {
            ThrowIfInHead();
            return ReadLinesAsync(0L, s_parseChunkSizeLine, ct, maxLength);
        }

        /// <summary>
        /// The one line reader: passes each line, up to and including its LF, to <paramref name="parse"/>
        /// until that returns true, then returns the state the calls built from <paramref name="state"/>.
        /// Buffered lines are parsed in place, without an await or an allocation per line (#648, #657); a
        /// line that spans reads (at most <paramref name="maxLength"/> plus CRLF) is accumulated in a pooled
        /// buffer. A stream that ends before the LF, even before the first byte of a line, is a truncated
        /// message: a partial line is never parsed (#661). A caller for which the end of the stream before
        /// the line is not a truncation asks <see cref="EnsureBufferedAsync"/> first.
        /// </summary>
        internal async ValueTask<T> ReadLinesAsync<T>(T state, LineParser<T> parse, CancellationToken ct, int maxLength)
        {
            if (maxLength <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "Must be > 0.");

            byte[] accumulator = null;
            int accumulatorCount = 0;

            EnterOperation();
            try
            {
                while (true)
                {
                    int lfIndex = IndexOfLf();
                    int segmentLength = (lfIndex >= 0 ? lfIndex + 1 : _end) - _start;
                    if (lfIndex >= 0 && accumulatorCount == 0)
                    {
                        bool isLast = parse(ref state, _buffer, _start, segmentLength, maxLength);
                        _start = lfIndex + 1;
                        if (isLast)
                            return state;

                        continue;
                    }

                    if (segmentLength > 0)
                    {
                        if (accumulatorCount + segmentLength > maxLength + 2)
                            throw Http11ResponseException.LimitExceeded(LineTooLongMessage);

                        EnsureCapacity(ref accumulator, accumulatorCount + segmentLength, accumulatorCount);
                        Buffer.BlockCopy(_buffer, _start, accumulator, accumulatorCount, segmentLength);
                        accumulatorCount += segmentLength;
                        _start += segmentLength;
                    }

                    if (lfIndex >= 0)
                    {
                        if (parse(ref state, accumulator, 0, accumulatorCount, maxLength))
                            return state;

                        accumulatorCount = 0;
                        continue;
                    }

                    _end = await FillBufferAsync(ct).ConfigureAwait(false);
                    if (_end == 0)
                        throw CreateTruncatedMessageException();
                }
            }
            finally
            {
                ExitOperation();
                if (accumulator != null)
                    // clearArray: true — accumulator may contain sensitive header values
                    // (Authorization, Cookie, etc.). Clearing before pool return prevents
                    // stale data from being visible to the next renter.
                    ByteArrayPool.Return(accumulator, clearArray: true);
            }
        }

        public async ValueTask ReadExpectedCrlfAsync(CancellationToken ct)
        {
            ThrowIfInHead();
            byte first;
            byte second;
            EnterOperation();
            try
            {
                first = await ReadRequiredByteAsync(ct).ConfigureAwait(false);
                second = await ReadRequiredByteAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                ExitOperation();
            }

            if (first != (byte)'\r' || second != (byte)'\n')
                throw Http11ResponseException.Malformed("Unexpected data after chunk body (expected CRLF)");
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) =>
            ReadOrDiscardAsync(destination, destination.Length, ct);

        /// <summary>
        /// Reads at most <paramref name="maxBytes"/> body bytes and drops them: consumes and returns exactly
        /// what <see cref="ReadAsync"/> into a destination of that length would (0 at the end of the
        /// stream), without a destination and without the copy (#638).
        /// </summary>
        internal ValueTask<int> DiscardAsync(int maxBytes, CancellationToken ct) =>
            ReadOrDiscardAsync(default, maxBytes, ct);

        // `destination` holds `count` bytes, or is empty when the bytes are discarded.
        private async ValueTask<int> ReadOrDiscardAsync(Memory<byte> destination, int count, CancellationToken ct)
        {
            ThrowIfInHead();
            if (count <= 0)
                return 0;

            // One state machine: a nested async layer would box a second ValueTask per read.
            EnterOperation();
            try
            {
                int available = _end - _start;
                if (available > 0)
                {
                    BeforeBufferedCopyForTest?.Invoke();
                    return TakeBuffered(destination, Math.Min(available, count));
                }

                if (count >= _buffer.Length)
                {
                    // Every body read can be abandoned (token or Dispose, #656), so it targets
                    // reader-owned memory, never the caller's.
                    var bodyBuffer = _bodyBuffer ??= ByteArrayPool.Rent(MaxBodyReadBufferBytes);
                    int direct = await ReadStreamAsync(
                        bodyBuffer,
                        Math.Min(count, bodyBuffer.Length),
                        ct).ConfigureAwait(false);
                    if (direct > 0 && !destination.IsEmpty)
                        new ReadOnlySpan<byte>(bodyBuffer, 0, direct).CopyTo(destination.Span);
                    return direct;
                }

                _end = await FillBufferAsync(ct).ConfigureAwait(false);
                return TakeBuffered(destination, Math.Min(_end, count));
            }
            finally
            {
                ExitOperation();
            }
        }

        // Consumes `count` buffered bytes; copies them out unless they are discarded (empty destination).
        private int TakeBuffered(Memory<byte> destination, int count)
        {
            if (!destination.IsEmpty)
                new ReadOnlySpan<byte>(_buffer, _start, count).CopyTo(destination.Span);
            _start += count;
            return count;
        }

        private int IndexOfLf()
        {
            for (int i = _start; i < _end; i++)
            {
                if (_buffer[i] == (byte)'\n')
                    return i;
            }

            return -1;
        }

        private async ValueTask<byte> ReadRequiredByteAsync(CancellationToken ct)
        {
            if (_start < _end)
                return _buffer[_start++];

            _end = await FillBufferAsync(ct).ConfigureAwait(false);
            if (_end == 0)
                throw CreateTruncatedMessageException();

            return _buffer[_start++];
        }

        /// <summary>
        /// Refills the empty <see cref="_buffer"/>: the caller stores the result in <see cref="_end"/>.
        /// Not async, so a refill adds no state machine of its own to the caller's (#660).
        /// </summary>
        private ValueTask<int> FillBufferAsync(CancellationToken ct)
        {
            _start = 0;
            _end = 0;
            return ReadStreamAsync(_buffer, _buffer.Length, ct);
        }

        /// <summary>
        /// One read, of the head or of the body, into reader-owned <paramref name="buffer"/> (#293, #345, #656). A read
        /// that completes synchronously is returned as is. A pending read is raced against its
        /// token (when it can fire) and against <see cref="Dispose"/>: Mono and IL2CPP may never
        /// end a pending socket read after the token fired or the connection was disposed (#293),
        /// so the token or Dispose wins and the read is abandoned. The abandoned read keeps the
        /// reader's buffers out of the pool, its fault is observed and its end disposes the
        /// stream. Only one read owns the reader at a time: a second one is refused (#639).
        /// No allocation per read beyond the token registration, which a head read under
        /// <see cref="CloseOnCancel"/> does not need; the first pending one also creates the completion delegate.
        /// </summary>
        private ValueTask<int> ReadStreamAsync(byte[] buffer, int count, CancellationToken ct)
        {
            int state = Interlocked.CompareExchange(ref _readState, ReadStarting, ReadIdle);
            if (state == ReadAbandoned)
                throw CreateAbandonedReadException();
            if (state != ReadIdle)
                throw new InvalidOperationException("Another HTTP/1.1 read is already in progress.");

            // Full fence above: Dispose either sees Starting (and abandons) or is seen here.
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.CompareExchange(ref _readState, ReadIdle, ReadStarting);
                throw CreateAbandonedReadException();
            }

            // Owned by this flow until the read completes; set before Pending is published so the
            // winner of the race completes the right operation.
            _readCore.Reset();
            _readToken = ct;
            if (Interlocked.CompareExchange(ref _readState, ReadPending, ReadStarting) != ReadStarting)
                throw CreateAbandonedReadException(); // Dispose won before the stream was touched.

            // From here Dispose may abandon the read at any time; it then fails _readCore and
            // leaves `buffer` to the GC, so starting the stream read below is still safe.
            // A stream that throws synchronously (a closed socket racing the read start) goes
            // through the completed/abandoned paths below like any other fault, so an abandon that
            // already began is ended and the state goes back to Idle.
            // The Memory overload: the byte[] one costs a Task per read (#660). The ValueTask is consumed
            // once, by the caller (completed) or by the awaiter below.
            ValueTask<int> pending;
            try
            {
                pending = _stream.ReadAsync(new Memory<byte>(buffer, 0, count), ct);
            }
            catch (Exception ex)
            {
                pending = new ValueTask<int>(Task.FromException<int>(ex));
            }

            if (pending.IsCompleted &&
                Interlocked.CompareExchange(ref _readState, ReadIdle, ReadPending) == ReadPending)
            {
                _readToken = default;
                return pending;
            }

            _readAwaiter = pending.ConfigureAwait(false).GetAwaiter();

            // A token that already fired runs AbandonRead inline here. Under CloseOnCancel the callback may have run
            // before Pending was published: then the token is seen here, else the callback sees Pending.
            if (_closedOnCancel != null && !_inBody)
            {
                if (ct.IsCancellationRequested)
                    AbandonRead();
            }
            else if (ct.CanBeCanceled)
            {
                _readRegistration = ct.Register(s_abandonRead, this);
            }

            _readAwaiter.UnsafeOnCompleted(_onReadCompleted ??= OnReadCompleted);
            return new ValueTask<int>(this, _readCore.Version);
        }

        private ObjectDisposedException CreateAbandonedReadException() =>
            new ObjectDisposedException(
                nameof(BufferedStreamReader),
                Volatile.Read(ref _disposed) != 0
                    ? "The HTTP/1.1 response was closed."
                    : "A read was abandoned on cancellation.");

        // Runs as the read's continuation, so GetResult never blocks (the awaiter pattern `await` uses).
        private void OnReadCompleted()
        {
            var read = _readAwaiter;
            if (Interlocked.CompareExchange(ref _readState, ReadIdle, ReadPending) == ReadPending)
            {
                // Waits only for a token callback that is running right now and lost the race.
                _readRegistration.Dispose();
                _readRegistration = default;
                _readAwaiter = default;
                _readToken = default;

                int result;
                try
                {
                    result = read.GetResult();
                }
                catch (Exception ex)
                {
                    _readCore.SetException(ex);
                    return;
                }

                _readCore.SetResult(result);
                return;
            }

            // Abandoned: the caller already saw the cancellation. Drop the token registration
            // (after Dispose it is the caller's own, possibly long-lived token, whose callback
            // list would otherwise root this reader), observe the outcome and drop the stream,
            // which can no longer be read in order. _readToken stays: the queued
            // FailAbandonedRead may still read it.
            _readRegistration.Dispose();
            _readRegistration = default;
            _readAwaiter = default;
            try
            {
                read.GetResult();
            }
            catch
            {
                // Observed: the result of an abandoned read is discarded.
            }

            try
            {
                _stream.Dispose();
            }
            catch
            {
                // Best effort.
            }

            // The read ended, so the platform no longer holds its socket job: new sockets may be
            // created again (#369).
            Interlocked.Exchange(ref _abandonedRead, AbandonedSocketIo.Entry.Ended)?.End();
        }

        private void AbandonRead()
        {
            if (Interlocked.CompareExchange(ref _readState, ReadAbandoned, ReadPending) != ReadPending)
                return;

            BeginAbandonedRead(byDispose: false);
        }

        // Runs once, on the side that won the Pending->Abandoned CAS.
        private void BeginAbandonedRead(bool byDispose)
        {
            _readAbandonedByDispose = byDispose;

            // Recorded before the caller sees the cancellation, so its next socket waits for this
            // read (#369). A completion that already ran left Entry.Ended: end the entry at once.
            var entry = AbandonedSocketIo.Begin(AbandonedSocketIo.SettleTimeoutOf(_stream));
            if (Interlocked.CompareExchange(ref _abandonedRead, entry, null) != null)
                entry.End();

            // Not inline: the caller's continuation must not run inside CancellationTokenSource.Cancel.
            ThreadPool.QueueUserWorkItem(s_failAbandonedRead, this);
        }

        private void FailAbandonedRead()
        {
            if (_readAbandonedByDispose)
            {
                _readCore.SetException(new ObjectDisposedException(
                    nameof(BufferedStreamReader),
                    "The HTTP/1.1 response was closed while a read was pending."));
                return;
            }

            _readCore.SetException(new OperationCanceledException(
                "HTTP/1.1 read was cancelled.",
                _readToken));
        }

        int IValueTaskSource<int>.GetResult(short token) => _readCore.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _readCore.GetStatus(token);

        void IValueTaskSource<int>.OnCompleted(
            Action<object> continuation,
            object state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _readCore.OnCompleted(continuation, state, token, flags);

        // EnsureBufferedAsync: runs once, in the flow that awaited it, which owns _end.
        bool IValueTaskSource<bool>.GetResult(short token)
        {
            _end = _readCore.GetResult(token);
            return _end > 0;
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _readCore.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(
            Action<object> continuation,
            object state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _readCore.OnCompleted(continuation, state, token, flags);

        /// <summary>
        /// Length of a start-line or field line of <paramref name="length"/> bytes without its CRLF or bare
        /// LF, which also ends these lines (RFC 9112 Section 2.2); fails a line over <paramref name="maxLength"/>.
        /// </summary>
        internal static int GetTextLineLength(byte[] source, int offset, int length, int maxLength)
        {
            int payloadLength = length - 1;
            if (payloadLength > 0 && source[offset + payloadLength - 1] == (byte)'\r')
                payloadLength--;

            if (payloadLength > maxLength)
                throw Http11ResponseException.LimitExceeded(LineTooLongMessage);

            return payloadLength;
        }

        /// <summary>
        /// Counts the buffered lines before the first empty one, at most <paramref name="maxCount"/>: how many
        /// field lines the head holds. Consumes nothing. <paramref name="isWholeHead"/> is false when the
        /// buffer ends first, so more may follow.
        /// </summary>
        internal int CountBufferedFieldLines(int maxCount, out bool isWholeHead)
        {
            EnterOperation();
            try
            {
                var rest = new ReadOnlySpan<byte>(_buffer, _start, _end - _start);
                int count = 0;
                isWholeHead = false;
                while (count < maxCount)
                {
                    int lfIndex = rest.IndexOf((byte)'\n');
                    if (lfIndex < 0)
                        break;

                    if (lfIndex == 0 || (lfIndex == 1 && rest[0] == (byte)'\r'))
                    {
                        isWholeHead = true;
                        break;
                    }

                    count++;
                    rest = rest.Slice(lfIndex + 1);
                }

                return count;
            }
            finally
            {
                ExitOperation();
            }
        }

        /// <summary>
        /// Parses the chunk-size line in <paramref name="source"/>, whose last byte is its LF.
        /// RFC 9112 Section 7.1 requires CRLF: the bare-LF tolerance of Section 2.2 covers the
        /// start-line and fields only, so a bare LF fails, and a CR anywhere but before the LF
        /// fails the grammar (#661). Messages never echo the line (#650).
        /// </summary>
        private static bool ParseChunkSizeLine(ref long chunkSize, byte[] source, int offset, int length, int maxLength)
        {
            if (length < 2 || source[offset + length - 2] != (byte)'\r')
                throw Http11ResponseException.Malformed("Chunk-size line is not terminated by CRLF");

            int payloadLength = length - 2;
            if (payloadLength > maxLength)
                throw Http11ResponseException.LimitExceeded(LineTooLongMessage);

            if (!HttpFieldSyntax.TryParseChunkSizeLine(new ReadOnlySpan<byte>(source, offset, payloadLength), out chunkSize))
                throw Http11ResponseException.Malformed(Http11ResponseParser.InvalidChunkSizeMessage);

            return true;
        }

        private static void EnsureCapacity(ref byte[] buffer, int required, int bytesToCopy)
        {
            if (buffer == null)
            {
                buffer = ByteArrayPool.Rent(Math.Max(256, required));
                return;
            }

            if (buffer.Length >= required)
                return;

            var resized = ByteArrayPool.Rent(Math.Max(required, buffer.Length * 2));
            try
            {
                if (bytesToCopy > 0)
                    Buffer.BlockCopy(buffer, 0, resized, 0, bytesToCopy);
            }
            catch
            {
                ByteArrayPool.Return(resized);
                throw;
            }

            // Cleared like the final return of the accumulator: it may hold sensitive header values.
            ByteArrayPool.Return(buffer, clearArray: true);
            buffer = resized;
        }
    }
}
