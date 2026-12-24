#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// Provides send and receive primitives over a raw <see cref="Socket"/> using
    /// <see cref="SocketAsyncEventArgs"/> (SAEA) for both directions. The channel allocates nothing per
    /// operation, pending or not: both directions return their reusable <see cref="SaeaCompletionSource"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Duplex design:</b> Two SAEA instances — one for receive, one for send. Each has its
    /// own pinned pooled buffer and its own <see cref="SaeaCompletionSource"/>. Both directions
    /// can proceed concurrently (HTTP/1.1 is half-duplex in practice, but the channel does not
    /// impose ordering).
    /// </para>
    /// <para>
    /// <b>Concurrency contract:</b> At most one concurrent receive and at most one concurrent
    /// <see cref="SendAsync"/> at a time; an operation lasts until its <see cref="ValueTask"/> was
    /// awaited. Violating this contract is detected at runtime and throws
    /// <see cref="InvalidOperationException"/>.
    /// </para>
    /// <para>
    /// <b>Buffer ownership:</b> Both pinned buffers are rented from
    /// <see cref="ByteArrayPool"/> at construction. They are NOT returned until any
    /// in-flight SAEA operations have completed (the kernel is done with the buffer), ensuring
    /// no memory-corruption window between socket-disposal-triggered OperationAborted and
    /// the caller-side ArrayPool return.
    /// </para>
    /// <para>
    /// <b>Caller buffers (#845):</b> on selector platforms a receive into array-backed memory submits a
    /// zero-byte operation, which only waits until the socket is readable, and then receives straight into
    /// the caller's array: no copy, and one call can take more than <see cref="ReceiveBufferSize"/>. The OS
    /// operation never holds the caller's array, because a cancelled or disposed receive fails at once while
    /// that operation may still be in flight (#384), and its caller may reuse the array from then on. The
    /// thread that ends an operation claims its source first (<see cref="SaeaCompletionSource.TryClaim"/>):
    /// from there on nothing else can end it, so the caller's memory is touched only while the caller waits.
    /// On Windows, where the OS pins the buffer for the operation, the pooled buffer stays in between.
    /// </para>
    /// <para>
    /// <b>Cancellation:</b> <see cref="CancellationToken"/> cancellation disposes the channel
    /// (<see cref="Dispose"/>), which fails the pending operation with
    /// <see cref="OperationCanceledException"/> at once, without waiting for an OS completion that
    /// IL2CPP may never post (#384).
    /// </para>
    /// <para>
    /// <b>Descriptor lifetime (#384):</b> on selector platforms (kqueue/epoll) the socket is shut
    /// down on dispose and closed only once every submitted operation ended, or at
    /// <see cref="SocketHandleHold.HoldTimeout"/>. IL2CPP's close does not remove a pending job from
    /// its selector, so a descriptor closed under a pending receive could be reused by the next
    /// socket and its first receive dispatched to the stale job.
    /// </para>
    /// </remarks>
    internal sealed class SaeaSocketChannel : IDisposable
    {
        /// <summary>Minimum size of the pinned receive buffer.</summary>
        private const int ReceiveBufferSize = 16 * 1024;

        /// <summary>
        /// Minimum size of the pinned send buffer: one maximum TLS record (RFC 5246 section 6.2.3: 2^14 + 2048
        /// bytes and a 5-byte header), so a full record is one send operation, not two (#908).
        /// </summary>
        private const int SendBufferSize = 16 * 1024 + 2048 + 5;

        /// <summary>
        /// Close-first platforms (Windows): how long after <see cref="Dispose"/> closed the socket an in-flight
        /// completion may take before the buffers are given up and leaked (#168). Selector platforms
        /// hold the descriptor for <see cref="SocketHandleHold.HoldTimeout"/> instead (#384).
        /// </summary>
        internal const int DisposeDrainTimeoutMs = 500;

        // Volatile: 1 = shut down, drain, then close (selector platforms end a pending operation on
        // shutdown); 0 = close first (Windows, SaeaPlatformDetection.CloseAbortsPendingIoFor).
        private static int s_shutdownBeforeClose = SaeaPlatformDetection.CloseAbortsPendingIo ? 0 : 1;

        private static long s_buffersLeakedOnDispose;

        private readonly Socket _socket;
        private readonly SocketAsyncEventArgs _recvSaea;
        private readonly SocketAsyncEventArgs _sendSaea;
        private readonly SaeaCompletionSource _recvSource;
        private readonly SaeaCompletionSource _sendSource;
        private readonly byte[] _recvBuffer;
        private readonly byte[] _sendBuffer;

        // True where a receive into array-backed memory bypasses _recvBuffer (selector platforms). Fixed per channel.
        private readonly bool _receivesIntoCallerArray;

        // The current operation's caller memory. Written by the starter before the operation is submitted, then
        // owned by the thread that ends the OS operation; touched only while that thread holds the source's claim.
        private Memory<byte> _recvTarget;
        private bool _recvDirect;
        private ReadOnlyMemory<byte> _sendRest;

        // In-flight tracking: 0 = idle, 1 = operation submitted to OS (for a receive also until its
        // result left _recvBuffer, #847; for a send until its last chunk ended).
        // Used to guard against concurrent same-direction calls (runtime detection)
        // and to defer ArrayPool.Return until the OS completion has fired (correct
        // buffer lifetime on every platform, where the kernel owns the buffer
        // until the completion event is posted).
        private volatile int _recvActive;
        private volatile int _sendActive;

        // 1 once the OS completion of the current operation arrived: Dispose then leaves the result
        // to it, so the operation's own error stays the cause (#415). Reset when an operation starts.
        private volatile int _recvCompleting;
        private volatile int _sendCompleting;

        private int _disposed;
        // Interlocked: 1 once the socket was closed and the buffers released or given up (exactly once).
        private int _released;
        // The fallback bound for an operation that never ends; set by Dispose, disposed on release.
        private Timer _releaseBound;
        // Test override of the release bound in milliseconds, or -1 for the platform default.
        private int _boundOverrideMs = -1;
        private int _buffersReleased;

        public SaeaSocketChannel(Socket socket)
        {
            _socket = socket ?? throw new ArgumentNullException(nameof(socket));
            _receivesIntoCallerArray = ShutdownBeforeClose;

            _recvBuffer = ByteArrayPool.Rent(ReceiveBufferSize);
            _sendBuffer = ByteArrayPool.Rent(SendBufferSize);

            _recvSource = new SaeaCompletionSource();
            _sendSource = new SaeaCompletionSource();

            _recvSaea = new SocketAsyncEventArgs();
            _recvSaea.SetBuffer(_recvBuffer, 0, _recvBuffer.Length);
            _recvSaea.Completed += OnRecvCompleted;

            _sendSaea = new SocketAsyncEventArgs();
            _sendSaea.SetBuffer(_sendBuffer, 0, _sendBuffer.Length);
            _sendSaea.Completed += OnSendCompleted;
        }

        /// <summary>
        /// Test hook: runs right before the cancellation callback is registered, so a test can
        /// cancel the token there and make the registration dispose the socket inline (#170).
        /// </summary>
        internal Action TestHookBeforeRegister { get; set; }

        /// <summary>
        /// Test hook: runs on the completing thread when a pending receive ends, with its socket error,
        /// before the channel marks the receive as ended. <see cref="Dispose"/> cannot close the socket
        /// on the shutdown-first path until this returned, so a test can check the descriptor's state
        /// at the exact moment the receive ended (#410).
        /// </summary>
        internal Action<SocketError> TestHookReceiveEnded { get; set; }

        /// <summary>
        /// Test hook: runs on the completing thread right after the channel recorded that a pending
        /// receive's OS completion arrived, before it resolves the caller. A <see cref="Dispose"/> from
        /// here leaves the result to the completion, so its socket error stays the cause (#415).
        /// </summary>
        internal Action<SocketError> TestHookReceiveCompletionMarked { get; set; }

        /// <summary>
        /// Test hook: the send counterpart of <see cref="TestHookReceiveEnded"/>; runs on the completing
        /// thread when a pending send ends, before the channel marks the send as ended (#384).
        /// </summary>
        internal Action<SocketError> TestHookSendEnded { get; set; }

        /// <summary>
        /// Test hook: runs once an operation set its in-flight flag and before it arms its completion
        /// source (for a send, before every chunk), so a test can dispose the channel inside that window (#384).
        /// </summary>
        internal Action TestHookActivated { get; set; }

        /// <summary>
        /// Test hook: runs on the completing thread once a receive ended with a result, right before the
        /// channel moves the bytes into the caller's memory, so a test can dispose the channel there (#847).
        /// </summary>
        internal Action TestHookBeforeReceiveCopy { get; set; }

        /// <summary>
        /// Test hook: runs on the completing thread once a send chunk ended with a result, before the
        /// channel checks the caller's token, so a test can cancel it there (#1526).
        /// </summary>
        internal Action TestHookSendResult { get; set; }

        /// <summary>True once <see cref="Dispose"/> returned the pooled buffers (test hook, #168).</summary>
        internal bool BuffersReleased => Volatile.Read(ref _buffersReleased) != 0;

        /// <summary>Channels whose Dispose hit the drain bound and leaked their buffers (process-wide).</summary>
        internal static long BuffersLeakedOnDispose => Interlocked.Read(ref s_buffersLeakedOnDispose);

        /// <summary>
        /// The dispose order: true (selector platforms) shuts the socket down and closes it only once
        /// every submitted operation ended (#384); false (Windows) closes it first. Tests set it.
        /// </summary>
        internal static bool ShutdownBeforeClose
        {
            get => Volatile.Read(ref s_shutdownBeforeClose) != 0;
            set => Volatile.Write(ref s_shutdownBeforeClose, value ? 1 : 0);
        }

        /// <summary>Test hook: the bound after which a dispose with an operation still in flight gives up waiting for it.</summary>
        internal void SetDrainTimeoutForTest(int drainTimeoutMs) => Volatile.Write(ref _boundOverrideMs, drainTimeoutMs);

        /// <summary>True once the channel closed its socket and released or gave up its buffers (test hook, #384).</summary>
        internal bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>
        /// Test hook: marks a receive as submitted to the OS without submitting one, i.e. a
        /// completion that never fires (#168). Also shortens the drain bound for the test.
        /// </summary>
        internal void SimulateStuckReceiveForTest(int drainTimeoutMs)
        {
            Volatile.Write(ref _boundOverrideMs, drainTimeoutMs);
            _recvActive = 1;
        }

        // ── Receive ───────────────────────────────────────────────────────────

        /// <summary>The array form of <see cref="ReceiveAsync(Memory{byte}, CancellationToken)"/>.</summary>
        public ValueTask<int> ReceiveAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReceiveAsync(new Memory<byte>(buffer, offset, count), ct);

        /// <summary>
        /// Receives into <paramref name="buffer"/> and returns the number of bytes read, or 0 on
        /// graceful close. Every failure is reported by the returned task, which must be awaited once.
        /// </summary>
        /// <exception cref="InvalidOperationException">A receive is already in flight.</exception>
        public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct)
        {
            var refusal = CancelledOrDisposed(ct);
            if (refusal != null)
                return SaeaCompletionSource.Failed(refusal).AsValueTask();

            // Guard against concurrent same-direction calls: one still at the OS, or one whose result
            // was not awaited yet.
            if (Interlocked.CompareExchange(ref _recvActive, 1, 0) != 0)
                return SaeaCompletionSource.Failed(ConcurrentCall("ReceiveAsync")).AsValueTask();
            if (!_recvSource.TryBegin(ct))
            {
                ClearReceive();
                return SaeaCompletionSource.Failed(ConcurrentCall("ReceiveAsync")).AsValueTask();
            }

            StartReceive(buffer, ct);
            return _recvSource.AsValueTask();
        }

        private void StartReceive(Memory<byte> buffer, CancellationToken ct)
        {
            // This thread holds the source's claim until Arm: a Dispose before it leaves the failure to us.
            bool claimed = true;
            bool isPending;
            try
            {
                TestHookActivated?.Invoke();
                if (ct.CanBeCanceled)
                {
                    TestHookBeforeRegister?.Invoke();
                    // Cancellation disposes the channel: the pending receive fails at once, and the
                    // descriptor stays open until the OS operation ended (#384).
                    _recvSource.RegisterCancellation(this);
                }

                _recvTarget = buffer;
                _recvDirect = _receivesIntoCallerArray && !buffer.IsEmpty &&
                              MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out _);

                claimed = false;
                ArmReceive();

                // Direct: zero bytes, so the operation only waits for readable data (or the end).
                _recvSaea.SetBuffer(_recvBuffer, 0, _recvDirect ? 0 : Math.Min(buffer.Length, _recvBuffer.Length));
                isPending = _socket.ReceiveAsync(_recvSaea);
            }
            catch (Exception ex)
            {
                // Nothing reached the OS.
                if (claimed || _recvSource.TryClaim())
                    EndReceive(0, ex);
                else
                    ClearReceive();
                return;
            }

            // A pending receive now belongs to its completion, which may already have run.
            // A synchronous completion does not raise the Completed event (BCL contract).
            if (!isPending)
            {
                _recvCompleting = 1;
                CompleteReceive(_recvSaea.SocketError, _recvSaea.BytesTransferred);
            }
        }

        private void OnRecvCompleted(object sender, SocketAsyncEventArgs saea)
        {
            TestHookReceiveEnded?.Invoke(saea.SocketError);
            _recvCompleting = 1;
            TestHookReceiveCompletionMarked?.Invoke(saea.SocketError);
            CompleteReceive(saea.SocketError, saea.BytesTransferred);
        }

        /// <summary>
        /// Ends the current receive from its OS result. The bytes move into the caller's memory with
        /// <c>_recvActive</c> still set, so <see cref="Dispose"/> cannot return <c>_recvBuffer</c> to
        /// the pool or close the socket under it (#847).
        /// </summary>
        private void CompleteReceive(SocketError reported, int bytesTransferred)
        {
            if (!_recvSource.TryClaim())
            {
                // Dispose failed the caller while the operation was at the OS: the memory is the caller's again.
                ClearReceive();
                return;
            }

            int count = 0;
            Exception failure = FailureOf(reported, SocketErrorNormalizer.CurrentTable);
            if (failure == null)
            {
                try
                {
                    TestHookBeforeReceiveCopy?.Invoke();
                    // Cancellation wins over a result too (#1526), and moves nothing into the caller's memory.
                    if (!_recvSource.IsCancellationRequested)
                        count = TakeReceived(bytesTransferred, out failure);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            EndReceive(count, failure);
        }

        private int TakeReceived(int bytesTransferred, out Exception failure)
        {
            failure = null;
            if (!_recvDirect)
            {
                new ReadOnlySpan<byte>(_recvBuffer, 0, bytesTransferred).CopyTo(_recvTarget.Span);
                return bytesTransferred;
            }

            // The socket is readable, at its end or failed, and this is its only receive, so this does not
            // block. The array overload: Unity's runtime may serve the Span one through a temporary array.
            MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)_recvTarget, out var segment);
            int count = _socket.Receive(
                segment.Array, segment.Offset, segment.Count, SocketFlags.None, out SocketError error);
            failure = FailureOf(error, SocketErrorNormalizer.CurrentTable);
            return failure == null ? count : 0;
        }

        /// <summary>Hands the outcome to the caller. The calling thread holds the source's claim.</summary>
        private void EndReceive(int count, Exception failure)
        {
            failure = _recvSource.Settle(failure);
            ClearReceive();
            // Last: it runs the caller's continuation, which may start the next receive.
            _recvSource.Publish(count, failure);
        }

        /// <summary>The OS operation is over (or never started): clears the flag and releases a disposed channel.</summary>
        private void ClearReceive()
        {
            _recvTarget = default;
            // Interlocked (a full fence): Dispose sets _disposed and then reads this flag; this
            // thread clears it and then reads _disposed, so one of the two releases.
            Interlocked.Exchange(ref _recvActive, 0);
            ReleaseIfDisposed();
        }

        // ── Send ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Sends all bytes in <paramref name="data"/>, in chunks when the payload exceeds the pinned send
        /// buffer. Every failure is reported by the returned task, which must be awaited once.
        /// </summary>
        /// <exception cref="InvalidOperationException">A send is already in flight.</exception>
        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var refusal = CancelledOrDisposed(ct);
            if (refusal != null)
                return SaeaCompletionSource.Failed(refusal).AsVoidValueTask();
            if (data.IsEmpty)
                return default;

            if (Interlocked.CompareExchange(ref _sendActive, 1, 0) != 0)
                return SaeaCompletionSource.Failed(ConcurrentCall("SendAsync")).AsVoidValueTask();
            if (!_sendSource.TryBegin(ct))
            {
                ClearSend();
                return SaeaCompletionSource.Failed(ConcurrentCall("SendAsync")).AsVoidValueTask();
            }

            _sendRest = data;
            SendChunks(first: true, ct);
            return _sendSource.AsVoidValueTask();
        }

        /// <summary>
        /// Submits chunks of <c>_sendRest</c> until one is pending or the send ended. The calling thread
        /// (the caller's, then each completing one) holds the source's claim and <c>_sendActive</c> is set.
        /// </summary>
        private void SendChunks(bool first, CancellationToken ct)
        {
            while (true)
            {
                bool claimed = true;
                bool isPending;
                try
                {
                    TestHookActivated?.Invoke();
                    if (first && ct.CanBeCanceled)
                    {
                        TestHookBeforeRegister?.Invoke();
                        // One registration for the whole send.
                        _sendSource.RegisterCancellation(this);
                    }

                    first = false;

                    // Before the buffer is touched: a Dispose that already released it is seen here. A later
                    // one sees _sendActive and leaves the buffer alone.
                    ThrowIfDisposed();

                    int toSend = Math.Min(_sendRest.Length, _sendBuffer.Length);
                    _sendRest.Span.Slice(0, toSend).CopyTo(_sendBuffer);
                    _sendSaea.SetBuffer(_sendBuffer, 0, toSend);

                    claimed = false;
                    ArmSend();
                    isPending = _socket.SendAsync(_sendSaea);
                }
                catch (Exception ex)
                {
                    // This chunk did not reach the OS.
                    if (claimed || _sendSource.TryClaim())
                        EndSend(ex);
                    else
                        ClearSend();
                    return;
                }

                // A pending chunk now belongs to its completion, which may already have run.
                if (isPending)
                    return;

                _sendCompleting = 1;
                if (!CompleteChunk(_sendSaea.SocketError, _sendSaea.BytesTransferred))
                    return;
            }
        }

        private void OnSendCompleted(object sender, SocketAsyncEventArgs saea)
        {
            TestHookSendEnded?.Invoke(saea.SocketError);
            _sendCompleting = 1;
            if (CompleteChunk(saea.SocketError, saea.BytesTransferred))
                SendChunks(first: false, default);
        }

        /// <summary>
        /// Accounts one chunk's OS result. True when more is left to send; the calling thread then holds
        /// the source's claim. False when the send ended here or was failed by <see cref="Dispose"/> before.
        /// </summary>
        private bool CompleteChunk(SocketError reported, int bytesTransferred)
        {
            if (!_sendSource.TryClaim())
            {
                // Dispose failed the caller while the chunk was at the OS: the data is the caller's again.
                ClearSend();
                return false;
            }

            var failure = FailureOf(reported, SocketErrorNormalizer.CurrentTable);
            if (failure == null)
            {
                TestHookSendResult?.Invoke();
                _sendRest = _sendRest.Slice(bytesTransferred);
                // Cancellation wins over the last chunk's result too (#1526): EndSend reports it.
                if (!_sendRest.IsEmpty && !_sendSource.IsCancellationRequested)
                    return true;
            }

            EndSend(failure);
            return false;
        }

        /// <summary>Hands the outcome to the caller. The calling thread holds the source's claim.</summary>
        private void EndSend(Exception failure)
        {
            failure = _sendSource.Settle(failure);
            ClearSend();
            // Last: it runs the caller's continuation, which may start the next send.
            _sendSource.Publish(0, failure);
        }

        /// <summary>The send counterpart of <see cref="ClearReceive"/>.</summary>
        private void ClearSend()
        {
            _sendRest = default;
            Interlocked.Exchange(ref _sendActive, 0);
            ReleaseIfDisposed();
        }

        /// <summary>
        /// Gives up the starting thread's claim, so the completion or <see cref="Dispose"/> can end the
        /// receive. Throws when the channel is already disposed: Dispose may have run too early to see the
        /// armed source, so nothing may be submitted (#384).
        /// </summary>
        /// <remarks>
        /// The <c>Interlocked</c> write of the completing mark pairs with Dispose's CAS on
        /// <c>_disposed</c>: either this sees <c>_disposed</c>, or Dispose sees the armed source and fails it.
        /// </remarks>
        private void ArmReceive()
        {
            _recvSource.Arm();
            Interlocked.Exchange(ref _recvCompleting, 0);
            ThrowIfDisposed();
        }

        /// <summary>The send counterpart of <see cref="ArmReceive"/>.</summary>
        private void ArmSend()
        {
            _sendSource.Arm();
            Interlocked.Exchange(ref _sendCompleting, 0);
            ThrowIfDisposed();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(SaeaSocketChannel));
        }

        /// <summary>
        /// The exception for an operation's error read in <paramref name="table"/>, or null on success:
        /// some IL2CPP players report the raw errno (#1290), so an EINTR or ECANCELED still cancels.
        /// </summary>
        internal static Exception FailureOf(SocketError reported, SocketErrorNormalizer.ErrnoTable table)
        {
            var error = SocketErrorNormalizer.Normalize(reported, table);
            switch (error)
            {
                case SocketError.Success:
                    return null;
                case SocketError.OperationAborted:
                case SocketError.Interrupted:
                    return new OperationCanceledException(
                        "Socket I/O was cancelled (socket closed or operation aborted).");
                default:
                    return new SocketException((int)error);
            }
        }

        // ── Disposal ──────────────────────────────────────────────────────────

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            bool shutdownFirst = ShutdownBeforeClose;
            if (shutdownFirst)
            {
                // Selector platforms (Mono/IL2CPP on kqueue/epoll): shut down now, so the peer sees
                // the close and a pending receive ends while the descriptor is still open. The
                // receive reports Interrupted there, not end of stream: the Mono and IL2CPP socket
                // layers turn a 0-byte read after a local SHUT_RD into EINTR (#410). The socket is
                // closed only once every submitted operation ended: IL2CPP's close does not remove
                // a pending job from its selector, and a new socket would get the same number (#384).
                // A receive whose completion already arrived needs no end and still takes its bytes from
                // the socket, which a receive shutdown may discard (Apple): only the send side then.
                bool takesResult = _recvActive != 0 && _recvCompleting != 0;
                try { _socket.Shutdown(takesResult ? SocketShutdown.Send : SocketShutdown.Both); } catch { }
            }
            else
            {
                // Windows (close first): a shutdown does not end a pending receive on Mono or IL2CPP
                // (#405, #843); the close aborts it and leaves no stale selector job (#843).
                try { _socket.Dispose(); } catch { }
            }

            // Callers waiting on an operation get their failure now, not when (or if) the OS posts
            // its completion: IL2CPP did not end about 9% of abandoned reads (#384, #168).
            FailPendingOperations();

            if (TryRelease())
                return;

            int boundMs = Volatile.Read(ref _boundOverrideMs);
            if (boundMs < 0)
                boundMs = shutdownFirst ? (int)SocketHandleHold.HoldTimeout.TotalMilliseconds : DisposeDrainTimeoutMs;
            var bound = new Timer(static state => ((SaeaSocketChannel)state).ReleaseAtBound(), this, boundMs, Timeout.Infinite);
            // Interlocked (a full fence): TryRelease sets _released and then reads _releaseBound, so
            // one of the two disposes the timer.
            Interlocked.Exchange(ref _releaseBound, bound);
            if (Volatile.Read(ref _released) != 0)
                bound.Dispose();
        }

        private void FailPendingOperations()
        {
            // An operation whose completion already arrived ends with its own result. The OS operation of
            // one failed here is still in flight: its completion clears the flag and releases (#384).
            if (_recvActive != 0 && _recvCompleting == 0)
                FailPending(_recvSource);
            if (_sendActive != 0 && _sendCompleting == 0)
                FailPending(_sendSource);
        }

        private static void FailPending(SaeaCompletionSource source)
        {
            if (source.TryClaim())
                source.Publish(0, source.Settle(
                    new OperationCanceledException("Socket I/O was cancelled (channel disposed).")));
        }

        private void ReleaseIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                TryRelease();
        }

        /// <summary>
        /// Closes the socket and returns the buffers once no submitted operation is in flight; false
        /// while one still is. Runs exactly once, on whichever thread sees the last operation end.
        /// </summary>
        private bool TryRelease()
        {
            if (_recvActive != 0 || _sendActive != 0)
                return false;
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return true;

            Volatile.Read(ref _releaseBound)?.Dispose();
            try { _socket.Dispose(); } catch { }

            // Safe to dispose SAEAs and return buffers — all completions have fired.
            _recvSaea.Dispose();
            _sendSaea.Dispose();
            ByteArrayPool.Return(_recvBuffer);
            ByteArrayPool.Return(_sendBuffer);
            Volatile.Write(ref _buffersReleased, 1);
            return true;
        }

        /// <summary>
        /// The fallback for an operation that never ended (#168, Mono #293): close the socket
        /// anyway, accepting the descriptor-reuse risk the hold avoids, and give up the buffers.
        /// </summary>
        private void ReleaseAtBound()
        {
            if (_recvActive == 0 && _sendActive == 0)
            {
                TryRelease();
                return;
            }

            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            Volatile.Read(ref _releaseBound)?.Dispose();
            try { _socket.Dispose(); } catch { }

            // No caller outlives the bound, even one Dispose did not reach.
            FailPendingOperations();

            // The kernel may still write into the buffers, so returning them to the shared pool
            // could corrupt another renter's data: leak them on purpose.
            Interlocked.Increment(ref s_buffersLeakedOnDispose);
            ByteArrayPool.Abandon(_recvBuffer);
            ByteArrayPool.Abandon(_sendBuffer);
            TurboDiagnostics.LogOnce(
                TurboDiagnostics.OnceSaeaDisposeDrainTimeout,
                "[TurboHTTP] A SAEA socket operation did not end after the socket was disposed; the socket was " +
                "closed at the bound and its buffers were not returned to the pool (logged once).");
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>
        /// Why an operation cannot start, or null. Cancellation wins over disposal: an already-cancelled
        /// token surfaces as <see cref="OperationCanceledException"/> even when that cancellation disposed
        /// the socket (#170).
        /// </summary>
        private Exception CancelledOrDisposed(CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return new OperationCanceledException(ct);
            return Volatile.Read(ref _disposed) != 0
                ? new ObjectDisposedException(nameof(SaeaSocketChannel))
                : null;
        }

        private static Exception ConcurrentCall(string method) =>
            new InvalidOperationException($"SaeaSocketChannel does not support concurrent {method} calls.");
    }
}
