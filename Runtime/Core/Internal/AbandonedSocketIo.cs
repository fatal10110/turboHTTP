#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Process-wide record of socket operations (reads, handshakes, connects) that were abandoned on
    /// cancellation while still pending, and the gate that keeps a new socket from being created
    /// before they ended (#369).
    /// <para>
    /// IL2CPP's socket close does not remove a pending receive from the runtime's I/O selector,
    /// whose state is keyed by the descriptor number (libil2cpp <c>Socket::Close_icall</c> never
    /// calls <c>threadpool_ms_io_remove_socket</c>). A new socket that reuses the number before the
    /// selector dispatched the stale job appends its own job behind it; the selector dispatches only
    /// the first job per event and, on an error event (Darwin reports <c>POLLHUP</c> with the peer's
    /// FIN), drops the rest, so the new socket's receive is lost and waits for its timeout. An
    /// abandoned operation ends only once the selector dispatched its job, so a socket created after
    /// every abandoned operation ended can never sit behind a stale job. The races of #293/#345/#346
    /// return before that, which is why the creation of the next socket waits here.
    /// </para>
    /// <para>
    /// This gate is not what keeps a descriptor safe. IL2CPP does not always end the read soon
    /// after its socket closed: on the iOS simulator it outlived the 1 s bound in 53 of 600 abandons
    /// and ended only once a new socket on the same number received data (#384). The socket stream
    /// therefore keeps the handle until the read ended (Transport's <c>HoldingNetworkStream</c>), so
    /// the number cannot be reused under the stale job; the gate only spares the next socket the
    /// work of racing a read that is about to end.
    /// </para>
    /// <para>
    /// Every entry is bounded, by <see cref="SettleTimeout"/> in production: an operation that has not ended by then
    /// stops counting and the next socket is created anyway. <see cref="ExpiredCount"/> and
    /// <see cref="SettledCount"/> tell the two outcomes apart. The state is an O(1) counter; nothing
    /// here runs unless an operation was abandoned, so the connect fast path is one volatile read.
    /// </para>
    /// </summary>
    internal static class AbandonedSocketIo
    {
        private static readonly object s_settledLock = new object();
        private static readonly Action<Task, object> s_endOnCompletion = static (_, state) => ((Entry)state).End();
        private static readonly TimerCallback s_expire = static state => ((Entry)state).Expire();

        // Interlocked: abandoned operations that neither ended nor expired.
        private static int s_pending;

        // Interlocked: entries released by their operation's end, and by the settle bound.
        private static long s_settledCount;
        private static long s_expiredCount;

        // Guarded by s_settledLock: completed (and cleared) when s_pending drops to zero.
        private static TaskCompletionSource<bool> s_settled;

        /// <summary>
        /// How long one abandoned operation may hold back the creation of new sockets. The operation
        /// usually ends soon after its socket was shut down, but not always: IL2CPP has been seen to
        /// end it only after this bound (#384), and Mono may never end it (#293). An entry that
        /// reaches the bound stops counting (<see cref="ExpiredCount"/>); the descriptor itself stays
        /// held by the socket stream until the operation ended. Never changes (#1957): a test hands its own
        /// bound to the entry (<see cref="Begin"/>, <see cref="Track"/>, <see cref="SettleTimeoutOf"/>) and
        /// to the wait (<see cref="WaitForSettledAsync"/>).
        /// </summary>
        internal static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The bound of an operation abandoned on <paramref name="resource"/>: the one it carries
        /// (<see cref="IAbandonedIoSettleTimeout"/>, tests only), else <see cref="SettleTimeout"/>. Called only
        /// once an operation is abandoned.
        /// </summary>
        internal static TimeSpan SettleTimeoutOf(object resource) =>
            (resource as IAbandonedIoSettleTimeout)?.SettleTimeout ?? SettleTimeout;

        /// <summary>Abandoned operations that have neither ended nor expired.</summary>
        internal static int PendingCount => Volatile.Read(ref s_pending);

        /// <summary>Abandoned operations released because they ended (process lifetime). Tests read it.</summary>
        internal static long SettledCount => Interlocked.Read(ref s_settledCount);

        /// <summary>
        /// Abandoned operations released by their settle bound before they ended (process
        /// lifetime): each one let a socket be created while the operation was still pending. Tests read it.
        /// </summary>
        internal static long ExpiredCount => Interlocked.Read(ref s_expiredCount);

        /// <summary>True while a socket creation waits in <see cref="WaitForSettledAsync"/>. Tests read it.</summary>
        internal static bool HasWaiters
        {
            get
            {
                lock (s_settledLock)
                    return s_settled != null;
            }
        }

        /// <summary>
        /// Records <paramref name="operation"/>, abandoned while pending, until it ends or
        /// <paramref name="settleTimeout"/> (null: <see cref="SettleTimeout"/>) expires. A completed operation
        /// is not recorded.
        /// </summary>
        internal static void Track(Task operation, TimeSpan? settleTimeout = null)
        {
            if (operation == null || operation.IsCompleted)
                return;

            var entry = Begin(settleTimeout);
            _ = operation.ContinueWith(
                s_endOnCompletion,
                entry,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Records one abandoned operation that has no <see cref="Task"/> (the HTTP/1.1 body read,
        /// #345). The owner calls <see cref="Entry.End"/> once the operation ended; the entry expires
        /// on its own after <paramref name="settleTimeout"/> (null: <see cref="SettleTimeout"/>).
        /// </summary>
        internal static Entry Begin(TimeSpan? settleTimeout = null)
        {
            var entry = new Entry();
            Interlocked.Increment(ref s_pending);

            var bound = settleTimeout ?? SettleTimeout;
            if (bound <= TimeSpan.Zero && bound != Timeout.InfiniteTimeSpan)
                entry.Expire();
            else if (bound != Timeout.InfiniteTimeSpan)
                entry.ArmExpiry(bound);

            return entry;
        }

        /// <summary>
        /// Completes once no abandoned operation is pending, at most <paramref name="settleTimeout"/>
        /// (null: <see cref="SettleTimeout"/>) after the call, whatever the bounds of the pending entries.
        /// Called right before a socket is created. Allocation-free and
        /// synchronous when nothing was abandoned.
        /// </summary>
        /// <exception cref="OperationCanceledException"><paramref name="ct"/> fired first.</exception>
        internal static Task WaitForSettledAsync(CancellationToken ct, TimeSpan? settleTimeout = null)
        {
            if (Volatile.Read(ref s_pending) == 0)
                return Task.CompletedTask;

            return WaitForSettledSlowAsync(settleTimeout ?? SettleTimeout, ct);
        }

        private static async Task WaitForSettledSlowAsync(TimeSpan bound, CancellationToken ct)
        {
            if (bound <= TimeSpan.Zero && bound != Timeout.InfiniteTimeSpan)
                return;

            Task settled;
            lock (s_settledLock)
            {
                if (Volatile.Read(ref s_pending) == 0)
                    return;

                s_settled ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                settled = s_settled.Task;
            }

            // The delay's own source releases its timer as soon as the operations settled.
            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var delay = Task.Delay(bound, delayCts.Token);
                await Task.WhenAny(settled, delay).ConfigureAwait(false);
                delayCts.Cancel();
            }

            ct.ThrowIfCancellationRequested();
        }

        private static void Release()
        {
            if (Interlocked.Decrement(ref s_pending) != 0)
                return;

            TaskCompletionSource<bool> settled;
            lock (s_settledLock)
            {
                // Another operation may have been abandoned since: its waiters keep waiting.
                if (Volatile.Read(ref s_pending) != 0)
                    return;

                settled = s_settled;
                s_settled = null;
            }

            settled?.TrySetResult(true);
        }

        /// <summary>One abandoned operation. <see cref="End"/> is idempotent and thread-safe.</summary>
        internal sealed class Entry
        {
            /// <summary>An entry that already ended: a marker for owners that race the end against the start.</summary>
            internal static readonly Entry Ended = new Entry { _ended = 1 };

            // Interlocked: 0 while counted, 1 once released (by the operation's end or the expiry).
            private int _ended;

            // Written once by ArmExpiry; disposed by whichever of End/ArmExpiry runs last.
            private Timer _expiry;

            internal void ArmExpiry(TimeSpan bound)
            {
                var timer = new Timer(s_expire, this, bound, Timeout.InfiniteTimeSpan);
                Volatile.Write(ref _expiry, timer);
                if (Volatile.Read(ref _ended) != 0)
                    timer.Dispose();
            }

            /// <summary>The operation ended: it no longer holds back new sockets (<see cref="SettledCount"/>).</summary>
            internal void End() => Finish(expired: false);

            /// <summary>The settle bound expired first (<see cref="ExpiredCount"/>).</summary>
            internal void Expire() => Finish(expired: true);

            private void Finish(bool expired)
            {
                if (Interlocked.Exchange(ref _ended, 1) != 0)
                    return;

                Volatile.Read(ref _expiry)?.Dispose();
                Interlocked.Increment(ref expired ? ref s_expiredCount : ref s_settledCount);
                Release();
            }
        }
    }
}
