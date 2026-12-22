#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// Buffered reader over the connection stream for one HTTP/1.1 response. It starts in the head
    /// phase (<see cref="ReadLineAsync"/>, <see cref="EnsureBufferedAsync"/>); once the final head is
    /// parsed the owner calls <see cref="BeginBody"/>, and only then may the body be read. A stream that
    /// ends inside the message is always the one fault of <see cref="CreateTruncatedMessageException"/>,
    /// wherever the cut falls (RFC 9112 Section 8).
    /// </summary>
    internal sealed class BufferedStreamReader : IDisposable, IValueTaskSource<int>
    {
        private const int DefaultBufferSize = 4096;
        private const int MaxBodyReadBufferBytes = 64 * 1024;

        private const string TruncatedMessage = "Unexpected end of stream";
        private const string LineTooLongMessage = "HTTP header line exceeds maximum length";

        private const int BodyReadIdle = 0;
        private const int BodyReadPending = 1;
        private const int BodyReadAbandoned = 2;
        private const int BodyReadStarting = 3;

        private static readonly Action<object> s_abandonBodyRead =
            static state => ((BufferedStreamReader)state).AbandonBodyRead();

        private static readonly WaitCallback s_failAbandonedBodyRead =
            static state => ((BufferedStreamReader)state).FailAbandonedBodyRead();

        // Cached: a method group conversion allocates a delegate per call in C# 9.
        private static readonly LineDecoder<string> s_decodeTextLine = DecodeTextLine;
        private static readonly LineDecoder<long> s_decodeChunkSizeLine = DecodeChunkSizeLine;

        // Decodes one line of `length` bytes, its LF included. The bytes are valid only during the call.
        // An array range, not a span: the Latin-1 fallback of EncodingHelper copies a span.
        private delegate T LineDecoder<T>(byte[] source, int offset, int length, int maxLength);

        private readonly Stream _stream;
        private readonly byte[] _buffer;
        private int _start;
        private int _end;
        private int _disposed;
        private bool _inBody; // set once by the reading flow (BeginBody), which hands it on through its awaits
        private Task<int> _raceRead;

        // Body phase (#345, #656): every pending body read is raced, without a per-read Task,
        // closure or TaskCompletionSource, against its token and against Dispose. This reader is
        // the IValueTaskSource of the race; the reading flow owns _bodyReadCore/_bodyReadAwaiter/
        // _bodyReadToken/_bodyReadRegistration from Idle->Starting until the read's completion,
        // and _bodyReadState (Interlocked) decides whether the read's completion, the token or
        // Dispose wins. Starting/Pending also mean "a read owns the reader": a second read is
        // refused (#639) and Dispose leaves the buffers to the GC (#656).
        private ManualResetValueTaskSourceCore<int> _bodyReadCore;
        private ConfiguredTaskAwaitable<int>.ConfiguredTaskAwaiter _bodyReadAwaiter;
        private CancellationToken _bodyReadToken;
        private CancellationTokenRegistration _bodyReadRegistration;
        private Action _onBodyReadCompleted;
        private int _bodyReadState;

        // Written by whichever of AbandonBodyRead/Dispose wins the Pending->Abandoned CAS, before it
        // queues FailAbandonedBodyRead (the queue publishes it).
        private bool _bodyReadAbandonedByDispose;

        // #369: the abandoned body read's entry in AbandonedSocketIo. Interlocked: AbandonBodyRead
        // (token callback) stores it, the read's completion swaps in Entry.Ended and ends it;
        // whichever of the two runs second ends the entry.
        private AbandonedSocketIo.Entry _abandonedBodyRead;

        // Reader-owned target for large body reads that can be abandoned: an abandoned read must
        // never write into caller memory (often a pooled buffer the caller returns on cancel).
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

            bool abandon = TryAbandonBodyReadOnDispose();

            // A head read raced against its token (#293) and still pending may never end on Mono
            // or IL2CPP: its buffer goes to the GC now (as before #1176) rather than waiting for
            // the token or the socket. Decided once here: a race read that completes after this
            // check must not turn the release into a pool return while its method still copies.
            var raceRead = Volatile.Read(ref _raceRead);
            if (raceRead != null && !raceRead.IsCompleted)
                abandon = true;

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

            // A head read (#293) or body read (#345, #656) abandoned on cancellation or dispose may
            // still write into the reader's buffers: they go to the GC instead of the pool.
            var raceRead = _raceRead;
            if (abandon ||
                (raceRead != null && !raceRead.IsCompleted) ||
                Volatile.Read(ref _bodyReadState) != BodyReadIdle)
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

        private bool TryAbandonBodyReadOnDispose()
        {
            int state = Volatile.Read(ref _bodyReadState);
            while (state == BodyReadPending || state == BodyReadStarting)
            {
                int seen = Interlocked.CompareExchange(ref _bodyReadState, BodyReadAbandoned, state);
                if (seen != state)
                {
                    state = seen;
                    continue;
                }

                // A read that was still starting sees Abandoned and fails itself without
                // touching the stream; a pending one is failed here.
                if (state == BodyReadPending)
                    BeginAbandonedBodyRead(byDispose: true);
                return true;
            }

            return state == BodyReadAbandoned;
        }

        /// <summary>
        /// Ends the head phase: the final response head was parsed and what follows is its body. From
        /// here on reads are body reads, raced against a cancellable token without a per-read
        /// allocation (<see cref="ReadBodyAsync"/>) instead of the head-phase
        /// <see cref="AbandonableTask"/>. Not called after an interim (1xx) head: another head follows.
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

        // A body read before BeginBody would run with head-phase cancellation semantics: refuse it.
        private void ThrowIfInHead()
        {
            if (!_inBody)
                throw new InvalidOperationException("The HTTP/1.1 body cannot be read before BeginBody.");
        }

        /// <summary>
        /// Waits until at least one byte is buffered. Returns false when the stream ended first.
        /// </summary>
        public async Task<bool> EnsureBufferedAsync(CancellationToken ct)
        {
            EnterOperation();
            try
            {
                if (_end > _start)
                    return true;

                return await FillBufferAsync(ct).ConfigureAwait(false) > 0;
            }
            finally
            {
                ExitOperation();
            }
        }

        /// <summary>
        /// Reads one CRLF- (or bare LF-) terminated head or trailer line without the terminator;
        /// <c>""</c> for an empty line. Never null: a caller for which the end of the stream before the
        /// line is not a truncation asks <see cref="EnsureBufferedAsync"/> first.
        /// </summary>
        public ValueTask<string> ReadLineAsync(CancellationToken ct, int maxLength) =>
            ReadLineAsync(s_decodeTextLine, ct, maxLength);

        /// <summary>Reads one chunk-size line (RFC 9112 Section 7.1) and returns the chunk size.</summary>
        public ValueTask<long> ReadChunkSizeAsync(CancellationToken ct, int maxLength)
        {
            ThrowIfInHead();
            return ReadLineAsync(s_decodeChunkSizeLine, ct, maxLength);
        }

        /// <summary>
        /// The one line reader: finds the LF, accumulates a line that spans reads (at most
        /// <paramref name="maxLength"/> plus CRLF) in a pooled buffer, and passes the bytes up to and
        /// including the LF to <paramref name="decode"/>. A stream that ends before the LF, even before
        /// the first byte, is a truncated message: a partial line is never decoded (#661).
        /// </summary>
        private async ValueTask<T> ReadLineAsync<T>(LineDecoder<T> decode, CancellationToken ct, int maxLength)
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
                    if (lfIndex >= 0 && accumulator == null)
                    {
                        var result = decode(_buffer, _start, segmentLength, maxLength);
                        _start = lfIndex + 1;
                        return result;
                    }

                    if (segmentLength > 0)
                    {
                        if (accumulatorCount + segmentLength > maxLength + 2)
                            throw Http11ResponseException.Malformed(LineTooLongMessage);

                        EnsureCapacity(ref accumulator, accumulatorCount + segmentLength, accumulatorCount);
                        Buffer.BlockCopy(_buffer, _start, accumulator, accumulatorCount, segmentLength);
                        accumulatorCount += segmentLength;
                        _start += segmentLength;
                    }

                    if (lfIndex >= 0)
                        return decode(accumulator, 0, accumulatorCount, maxLength);

                    if (await FillBufferAsync(ct).ConfigureAwait(false) == 0)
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

        public async Task ReadExactAsync(byte[] target, int offset, int count, CancellationToken ct)
        {
            int copied = 0;
            while (copied < count)
            {
                int read = await ReadAsync(target, offset + copied, count - copied, ct).ConfigureAwait(false);
                if (read == 0)
                    throw CreateTruncatedMessageException();
                copied += read;
            }
        }

        public Task<int> ReadAsync(byte[] target, int offset, int count, CancellationToken ct)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            if (offset < 0 || count < 0 || offset + count > target.Length)
                throw new ArgumentOutOfRangeException();

            return ReadAsync(new Memory<byte>(target, offset, count), ct).AsTask();
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ThrowIfInHead();
            if (destination.IsEmpty)
                return 0;

            // One state machine: a nested async layer would box a second ValueTask per read.
            EnterOperation();
            try
            {
                int available = _end - _start;
                if (available > 0)
                {
                    BeforeBufferedCopyForTest?.Invoke();
                    int toCopy = Math.Min(available, destination.Length);
                    new ReadOnlyMemory<byte>(_buffer, _start, toCopy).CopyTo(destination);
                    _start += toCopy;
                    return toCopy;
                }

                if (destination.Length >= _buffer.Length)
                {
                    // Every body read can be abandoned (token or Dispose, #656), so it targets
                    // reader-owned memory, never the caller's.
                    var bodyBuffer = _bodyBuffer ??= ByteArrayPool.Rent(
                        Math.Min(destination.Length, MaxBodyReadBufferBytes));
                    int direct = await ReadBodyAsync(
                        bodyBuffer,
                        Math.Min(destination.Length, bodyBuffer.Length),
                        ct).ConfigureAwait(false);
                    if (direct > 0)
                        new ReadOnlySpan<byte>(bodyBuffer, 0, direct).CopyTo(destination.Span);
                    return direct;
                }

                int read = await FillBufferAsync(ct).ConfigureAwait(false);
                if (read == 0)
                    return 0;

                int copy = Math.Min(read, destination.Length);
                new ReadOnlyMemory<byte>(_buffer, _start, copy).CopyTo(destination);
                _start += copy;
                return copy;
            }
            finally
            {
                ExitOperation();
            }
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

            int read = await FillBufferAsync(ct).ConfigureAwait(false);
            if (read == 0)
                throw CreateTruncatedMessageException();

            return _buffer[_start++];
        }

        private async Task<int> FillBufferAsync(CancellationToken ct)
        {
            _start = 0;
            _end = 0;

            int read;
            if (_inBody)
            {
                read = await ReadBodyAsync(_buffer, _buffer.Length, ct).ConfigureAwait(false);
                if (read > 0)
                    _end = read;

                return read;
            }

            var pending = _stream.ReadAsync(_buffer, 0, _buffer.Length, ct);
            if (!ct.CanBeCanceled || pending.IsCompleted)
            {
                read = await pending.ConfigureAwait(false);
            }
            else
            {
                // Head phase (#293): Mono and IL2CPP may never end a pending socket read after
                // the token fired and the transport disposed the connection, so the token wins
                // the race and the read is abandoned. The abandoned read keeps the buffer
                // (Dispose leaves it to the GC) and its end disposes the stream.
                // Published before the await so a concurrent Dispose sees it (Volatile: ARM64).
                Volatile.Write(ref _raceRead, pending);
                read = await AbandonableTask.WaitAsync(pending, ct, _stream).ConfigureAwait(false);
                _raceRead = null;
            }

            if (read > 0)
                _end = read;

            return read;
        }

        /// <summary>
        /// One body-phase read into reader-owned <paramref name="buffer"/> (#345, #656). A read
        /// that completes synchronously is returned as is. A pending read is raced against its
        /// token (when it can fire) and against <see cref="Dispose"/>: Mono and IL2CPP may never
        /// end a pending socket read after the token fired or the connection was disposed (#293),
        /// so the token or Dispose wins and the read is abandoned. The abandoned read keeps the
        /// reader's buffers out of the pool, its fault is observed and its end disposes the
        /// stream. Only one body read owns the reader at a time: a second one is refused (#639).
        /// No allocation beyond the token registration the body source used to make per read.
        /// </summary>
        private ValueTask<int> ReadBodyAsync(byte[] buffer, int count, CancellationToken ct)
        {
            int state = Interlocked.CompareExchange(ref _bodyReadState, BodyReadStarting, BodyReadIdle);
            if (state == BodyReadAbandoned)
                throw CreateAbandonedReadException();
            if (state != BodyReadIdle)
                throw new InvalidOperationException("Another HTTP/1.1 body read is already in progress.");

            // Full fence above: Dispose either sees Starting (and abandons) or is seen here.
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.CompareExchange(ref _bodyReadState, BodyReadIdle, BodyReadStarting);
                throw CreateAbandonedReadException();
            }

            // Owned by this flow until the read completes; set before Pending is published so the
            // winner of the race completes the right operation.
            _bodyReadCore.Reset();
            _bodyReadToken = ct;
            if (Interlocked.CompareExchange(ref _bodyReadState, BodyReadPending, BodyReadStarting) != BodyReadStarting)
                throw CreateAbandonedReadException(); // Dispose won before the stream was touched.

            // From here Dispose may abandon the read at any time; it then fails _bodyReadCore and
            // leaves `buffer` to the GC, so starting the stream read below is still safe.
            // A stream that throws synchronously (a closed socket racing the read start) goes
            // through the completed/abandoned paths below like any other fault, so an abandon that
            // already began is ended and the state goes back to Idle.
            Task<int> pending;
            try
            {
                pending = _stream.ReadAsync(buffer, 0, count, ct);
            }
            catch (Exception ex)
            {
                pending = Task.FromException<int>(ex);
            }

            if (pending.IsCompleted &&
                Interlocked.CompareExchange(ref _bodyReadState, BodyReadIdle, BodyReadPending) == BodyReadPending)
            {
                _bodyReadToken = default;
                return new ValueTask<int>(pending);
            }

            _bodyReadAwaiter = pending.ConfigureAwait(false).GetAwaiter();

            // A token that already fired runs AbandonBodyRead inline here.
            if (ct.CanBeCanceled)
                _bodyReadRegistration = ct.Register(s_abandonBodyRead, this);
            _bodyReadAwaiter.UnsafeOnCompleted(_onBodyReadCompleted ??= OnBodyReadCompleted);
            return new ValueTask<int>(this, _bodyReadCore.Version);
        }

        private ObjectDisposedException CreateAbandonedReadException() =>
            new ObjectDisposedException(
                nameof(BufferedStreamReader),
                Volatile.Read(ref _disposed) != 0
                    ? "The HTTP/1.1 response body was closed."
                    : "A body read was abandoned on cancellation.");

        // Runs as the read's continuation, so GetResult never blocks (the awaiter pattern `await` uses).
        private void OnBodyReadCompleted()
        {
            var read = _bodyReadAwaiter;
            if (Interlocked.CompareExchange(ref _bodyReadState, BodyReadIdle, BodyReadPending) == BodyReadPending)
            {
                // Waits only for a token callback that is running right now and lost the race.
                _bodyReadRegistration.Dispose();
                _bodyReadRegistration = default;
                _bodyReadAwaiter = default;
                _bodyReadToken = default;

                int result;
                try
                {
                    result = read.GetResult();
                }
                catch (Exception ex)
                {
                    _bodyReadCore.SetException(ex);
                    return;
                }

                _bodyReadCore.SetResult(result);
                return;
            }

            // Abandoned: the caller already saw the cancellation. Drop the token registration
            // (after Dispose it is the caller's own, possibly long-lived token, whose callback
            // list would otherwise root this reader), observe the outcome and drop the stream,
            // which can no longer be read in order. _bodyReadToken stays: the queued
            // FailAbandonedBodyRead may still read it.
            _bodyReadRegistration.Dispose();
            _bodyReadRegistration = default;
            _bodyReadAwaiter = default;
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
            Interlocked.Exchange(ref _abandonedBodyRead, AbandonedSocketIo.Entry.Ended)?.End();
        }

        private void AbandonBodyRead()
        {
            if (Interlocked.CompareExchange(ref _bodyReadState, BodyReadAbandoned, BodyReadPending) != BodyReadPending)
                return;

            BeginAbandonedBodyRead(byDispose: false);
        }

        // Runs once, on the side that won the Pending->Abandoned CAS.
        private void BeginAbandonedBodyRead(bool byDispose)
        {
            _bodyReadAbandonedByDispose = byDispose;

            // Recorded before the caller sees the cancellation, so its next socket waits for this
            // read (#369). A completion that already ran left Entry.Ended: end the entry at once.
            var entry = AbandonedSocketIo.Begin();
            if (Interlocked.CompareExchange(ref _abandonedBodyRead, entry, null) != null)
                entry.End();

            // Not inline: the caller's continuation must not run inside CancellationTokenSource.Cancel.
            ThreadPool.QueueUserWorkItem(s_failAbandonedBodyRead, this);
        }

        private void FailAbandonedBodyRead()
        {
            if (_bodyReadAbandonedByDispose)
            {
                _bodyReadCore.SetException(new ObjectDisposedException(
                    nameof(BufferedStreamReader),
                    "The HTTP/1.1 response body was closed while a read was pending."));
                return;
            }

            _bodyReadCore.SetException(new OperationCanceledException(
                "HTTP/1.1 body read was cancelled.",
                _bodyReadToken));
        }

        int IValueTaskSource<int>.GetResult(short token) => _bodyReadCore.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _bodyReadCore.GetStatus(token);

        void IValueTaskSource<int>.OnCompleted(
            Action<object> continuation,
            object state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _bodyReadCore.OnCompleted(continuation, state, token, flags);

        // RFC 9112 Section 2.2: a bare LF also ends the start-line and field lines.
        private static string DecodeTextLine(byte[] source, int offset, int length, int maxLength)
        {
            int payloadLength = length - 1;
            if (payloadLength > 0 && source[offset + payloadLength - 1] == (byte)'\r')
                payloadLength--;

            if (payloadLength > maxLength)
                throw Http11ResponseException.Malformed(LineTooLongMessage);
            if (payloadLength == 0)
                return string.Empty;

            return EncodingHelper.Latin1.GetString(source, offset, payloadLength);
        }

        /// <summary>
        /// Parses the chunk-size line in <paramref name="source"/>, whose last byte is its LF.
        /// RFC 9112 Section 7.1 requires CRLF: the bare-LF tolerance of Section 2.2 covers the
        /// start-line and fields only, so a bare LF fails, and a CR anywhere but before the LF
        /// fails the grammar (#661). Messages never echo the line (#650).
        /// </summary>
        private static long DecodeChunkSizeLine(byte[] source, int offset, int length, int maxLength)
        {
            if (length < 2 || source[offset + length - 2] != (byte)'\r')
                throw Http11ResponseException.Malformed("Chunk-size line is not terminated by CRLF");

            int payloadLength = length - 2;
            if (payloadLength > maxLength)
                throw Http11ResponseException.Malformed(LineTooLongMessage);

            if (!HttpFieldSyntax.TryParseChunkSizeLine(new ReadOnlySpan<byte>(source, offset, payloadLength), out var chunkSize))
                throw Http11ResponseException.Malformed(Http11ResponseParser.InvalidChunkSizeMessage);

            return chunkSize;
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
