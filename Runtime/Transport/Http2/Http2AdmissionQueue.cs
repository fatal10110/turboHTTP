#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Stream admission (RFC 9113 Section 5.1.2): a request reserves a slot under the peer's
    /// SETTINGS_MAX_CONCURRENT_STREAMS before it opens a stream. A slot is free when open streams plus reserved
    /// slots are below the current limit, which SETTINGS may lower or raise at any time (Section 6.5.2), so this
    /// is a counter plus a FIFO waiter list rather than a SemaphoreSlim.
    /// It has no lock of its own: it works under the connection's <c>_streamCreateLock</c>, which also orders
    /// GOAWAY, drain, idle close and SETTINGS with stream creation. The caller of a method that ends in Locked
    /// holds that lock and passes the state it guards: the limit, and whether the connection takes new streams.
    /// The owner of every field is stated at the field.
    /// </summary>
    internal sealed class Http2AdmissionQueue
    {
        /// <summary>What the queue needs from its connection.</summary>
        internal interface IHost
        {
            /// <summary>
            /// The open streams, never fewer than there are. The read is a full fence, which
            /// <see cref="ReserveOrEnqueueLocked"/> relies on.
            /// </summary>
            int OpenStreamCount { get; }
        }

        private static readonly Action<object> s_cancelWaiter = static state =>
        {
            var node = (LinkedListNode<Waiter>)state;
            node.Value.Queue.CancelWaiter(node);
        };

        /// <summary>
        /// A queued request. Its task gives true once a slot is reserved for it and false when it is refused. It
        /// carries what its cancellation needs, so the callback is static and its state is the waiter's list node
        /// (#1929).
        /// </summary>
        internal sealed class Waiter : TaskCompletionSource<bool>
        {
            internal readonly Http2AdmissionQueue Queue;
            internal readonly CancellationToken Token;

            internal Waiter(Http2AdmissionQueue queue, CancellationToken token)
                : base(TaskCreationOptions.RunContinuationsAsynchronously)
            {
                Queue = queue;
                Token = token;
            }
        }

        // Set once in the constructor. _streamCreateLock is the connection's own lock object.
        private readonly object _streamCreateLock;
        private readonly IHost _host;

        // Guarded by _streamCreateLock.
        private readonly LinkedList<Waiter> _waiters = new LinkedList<Waiter>();

        // Reserved slots without a stream yet. Written under _streamCreateLock; ReservedCount reads it without.
        private int _reservedCount;

        // Mirrors the list length, plus a tentative entry during a reservation, so a stream removal only takes the
        // lock when someone waits. Written by Interlocked, under _streamCreateLock; read without it.
        private int _waiterCount;

        internal Http2AdmissionQueue(object streamCreateLock, IHost host)
        {
            _streamCreateLock = streamCreateLock ?? throw new ArgumentNullException(nameof(streamCreateLock));
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// <summary>Requests waiting for a slot.</summary>
        internal int QueuedCount => Volatile.Read(ref _waiterCount);

        /// <summary>Slots reserved for requests that have not opened their stream yet.</summary>
        internal int ReservedCount => Volatile.Read(ref _reservedCount);

        /// <summary>
        /// Whether a request waits, for the caller that just lowered the open-stream count. The read is a full
        /// fence: either it sees a request that is being queued, or that request sees the lowered count.
        /// </summary>
        internal bool HasWaiters => Interlocked.CompareExchange(ref _waiterCount, 0, 0) != 0;

        /// <summary>True while a request holds a reserved slot or waits for one.</summary>
        internal bool HasRequestsLocked => _reservedCount != 0 || _waiters.Count != 0;

        /// <summary>True when a new request would get a slot at once.</summary>
        internal bool HasFreeSlotLocked(int maxConcurrentStreams) =>
            _waiters.Count == 0 && FreeSlotsLocked(maxConcurrentStreams) > 0;

        private int FreeSlotsLocked(int maxConcurrentStreams)
        {
            long free = (long)maxConcurrentStreams - _host.OpenStreamCount - _reservedCount;
            return free <= 0 ? 0 : free >= int.MaxValue ? int.MaxValue : (int)free;
        }

        /// <summary>
        /// Reserves a slot and returns null, or queues the request behind those already waiting. The caller awaits
        /// the returned waiter outside the lock, under <see cref="RegisterCancellation"/>. A reservation ends with
        /// <see cref="EndReservationLocked"/>.
        /// </summary>
        internal LinkedListNode<Waiter> ReserveOrEnqueueLocked(int maxConcurrentStreams, CancellationToken ct)
        {
            // Count first, then read the open-stream count: a concurrent removal either is seen by
            // FreeSlotsLocked or sees the count in HasWaiters (no lost wakeup).
            Interlocked.Increment(ref _waiterCount);
            if (HasFreeSlotLocked(maxConcurrentStreams))
            {
                Interlocked.Decrement(ref _waiterCount);
                _reservedCount++;
                return null;
            }

            if (ct.IsCancellationRequested)
            {
                Interlocked.Decrement(ref _waiterCount);
                ct.ThrowIfCancellationRequested();
            }

            return _waiters.AddLast(new Waiter(this, ct));
        }

        /// <summary>Cancels the queued request with its token until the registration is disposed.</summary>
        internal static CancellationTokenRegistration RegisterCancellation(LinkedListNode<Waiter> node) =>
            node.Value.Token.Register(s_cancelWaiter, node, useSynchronizationContext: false);

        private void CancelWaiter(LinkedListNode<Waiter> node)
        {
            lock (_streamCreateLock)
            {
                if (node.List == null)
                    return; // already admitted or refused

                _waiters.Remove(node);
                Interlocked.Decrement(ref _waiterCount);
            }

            node.Value.TrySetCanceled(node.Value.Token);
        }

        /// <summary>
        /// Ends one reservation: its stream was opened, or the request gave the slot back. In the second case the
        /// caller pumps.
        /// </summary>
        internal void EndReservationLocked() => _reservedCount--;

        /// <summary>
        /// Admits waiters in FIFO order while slots are free, or refuses all of them once the connection stopped
        /// <paramref name="accepting"/> streams. Continuations run asynchronously, never under the lock.
        /// </summary>
        internal void PumpLocked(bool accepting, int maxConcurrentStreams)
        {
            if (_waiters.First == null)
                return;

            int free = accepting ? FreeSlotsLocked(maxConcurrentStreams) : 0;
            while (_waiters.First != null && (!accepting || free > 0))
            {
                var node = _waiters.First;
                _waiters.RemoveFirst();
                Interlocked.Decrement(ref _waiterCount);
                if (accepting)
                {
                    _reservedCount++;
                    free--;
                }

                node.Value.TrySetResult(accepting);
            }
        }
    }
}
