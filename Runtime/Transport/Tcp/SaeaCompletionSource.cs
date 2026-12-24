using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// Bridges <see cref="SocketAsyncEventArgs.Completed"/> to a reusable <see cref="ValueTask{T}"/> or
    /// <see cref="ValueTask"/> via the <see cref="IValueTaskSource{T}"/> pattern, and carries the operation's
    /// cancellation. One instance per direction of a <see cref="SaeaSocketChannel"/>, reused across
    /// operations.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One operation:
    /// <list type="number">
    ///   <item><see cref="TryBegin"/>: the starting thread holds the claim, so nothing else can end the
    ///         operation while it is prepared.</item>
    ///   <item><see cref="RegisterCancellation"/>, then <see cref="Arm"/>: from here the OS completion and
    ///         the channel's dispose may both try to end it.</item>
    ///   <item><see cref="TryClaim"/>: exactly one of them wins (#384). The winner may touch the caller's
    ///         memory, because the caller keeps waiting; the loser must not. A send with more to send
    ///         calls <see cref="Arm"/> again instead of ending.</item>
    ///   <item><see cref="Settle"/>, then <see cref="Publish"/>: the winner ends the operation.</item>
    ///   <item>The caller's <c>GetResult</c> frees the source for the next operation.</item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>Thread safety:</b> <see cref="ManualResetValueTaskSourceCore{T}"/> is safe when the completion and
    /// the awaiter run on different threads. The token and its registration are written before
    /// <see cref="Arm"/> and afterwards touched only by the claim's holder and, once published, by the awaiter.
    /// </para>
    /// </remarks>
    internal sealed class SaeaCompletionSource : IValueTaskSource<int>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<int> _core;

        // Interlocked: 0 while armed, 1 while claimed, ended or unused.
        private int _claimed = 1;

        // Interlocked: 1 from TryBegin until the caller took the result.
        private int _inUse;

        private CancellationToken _token;
        private CancellationTokenRegistration _registration;

        /// <summary>A separate source that already ended with <paramref name="failure"/> (cold paths only).</summary>
        internal static SaeaCompletionSource Failed(Exception failure)
        {
            var source = new SaeaCompletionSource();
            source.Publish(0, failure);
            return source;
        }

        /// <summary>
        /// Starts a new operation, claimed by the calling thread; false while the previous one's result was not taken.
        /// </summary>
        internal bool TryBegin(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref _inUse, 1, 0) != 0)
                return false;
            _core.Reset();
            _token = token;
            return true;
        }

        /// <summary>
        /// Makes the operation's token dispose <paramref name="channel"/>. The calling thread holds the
        /// claim; a token that is already cancelled disposes the channel inline.
        /// </summary>
        internal void RegisterCancellation(SaeaSocketChannel channel)
            => _registration = _token.Register(static state => ((SaeaSocketChannel)state).Dispose(), channel);

        /// <summary>True once the operation's token is cancelled. Only for the claim's holder.</summary>
        internal bool IsCancellationRequested => _token.IsCancellationRequested;

        /// <summary>Gives up the claim: from now on <see cref="TryClaim"/> succeeds once.</summary>
        internal void Arm() => Interlocked.Exchange(ref _claimed, 0);

        /// <summary>Claims the armed operation; false when another thread did, or none is armed.</summary>
        internal bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

        /// <summary>
        /// Decides the outcome of the claimed operation and drops its token registration. Cancellation wins:
        /// once the token is cancelled its registration disposes the channel, so the socket call throws
        /// <see cref="ObjectDisposedException"/> or reports an abort (#170), another error lost the race to
        /// it (#415), and so did a result (#1526). All of them become an
        /// <see cref="OperationCanceledException"/> with that token. Returns null for a result.
        /// </summary>
        internal Exception Settle(Exception failure)
        {
            if (_token.IsCancellationRequested &&
                !(failure is OperationCanceledException oce && oce.CancellationToken == _token))
                failure = new OperationCanceledException("Socket I/O was cancelled.", failure, _token);

            // Waits for a callback running on another thread, which only disposes the channel; a dispose
            // running inside the callback itself does not wait.
            _registration.Dispose();
            _registration = default;
            return failure;
        }

        /// <summary>
        /// Ends the claimed operation with <paramref name="failure"/>, or with <paramref name="count"/> when it
        /// is null. Runs the caller's continuation inline, so the caller of this method touches nothing after it.
        /// </summary>
        internal void Publish(int count, Exception failure)
        {
            if (failure != null)
                _core.SetException(failure);
            else
                _core.SetResult(count);
        }

        /// <summary>The current operation as a task with its byte count.</summary>
        internal ValueTask<int> AsValueTask() => new ValueTask<int>(this, _core.Version);

        /// <summary>The current operation as a task without a result.</summary>
        internal ValueTask AsVoidValueTask() => new ValueTask(this, _core.Version);

        private int TakeResult(short token)
        {
            // A stale or early call throws here and leaves the running operation's state alone.
            if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
                return _core.GetResult(token);

            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                // An idle connection must not keep the last request's token alive.
                _token = default;
                Volatile.Write(ref _inUse, 0);
            }
        }

        // ── IValueTaskSource<int> and IValueTaskSource ─────────────────────────

        int IValueTaskSource<int>.GetResult(short token) => TakeResult(token);
        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);
        void IValueTaskSource<int>.OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        void IValueTaskSource.GetResult(short token) => TakeResult(token);
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
