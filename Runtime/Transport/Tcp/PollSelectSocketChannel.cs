#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// Provides send and receive primitives over a raw <see cref="Socket"/> using
    /// synchronous non-blocking <c>Socket.Poll</c>/<c>Socket.Select</c> and
    /// <c>Socket.Send</c>/<c>Socket.Receive</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this mode exists:</b> On some IL2CPP targets (consoles, mobile), the runtime's
    /// async socket callbacks (<see cref="SocketAsyncEventArgs"/>) have historically been
    /// unreliable or unavailable. <c>PollSelect</c> bypasses those entirely: a dedicated
    /// poll thread waits for readiness, performs a synchronous read/write, and delivers the
    /// result via reusable <see cref="PollSelectSource"/> instances so the caller's
    /// <c>async</c> pipeline remains unchanged. An operation the kernel can serve at once completes
    /// on the caller's thread without that round trip.
    /// </para>
    /// <para>
    /// <b>Thread model:</b> One background poll thread per channel services both directions.
    /// With nothing pending it blocks on a signal (no CPU). With one direction pending it
    /// polls that direction; with both pending it waits on a single <c>Socket.Select</c> over
    /// read and write interest, so a send stalled on a full kernel buffer never stops the
    /// receive side from draining (full-duplex HTTP/2 cannot deadlock on it). A send whose
    /// data is array-backed is first written inline on the caller's thread (non-blocking);
    /// only the part the kernel did not accept is handed to the poll thread. A receive is tried
    /// inline the same way and queued only when the kernel has nothing to read (#838), or when it is
    /// issued on the poll thread itself (a continuation runs inline there) while a send is queued:
    /// a read loop that keeps finding data must return to the poll loop for the send to progress.
    /// </para>
    /// <para>
    /// <b>Non-blocking sends:</b> every native send goes through the
    /// <c>Socket.Send(IList&lt;ArraySegment&lt;byte&gt;&gt;, SocketFlags, out SocketError)</c> overload,
    /// which makes one native call and returns the count the kernel accepted. Mono's and IL2CPP's
    /// <c>Send(byte[], int, int, SocketFlags, out SocketError)</c> (and the span overload, which
    /// forwards to it) retries <c>WouldBlock</c> until the whole count is written, so on a
    /// non-blocking socket whose peer does not read it never returns (#329). The matching
    /// <c>Receive</c> overload makes one native call in Mono, so receives use it.
    /// </para>
    /// <para>
    /// <b>Receive target:</b> bytes are read straight into the caller's array, by the caller's thread
    /// during the inline attempt and by the poll thread while the receive is queued. A dispose or
    /// cancellation never completes a receive the poll thread is servicing: that thread completes it
    /// itself after its last write, so the caller never gets the array back while it can still be
    /// written (#838).
    /// </para>
    /// <para>
    /// <b>Concurrency contract:</b> At most one concurrent receive and at
    /// most one concurrent <see cref="SendAsync"/> at a time. A second concurrent call to the
    /// same direction throws <see cref="InvalidOperationException"/>.
    /// </para>
    /// <para>
    /// <b>Poll slice:</b> each wait lasts at most 20 ms so a newly issued operation in the
    /// other direction, a cancellation or a dispose is noticed within that bound. An idle
    /// connection with no pending operation does not wake at all; an HTTP/2 connection whose
    /// receive is always pending wakes about 50 times per second (#38 replaced the former
    /// 1 ms spin, documented at 2-10% of a core per idle connection).
    /// </para>
    /// <para>
    /// <b>Cancellation:</b> Cancelling an operation begins disposing the channel without blocking
    /// the cancelling thread: it shuts the socket down (which ends a pending poll at once) and wakes
    /// the poll thread, which leaves its loop, completes what is pending as
    /// <see cref="OperationCanceledException"/> and only then closes the socket (#846), so the
    /// descriptor is never released under a socket call of the poll thread. Cancellation wins: an
    /// operation whose token was cancelled completes as cancelled with that token whatever error
    /// the poll thread hit first, e.g. a send that reached the socket while the cancellation was
    /// tearing it down and failed with "socket shut down" (#415).
    /// </para>
    /// <para>
    /// <b>Close and buffer ownership:</b> the poll thread owns the close of the socket and the
    /// pooled send staging buffer (only it reads and writes it): its exit path closes the socket
    /// after its last socket call and returns the buffer. <see cref="Dispose"/> on another thread
    /// waits a bounded time for that exit and, if the thread is stuck, closes the socket itself and
    /// gives the buffer up (<see cref="ByteArrayPool.Abandon"/>). <see cref="Dispose"/> on the poll thread
    /// (a continuation of a completed operation runs inline there) never waits for itself (#840).
    /// </para>
    /// </remarks>
    internal sealed class PollSelectSocketChannel : ISocketChannel
    {
        /// <summary>Size of the staging buffer for sends whose memory is not array-backed.</summary>
        private const int SendBufferSize = 16 * 1024;

        /// <summary>How long <see cref="Dispose"/> on another thread waits for the poll thread to exit.</summary>
        internal const int DisposeJoinTimeoutMs = 500;

        /// <summary><see cref="BufferState"/>: the poll thread still owns the pooled send buffer.</summary>
        internal const int BuffersOwned = 0;

        /// <summary><see cref="BufferState"/>: the send buffer went back to the pool.</summary>
        internal const int BuffersReturned = 1;

        /// <summary><see cref="BufferState"/>: the poll thread outlived the dispose bound; the send buffer was given up.</summary>
        internal const int BuffersAbandoned = 2;

        /// <summary>Upper bound of one readiness wait, in microseconds (20 ms).</summary>
        internal const int PollSliceUs = 20_000;

        private static int s_threadCounter;

        private readonly Socket _socket;
        private readonly byte[] _sendBuffer;
        // The one-element list passed to Socket.Send (see SendOnce). Only the current owner of
        // the send direction uses it: the SendAsync caller during the inline attempt, then the
        // poll thread once the remainder is queued under _sendLock.
        private readonly ArraySegment<byte>[] _sendSegment = new ArraySegment<byte>[1];
        private readonly Thread _pollThread;
        // Set by ReceiveAsync/SendAsync/Dispose; the poll thread blocks on it while idle.
        private readonly ManualResetEventSlim _workSignal = new ManualResetEventSlim(false);
        // Interlocked: 1 once disposal began (Dispose or a cancellation); the poll loop exits on it.
        private int _disposed;
        // Interlocked: 1 once Dispose ran (the bounded wait for the poll thread happens once).
        private int _disposeCalled;
        // Interlocked: BuffersOwned until the first of the poll thread's exit (return) or a timed-out
        // Dispose (abandon) settles the send buffer; exactly one of them does.
        private int _bufferState;
        private int _joinTimeoutMs = DisposeJoinTimeoutMs;
        private long _pollIterations;

        // ── Per-direction state ───────────────────────────────────────────────
        // Guarded by _recvLock / _sendLock respectively.

        private readonly object _recvLock = new object();
        private readonly PollSelectSource _recvSource = new PollSelectSource();
        private byte[] _recvTarget;
        private int _recvOffset;
        private int _recvCount;
        private bool _recvBusy;      // a ReceiveAsync owns the receive direction (inline or queued)
        private bool _recvPending;   // the receive is queued for the poll thread
        private bool _recvServicing; // the poll thread may be writing the queued receive's target (#838)

        private readonly object _sendLock = new object();
        private readonly PollSelectSource _sendSource = new PollSelectSource();
        private ReadOnlyMemory<byte> _sendData;
        private int _sendOffset;
        private bool _sendBusy;    // a SendAsync owns the send direction (inline or queued)
        private bool _sendPending; // the remainder is queued for the poll thread
        private bool _sendServicing; // the poll thread is reading the queued send's memory (#1466)

        public PollSelectSocketChannel(Socket socket)
        {
            _socket = socket ?? throw new ArgumentNullException(nameof(socket));
            _socket.Blocking = false; // Required for non-blocking Poll-based I/O.

            _sendBuffer = ByteArrayPool.Rent(SendBufferSize);

            int id = Interlocked.Increment(ref s_threadCounter);
            _pollThread = new Thread(RunPollLoop)
            {
                IsBackground = true,
                Name = $"TurboHTTP.PollSelect-{id}",
            };
            _pollThread.Start();
        }

        /// <summary>Poll-loop iterations so far (test hook for the idle-CPU bound, #38).</summary>
        internal long PollIterations => Interlocked.Read(ref _pollIterations);

        /// <summary>
        /// Test hook: runs right before the cancellation callback is registered, so a test can
        /// cancel the token there and make the registration run inline (#170).
        /// </summary>
        internal Action TestHookBeforeRegister { get; set; }

        /// <summary>
        /// Test hook: runs when a send failed, before the failure completes it, so a test can cancel
        /// the send's token in between (#415). It runs on the caller's thread for the inline attempt
        /// and on the poll thread for a queued send.
        /// </summary>
        internal Action TestHookSendFailing { get; set; }

        /// <summary>Test hook: as <see cref="TestHookSendFailing"/>, for a receive.</summary>
        internal Action TestHookReceiveFailing { get; set; }

        /// <summary>
        /// Test hook: runs on the poll thread once it left its loop, right before it closes the
        /// socket, so a test can observe the close order (#846) or hold the thread past the dispose
        /// bound (#840).
        /// </summary>
        internal Action TestHookBeforeClose { get; set; }

        /// <summary>
        /// Test hook: runs right before each native receive, so a test can dispose, cancel or drain
        /// the socket there (#838): on the caller's thread for the inline attempt, on the poll thread
        /// for a queued receive it took for servicing.
        /// </summary>
        internal Action TestHookReceiveServicing { get; set; }

        /// <summary>
        /// Test hook: runs on the poll thread once a queued receive read its bytes from the socket,
        /// before it completes the receive, so a test can dispose or cancel in between (#839).
        /// </summary>
        internal Action TestHookReceiveServiced { get; set; }

        /// <summary>Test hook: as <see cref="TestHookReceiveServiced"/>, once a queued send wrote its last byte.</summary>
        internal Action TestHookSendServiced { get; set; }

        /// <summary>
        /// Test hook: runs on the poll thread once it took a queued send for servicing, right before
        /// it reads the caller's memory, so a test can fail the send in between (#1466).
        /// </summary>
        internal Action TestHookSendServicing { get; set; }

        /// <summary>
        /// Test hook: runs on the caller's thread when an operation was queued as pending and
        /// before the channel checks for a racing dispose, so a test can dispose it there (#839).
        /// </summary>
        internal Action TestHookBeforePublish { get; set; }

        /// <summary>
        /// <see cref="BuffersOwned"/>, <see cref="BuffersReturned"/> or <see cref="BuffersAbandoned"/>.
        /// </summary>
        internal int BufferState => Volatile.Read(ref _bufferState);

        /// <summary>Test hook: the bound of <see cref="Dispose"/>'s wait for the poll thread.</summary>
        internal void SetDisposeJoinTimeoutForTest(int milliseconds) => Volatile.Write(ref _joinTimeoutMs, milliseconds);

        // ── Public API ────────────────────────────────────────────────────────

        /// <summary>
        /// Receives into <paramref name="buffer"/>: straight into its array, or through a pooled one when it has
        /// none.
        /// </summary>
        /// <exception cref="InvalidOperationException">A receive is already in flight.</exception>
        public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct)
        {
            return MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out var segment)
                ? ReceiveAsync(segment.Array, segment.Offset, segment.Count, ct)
                : ReceiveThroughPooledArrayAsync(buffer, ct);
        }

        // The receive runs inside the try, so a refused one returns the array too.
        private async ValueTask<int> ReceiveThroughPooledArrayAsync(Memory<byte> destination, CancellationToken ct)
        {
            byte[] array = ByteArrayPool.Rent(destination.Length);
            try
            {
                // The pool may return a larger array: ask for no more than the destination holds (#842).
                int received = await ReceiveAsync(array, 0, destination.Length, ct).ConfigureAwait(false);
                array.AsMemory(0, received).CopyTo(destination);
                return received;
            }
            finally
            {
                ByteArrayPool.Return(array);
            }
        }

        /// <summary>
        /// Receives up to <paramref name="count"/> bytes straight into <paramref name="buffer"/>.
        /// Returns bytes read (0 = graceful close). Usually completes synchronously when the kernel
        /// already has data, the end of stream or an error; the caller must leave the range alone until
        /// the returned task completes.
        /// </summary>
        /// <exception cref="InvalidOperationException">A receive is already in flight.</exception>
        public ValueTask<int> ReceiveAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            ThrowIfCancelledOrDisposed(ct);

            lock (_recvLock)
            {
                if (_recvBusy)
                    throw new InvalidOperationException(
                        "PollSelectSocketChannel does not support concurrent ReceiveAsync calls.");
                _recvBusy = true;
            }

            // Inline fast path (#838). A zero-byte receive skips it: it waits for readability, which
            // only the poll reports. So does a receive that would keep the poll thread from a send.
            bool done = false;
            int received = 0;
            Exception failure = null;
            if (count > 0 && !IsHoldingUpQueuedSend())
            {
                try
                {
                    done = TryReceive(buffer, offset, count, out received);
                }
                catch (Exception ex)
                {
                    TestHookReceiveFailing?.Invoke();
                    failure = MapException(DisposedFailure(ex), default);
                    done = true;
                }

                if (done && failure == null && !ct.IsCancellationRequested)
                {
                    lock (_recvLock) { _recvBusy = false; }
                    return new ValueTask<int>(received);
                }
            }

            lock (_recvLock)
            {
                _recvSource.Reset();
                if (done)
                {
                    _recvBusy = false;
                }
                else
                {
                    _recvTarget = buffer;
                    _recvOffset = offset;
                    _recvCount = count;
                    _recvPending = true;
                }
            }

            // An inline failure, or a result whose token was cancelled meanwhile, goes through the
            // source, so it surfaces through the returned task exactly as from the poll thread.
            var vt = _recvSource.AsValueTask();
            if (failure != null)
                _recvSource.SetException(failure);
            else if (done)
                _recvSource.SetResult(received);
            else
                PublishWork();

            if (!ct.CanBeCanceled)
                return vt;

            // Cancellation begins the dispose: shut down, wake the poll thread, let it close (#846).
            TestHookBeforeRegister?.Invoke();
            var reg = SocketChannelCancellation.DisposeOnCancel(this, ct);
            return WrapWithCancellationCleanup(vt, reg, ct);
        }

        /// <summary>Sends all bytes in <paramref name="data"/>.</summary>
        /// <exception cref="InvalidOperationException">A send is already in flight.</exception>
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            ThrowIfCancelledOrDisposed(ct);

            if (data.IsEmpty)
                return default;

            lock (_sendLock)
            {
                if (_sendBusy)
                    throw new InvalidOperationException(
                        "PollSelectSocketChannel does not support concurrent SendAsync calls.");
                _sendBusy = true;
            }

            // Inline fast path: write what the kernel accepts now, straight from the caller's
            // array (the pooled _sendBuffer stays poll-thread-only, so Dispose may return it).
            int sent = 0;
            if (MemoryMarshal.TryGetArray(data, out _))
            {
                try
                {
                    sent = SendAvailable(data, 0, allowCopy: false);
                }
                catch (Exception ex)
                {
                    TestHookSendFailing?.Invoke();
                    lock (_sendLock) { _sendBusy = false; }
                    if (SocketChannelCancellation.Wins(ex, ct))
                        throw SocketChannelCancellation.Cancelled(ex, ct);
                    ThrowMapped(DisposedFailure(ex), ct);
                }

                if (sent == data.Length)
                {
                    lock (_sendLock) { _sendBusy = false; }
                    return default;
                }
            }

            lock (_sendLock)
            {
                _sendSource.Reset();
                _sendData = data;
                _sendOffset = sent;
                _sendPending = true;
            }

            var vt = _sendSource.AsVoidValueTask();
            PublishWork();
            if (!ct.CanBeCanceled)
                return vt;

            TestHookBeforeRegister?.Invoke();
            var reg = SocketChannelCancellation.DisposeOnCancel(this, ct);
            return WrapSendWithCancellationCleanup(vt, reg, ct);
        }

        // ── Poll loop (background thread) ─────────────────────────────────────

        private void RunPollLoop()
        {
            // Reused for Socket.Select (only when both directions are pending).
            var readList = new List<Socket>(1);
            var writeList = new List<Socket>(1);

            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    Interlocked.Increment(ref _pollIterations);

                    // Reset BEFORE sampling the pending flags: a producer that publishes after the
                    // sample sets the signal after this reset, so its wake-up is never lost.
                    _workSignal.Reset();

                    bool recv, send;
                    lock (_recvLock) { recv = _recvPending; }
                    lock (_sendLock) { send = _sendPending; }

                    if (!recv && !send)
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                            break;
                        _workSignal.Wait();
                        continue;
                    }

                    bool readable = false, writable = false;
                    try
                    {
                        if (recv && send)
                        {
                            readList.Clear();
                            writeList.Clear();
                            readList.Add(_socket);
                            writeList.Add(_socket);
                            Socket.Select(readList, writeList, null, PollSliceUs);
                            readable = readList.Count > 0;
                            writable = writeList.Count > 0;
                        }
                        else if (recv)
                        {
                            readable = _socket.Poll(PollSliceUs, SelectMode.SelectRead);
                        }
                        else
                        {
                            writable = _socket.Poll(PollSliceUs, SelectMode.SelectWrite);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Socket failed (or was closed by a timed-out Dispose): fail whatever is pending.
                        if (recv) FailRecv(ex);
                        if (send) FailSend(ex);
                        continue;
                    }

                    // Disposal shut the socket down, which reports it readable: leave instead of
                    // reading the shutdown as end of stream.
                    if (Volatile.Read(ref _disposed) != 0)
                        break;

                    if (readable) ServiceRecv();
                    if (writable) ServiceSend();
                }
            }
            finally
            {
                ExitPollLoop();
            }
        }

        /// <summary>
        /// The poll thread's exit: no socket call of this thread is in flight any more, so the
        /// socket is closed here (#846) and the pooled send buffer, which only this thread uses, goes back
        /// to the pool unless a timed-out <see cref="Dispose"/> already gave it up (#840). Pending
        /// operations fail last: their continuations may run inline on this thread.
        /// </summary>
        private void ExitPollLoop()
        {
            // Also covers a loop that died of an exception: later operations fail instead of hanging.
            Interlocked.Exchange(ref _disposed, 1);

            TestHookBeforeClose?.Invoke();
            try { _socket.Dispose(); } catch { }

            if (Interlocked.CompareExchange(ref _bufferState, BuffersReturned, BuffersOwned) == BuffersOwned)
            {
                ByteArrayPool.Return(_sendBuffer);
            }

            // Signal any pending sources so awaiters don't hang.
            AbortPendingOperations();
        }

        private void ServiceRecv()
        {
            byte[] target;
            int offset, count;

            // While _recvServicing is set this thread may write the caller's array outside the lock,
            // so AbortPendingOperations leaves the receive pending instead of failing it: the caller
            // must not see the receive end (and reuse the array) while it can still be written (#838).
            lock (_recvLock)
            {
                if (!_recvPending) return;
                target = _recvTarget;
                offset = _recvOffset;
                count = _recvCount;
                _recvServicing = true;
            }

            int received;
            try
            {
                if (!TryReceive(target, offset, count, out received))
                {
                    // Still pending: the loop polls again, or exits on a dispose and fails it.
                    lock (_recvLock) { _recvServicing = false; }
                    return;
                }

                TestHookReceiveServiced?.Invoke();
            }
            catch (Exception ex)
            {
                lock (_recvLock) { _recvServicing = false; }
                FailRecv(ex);
                return;
            }

            // Nobody else completes a receive that is being serviced, so it is still pending here.
            PollSelectSource src;
            lock (_recvLock)
            {
                _recvServicing = false;
                src = EndPendingRecv();
            }

            src.SetResult(received);
        }

        /// <summary>
        /// True on the poll thread while a send is queued for it. A receive issued there comes from a
        /// continuation running inside the poll loop; completing it inline would let a reader that keeps
        /// finding data stay in that continuation, and the queued send would never be serviced (#838).
        /// </summary>
        private bool IsHoldingUpQueuedSend()
        {
            if (Thread.CurrentThread != _pollThread)
                return false;

            lock (_sendLock) { return _sendPending; }
        }

        /// <summary>
        /// One native non-blocking receive straight into <paramref name="buffer"/>. Returns false when
        /// there is nothing to deliver: the kernel has no data yet (or readiness was spurious), or this
        /// channel's own disposal shut the socket down, which is not the peer's end of stream.
        /// </summary>
        private bool TryReceive(byte[] buffer, int offset, int count, out int received)
        {
            TestHookReceiveServicing?.Invoke();

            received = _socket.Receive(buffer, offset, count, SocketFlags.None, out var rawErr);
            // A raw errno (EAGAIN unmapped on an IL2CPP player, #1290) must still read as WouldBlock.
            var err = SocketErrorNormalizer.Normalize(rawErr);

            // Do NOT deliver 0 bytes here, which would falsely signal EOF to the parser.
            if (err == SocketError.WouldBlock)
                return false;

            if (err != SocketError.Success)
                throw new SocketException((int)err);

            return received != 0 || Volatile.Read(ref _disposed) == 0;
        }

        /// <summary>
        /// Ends the queued receive and returns its source for the caller to complete outside the lock.
        /// Call under <c>_recvLock</c> with a receive pending and not being serviced.
        /// </summary>
        private PollSelectSource EndPendingRecv()
        {
            _recvPending = false;
            _recvBusy = false;
            _recvTarget = null; // do not keep the caller's array alive
            return _recvSource;
        }

        private void ServiceSend()
        {
            PollSelectSource src;
            ReadOnlyMemory<byte> data;
            int offset;

            // While _sendServicing is set this thread reads the caller's memory outside the lock, so
            // AbortPendingOperations leaves the send pending instead of failing it: the caller must
            // not see the send end (and reuse its memory) while it is still being read (#1466).
            lock (_sendLock)
            {
                if (!_sendPending) return;
                src = _sendSource;
                data = _sendData;
                offset = _sendOffset;
                _sendServicing = true;
            }

            int total;
            try
            {
                TestHookSendServicing?.Invoke();
                total = SendAvailable(data, offset, allowCopy: true);
            }
            catch (Exception ex)
            {
                lock (_sendLock) { _sendServicing = false; }
                FailSend(ex);
                return;
            }

            if (total < data.Length)
            {
                // Kernel buffer full: record progress and return to the loop, which waits on
                // read+write interest so the receive side keeps being serviced meanwhile. A dispose
                // that left the send pending meanwhile ends the loop, whose exit fails it.
                lock (_sendLock)
                {
                    _sendServicing = false;
                    _sendOffset = total;
                }
                return;
            }

            lock (_sendLock) { _sendServicing = false; }

            TestHookSendServiced?.Invoke();

            // Claim the send under the guard AbortPendingOperations uses: a dispose may have failed it
            // since the read ended, and then its source is already complete (#839).
            lock (_sendLock)
            {
                if (!_sendPending) return;
                _sendPending = false;
                _sendBusy = false;
                _sendData = default;
            }

            src.SetResult(0);
        }

        /// <summary>
        /// Writes from <paramref name="offset"/> until the payload is done or the kernel would
        /// block. Returns the new offset. Array-backed data is sent in place; other memory is
        /// staged through <c>_sendBuffer</c>, which only the poll thread may use
        /// (<paramref name="allowCopy"/>).
        /// </summary>
        private int SendAvailable(ReadOnlyMemory<byte> data, int offset, bool allowCopy)
        {
            bool isArray = MemoryMarshal.TryGetArray(data, out var segment);
            if (!isArray && !allowCopy)
                return offset;

            while (offset < data.Length)
            {
                int sent;
                SocketError err;
                if (isArray)
                {
                    sent = SendOnce(segment.Array, segment.Offset + offset, data.Length - offset, out err);
                }
                else
                {
                    int toSend = Math.Min(data.Length - offset, _sendBuffer.Length);
                    data.Slice(offset, toSend).Span.CopyTo(_sendBuffer.AsSpan(0, toSend));
                    sent = SendOnce(_sendBuffer, 0, toSend, out err);
                }

                if (err == SocketError.WouldBlock || (err == SocketError.Success && sent == 0))
                    break;

                if (err != SocketError.Success)
                    throw new SocketException((int)err);

                offset += sent;
            }

            return offset;
        }

        /// <summary>
        /// One native send of at most <paramref name="count"/> bytes; returns what the kernel
        /// accepted (0 with <see cref="SocketError.WouldBlock"/> when its buffer is full). Uses the
        /// list overload because the array overload loops on <c>WouldBlock</c> in Mono and IL2CPP
        /// (#329). That overload allocates two one-element arrays per call there; a send that
        /// never returns is the worse cost.
        /// </summary>
        private int SendOnce(byte[] array, int offset, int count, out SocketError err)
        {
            _sendSegment[0] = new ArraySegment<byte>(array, offset, count);
            try
            {
                int sent = _socket.Send(_sendSegment, SocketFlags.None, out var rawErr);
                // A raw errno (EAGAIN unmapped on an IL2CPP player, #1290) must still read as WouldBlock.
                err = SocketErrorNormalizer.Normalize(rawErr);
                return sent;
            }
            finally
            {
                _sendSegment[0] = default; // do not keep the caller's array alive
            }
        }

        private void FailRecv(Exception ex)
        {
            TestHookReceiveFailing?.Invoke();

            PollSelectSource src;
            lock (_recvLock)
            {
                if (!_recvPending) return;
                src = EndPendingRecv();
            }

            src.SetException(MapException(DisposedFailure(ex), default));
        }

        private void FailSend(Exception ex)
        {
            TestHookSendFailing?.Invoke();

            PollSelectSource src;
            lock (_sendLock)
            {
                if (!_sendPending) return;
                _sendPending = false;
                _sendBusy = false;
                _sendData = default;
                src = _sendSource;
            }

            src.SetException(MapException(DisposedFailure(ex), default));
        }

        /// <summary>
        /// A failure met after <see cref="Dispose"/> began (e.g. "socket shut down") is reported as
        /// that disposal, the way the former close-first dispose reported its
        /// <see cref="ObjectDisposedException"/>. A disposal begun by token cancellation keeps the
        /// raw error: the cancellation wrapper reports it as the cancellation's cause (#415).
        /// </summary>
        private Exception DisposedFailure(Exception ex) =>
            Volatile.Read(ref _disposeCalled) != 0 && !(ex is OperationCanceledException)
                ? new ObjectDisposedException("The PollSelect channel was disposed.", ex)
                : ex;

        private void AbortPendingOperations()
        {
            // Signal any pending sources so awaiters receive OperationCanceledException
            // rather than hanging indefinitely after the poll loop exits.
            PollSelectSource recvSrc = null, sendSrc = null;
            lock (_recvLock)
            {
                // As the send below: a receive the poll thread is servicing stays pending, and that
                // thread completes it once it no longer writes the caller's array (#838).
                if (_recvPending && !_recvServicing)
                    recvSrc = EndPendingRecv();
            }
            lock (_sendLock)
            {
                // A send the poll thread is reading stays pending: that thread fails it itself once
                // the read ends (its loop sees the dispose and exits through here), so the caller
                // never sees it end while its memory is still in use (#1466). Never set when the
                // poll thread runs this from its exit.
                if (_sendPending && !_sendServicing)
                {
                    sendSrc = _sendSource;
                    _sendPending = false;
                    _sendBusy = false;
                    _sendData = default;
                }
            }
            recvSrc?.SetException(new OperationCanceledException("Channel disposed."));
            sendSrc?.SetException(new OperationCanceledException("Channel disposed."));
        }

        private void PublishWork()
        {
            TestHookBeforePublish?.Invoke();
            _workSignal.Set();

            // Dispose raced the publish: the poll thread may already be gone, so fail the
            // operation here instead of leaving it pending forever (idempotent with the thread).
            if (Volatile.Read(ref _disposed) != 0)
                AbortPendingOperations();
        }

        // ── Disposal ──────────────────────────────────────────────────────────

        /// <summary>
        /// Disposes the channel. On another thread it waits up to <see cref="DisposeJoinTimeoutMs"/>
        /// for the poll thread to close the socket and return the send buffer; past that bound it
        /// closes the socket itself and gives the buffer up; a receive or send that thread is still
        /// servicing then stays pending until the thread lets go of the caller's memory. On the poll thread (from an inline
        /// continuation) it returns at once and the thread's exit does both (#840).
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeCalled, 1) != 0)
                return;

            BeginDispose();

            // Joining itself would only time out, and abandon the buffer the exit path returns.
            if (Thread.CurrentThread == _pollThread)
                return;

            if (_pollThread.Join(Volatile.Read(ref _joinTimeoutMs)))
                return; // the exit path closed the socket and returned the send buffer

            // Pathological (e.g. the thread was not scheduled within the bound): close here, and
            // give the buffer up rather than return it while the thread might still use it.
            // (_workSignal is deliberately not disposed: a racing ReceiveAsync/SendAsync may still
            // Set it; it holds no unmanaged handle until a wait blocks, and that handle is
            // finalizable.)
            try { _socket.Dispose(); } catch { }
            if (Interlocked.CompareExchange(ref _bufferState, BuffersAbandoned, BuffersOwned) == BuffersOwned)
            {
                ByteArrayPool.Abandon(_sendBuffer);
            }
        }

        /// <summary>
        /// Starts disposal without blocking (Dispose and token cancellation): marks the channel
        /// disposed, shuts the socket down so a pending poll ends at once with the descriptor still
        /// open, and wakes an idle poll thread. The poll thread closes the socket on its way out.
        /// </summary>
        public void BeginDispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            _workSignal.Set();
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private void ThrowIfCancelledOrDisposed(CancellationToken ct)
        {
            var refusal = SocketChannelCancellation.Refusal(
                Volatile.Read(ref _disposed) != 0, nameof(PollSelectSocketChannel), ct);
            if (refusal != null)
                throw refusal;
        }

        /// <summary>
        /// Maps a socket failure: disposal/abort while <paramref name="ct"/> is cancelled becomes
        /// <c>OperationCanceledException(ct)</c>; any other disposal/abort becomes a plain
        /// <see cref="OperationCanceledException"/> (the socket is only disposed by cancellation or
        /// channel disposal); everything else passes through.
        /// </summary>
        private static Exception MapException(Exception ex, CancellationToken ct)
        {
            SocketError code = ex is SocketException se ? SocketErrorNormalizer.Normalize(se) : SocketError.Success;
            bool aborted = ex is ObjectDisposedException ||
                           code == SocketError.OperationAborted ||
                           code == SocketError.Interrupted;

            if (ex is OperationCanceledException oce)
            {
                return ct.IsCancellationRequested ? new OperationCanceledException(oce.Message, oce, ct) : oce;
            }

            if (!aborted)
                return ex;

            return ct.IsCancellationRequested
                ? SocketChannelCancellation.Cancelled(ex, ct)
                : new OperationCanceledException("Socket I/O was cancelled (socket disposed or aborted).", ex);
        }

        private static void ThrowMapped(Exception ex, CancellationToken ct)
        {
            var mapped = MapException(ex, ct);
            if (ReferenceEquals(mapped, ex))
                ExceptionDispatchInfo.Capture(ex).Throw();
            throw mapped;
        }

        // Cancellation wins (#415): once the caller's token is cancelled, any failure of the
        // operation is reported as that cancellation. The registration disposes the socket, and
        // the poll thread can meet it half torn down (shut down, not yet closed), so the error it
        // reports is not always an abort. It wins over a result too (#1616, as SAEA since #1526):
        // the poll thread can complete the operation after the registration began the dispose
        // (bytes or the peer's end of stream already read, the last byte already written), and the
        // caller must not see that result from a channel its cancellation disposed.
        private static async ValueTask<int> WrapWithCancellationCleanup(
            ValueTask<int> task, CancellationTokenRegistration reg, CancellationToken ct)
        {
            try
            {
                int received = await task.ConfigureAwait(false);
                ThrowIfResultLostToCancellation(ct);
                return received;
            }
            catch (Exception ex) when (SocketChannelCancellation.Wins(ex, ct))
            {
                throw SocketChannelCancellation.Cancelled(ex, ct);
            }
            finally { reg.Dispose(); }
        }

        private static async ValueTask WrapSendWithCancellationCleanup(
            ValueTask task, CancellationTokenRegistration reg, CancellationToken ct)
        {
            try
            {
                await task.ConfigureAwait(false);
                ThrowIfResultLostToCancellation(ct);
            }
            catch (Exception ex) when (SocketChannelCancellation.Wins(ex, ct))
            {
                throw SocketChannelCancellation.Cancelled(ex, ct);
            }
            finally { reg.Dispose(); }
        }

        /// <summary>
        /// Cancellation wins over a result (#1616): thrown inside the wrapper's try, so its finally
        /// still disposes the registration. The exception carries <paramref name="ct"/>, so the
        /// wrapper's filter lets it pass unchanged.
        /// </summary>
        private static void ThrowIfResultLostToCancellation(CancellationToken ct)
        {
            if (SocketChannelCancellation.Wins(null, ct))
                throw SocketChannelCancellation.Cancelled(null, ct);
        }
    }

    // ── PollSelectSource ──────────────────────────────────────────────────────

    /// <summary>
    /// Reusable <see cref="IValueTaskSource{T}"/> / <see cref="IValueTaskSource"/> bridge
    /// for <see cref="PollSelectSocketChannel"/>. One instance per direction, reset between
    /// operations via <see cref="Reset"/>. Implements the non-generic <see cref="IValueTaskSource"/>
    /// interface to support zero-allocation <see cref="System.Threading.Tasks.ValueTask"/>
    /// (void) returns for the send direction without wrapping in a <c>Task</c>.
    /// </summary>
    internal sealed class PollSelectSource : IValueTaskSource<int>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<int> _core;

        /// <summary>Resets the source for a new operation. Call before each use.</summary>
        public void Reset() => _core.Reset();

        /// <summary>Returns a <see cref="System.Threading.Tasks.ValueTask{T}"/> for the receive path.</summary>
        public System.Threading.Tasks.ValueTask<int> AsValueTask()
            => new System.Threading.Tasks.ValueTask<int>(this, _core.Version);

        /// <summary>
        /// Returns a non-allocating <see cref="System.Threading.Tasks.ValueTask"/> for the send path.
        /// Uses the non-generic <see cref="IValueTaskSource"/> interface to avoid wrapping in a
        /// <c>Task</c>.
        /// </summary>
        public System.Threading.Tasks.ValueTask AsVoidValueTask()
            => new System.Threading.Tasks.ValueTask((IValueTaskSource)this, _core.Version);

        public void SetResult(int value) => _core.SetResult(value);
        public void SetException(Exception ex) => _core.SetException(ex);

        // ── IValueTaskSource<int> ──────────────────────────────────────────────
        int IValueTaskSource<int>.GetResult(short token) => _core.GetResult(token);
        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);
        void IValueTaskSource<int>.OnCompleted(Action<object> c, object s, short t, ValueTaskSourceOnCompletedFlags f)
            => _core.OnCompleted(c, s, t, f);

        // ── IValueTaskSource (non-generic, for void ValueTask) ─────────────────
        void IValueTaskSource.GetResult(short token) => _core.GetResult(token); // result value ignored
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object> c, object s, short t, ValueTaskSourceOnCompletedFlags f)
            => _core.OnCompleted(c, s, t, f);
    }
}
