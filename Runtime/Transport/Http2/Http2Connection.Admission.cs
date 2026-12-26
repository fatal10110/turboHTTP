#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Http2
{
    internal partial class Http2Connection
    {
        // Stream admission (RFC 9113 Section 5.1.2): a request reserves a slot under the peer's
        // SETTINGS_MAX_CONCURRENT_STREAMS before it opens a stream. A slot is free when open streams plus
        // reserved slots are below the current limit, which SETTINGS may lower or raise at any time
        // (Section 6.5.2), so this is a counter plus a FIFO waiter list rather than a SemaphoreSlim.
        // _admissionWaiters and _pendingAdmissions are guarded by _streamCreateLock. _admissionWaiterCount
        // mirrors the list length (plus a tentative entry during a reservation) through Interlocked, so a
        // stream removal only takes the lock when someone waits.
        private readonly LinkedList<AdmissionWaiter> _admissionWaiters = new LinkedList<AdmissionWaiter>();
        private int _pendingAdmissions;
        private int _admissionWaiterCount;

        private static readonly Action<object> s_cancelAdmissionWaiter = static state =>
        {
            var node = (LinkedListNode<AdmissionWaiter>)state;
            node.Value.Connection.CancelAdmissionWaiter(node);
        };

        /// <summary>
        /// A queued request. It carries what its cancellation needs, so the callback is static and its state is
        /// the waiter's list node (#1929).
        /// </summary>
        private sealed class AdmissionWaiter : TaskCompletionSource<bool>
        {
            public readonly Http2Connection Connection;
            public readonly CancellationToken Token;

            public AdmissionWaiter(Http2Connection connection, CancellationToken token)
                : base(TaskCreationOptions.RunContinuationsAsynchronously)
            {
                Connection = connection;
                Token = token;
            }
        }

        /// <summary>Requests waiting for a stream slot (connection selection, tests and diagnostics).</summary>
        internal int QueuedAdmissionCount => Volatile.Read(ref _admissionWaiterCount);

        /// <summary>
        /// Streams in <see cref="_activeStreams"/>, without the bucket locks its <c>Count</c> takes (#684). A
        /// stream that is just being removed may still count, so its slot is free a moment later, never early.
        /// The read is a full fence: a drain or a reservation that announced itself first either sees a
        /// concurrent removal here or is seen by it in <see cref="OnActiveStreamRemoved"/>.
        /// </summary>
        internal int OpenStreamCount => Interlocked.CompareExchange(ref _openStreamCount, 0, 0);

        /// <summary>The only insert into <see cref="_activeStreams"/>, under _streamCreateLock.</summary>
        private void AddActiveStreamLocked(int streamId, Http2Stream stream)
        {
            Interlocked.Increment(ref _openStreamCount);
            _activeStreams[streamId] = stream;
        }

        /// <summary>
        /// Removes whatever stream is registered under <paramref name="streamId"/> and uncounts it. True for the
        /// one caller that removed it, which then calls <see cref="OnActiveStreamRemoved"/> or, when it stops the
        /// connection, handles the waiters and the drain itself.
        /// </summary>
        private bool TryTakeActiveStream(int streamId, out Http2Stream stream)
        {
            if (!_activeStreams.TryRemove(streamId, out stream))
                return false;

            UncountActiveStream();
            return true;
        }

        /// <summary>
        /// The only decrement of the count, after a stream left <see cref="_activeStreams"/>. The idle period
        /// starts first, so whoever sees no open stream also sees when the last one ended (#717).
        /// </summary>
        private void UncountActiveStream()
        {
            RecordIdleSince();
            Interlocked.Decrement(ref _openStreamCount);
        }

        /// <summary>
        /// True when a new request would get a stream slot at once: nobody is queued and open streams
        /// plus reserved slots are below the peer's limit. A snapshot: Http2ConnectionManager uses it to
        /// decide whether another connection to the origin is worth opening.
        /// </summary>
        internal bool HasFreeStreamSlot
        {
            get
            {
                lock (_streamCreateLock)
                    return _admissionWaiters.Count == 0 && FreeStreamSlotsLocked() > 0;
            }
        }

        // GOAWAY or HTTP_1_1_REQUIRED received, or stream ids used up: no new streams, the open ones
        // finish, then the connection closes itself (TryCompleteDrain).
        private bool IsDraining => _goawayReceived || _streamIdsExhausted || _http11Required;

        private bool AcceptsNewStreamsCore() =>
            !_goawayReceived && !_streamIdsExhausted && !_http11Required && !_idleTimedOut &&
            !_cts.IsCancellationRequested;

        private UHttpException CreateNotAcceptingException(bool requestBodyUnused)
        {
            string reason;
            if (_idleTimedOut)
                reason = "HTTP/2 connection was closed after its idle timeout";
            else if (_cts.IsCancellationRequested)
                reason = "HTTP/2 connection is closed";
            else if (_goawayReceived)
                reason = $"HTTP/2 connection received GOAWAY (error={(Http2ErrorCode)Volatile.Read(ref _goawayErrorCode)})";
            else if (_http11Required)
                reason = "HTTP/2 peer requires HTTP/1.1";
            else
                reason = "HTTP/2 stream ID space exhausted";

            return new Http2RetryableRequestException(
                new UHttpError(UHttpErrorType.NetworkError, reason + "; the request was not sent"),
                requestNotProcessed: true,
                http11Required: _http11Required,
                requestBodyUnused: requestBodyUnused);
        }

        /// <summary>
        /// The peer requires HTTP/1.1 (RFC 9113 Section 7, #707): the origin is remembered first, then this
        /// connection takes no more requests; its open streams finish (<see cref="TryCompleteDrain"/>).
        /// </summary>
        private void MarkHttp11RequiredLocked()
        {
            Http11RequiredCallback?.Invoke();
            _http11Required = true;
        }

        /// <summary>
        /// Takes a stream the peer reset with HTTP_1_1_REQUIRED out of the active map and marks the connection
        /// in one step under _streamCreateLock, so the freed slot never admits a request (#1887): waiters are
        /// refused as not sent, and so is an admitted request that has no stream yet (DispatchAsync checks
        /// under the same lock). False, with nothing marked, when another path removed the stream first. The
        /// caller fails the stream, then calls <see cref="TryCompleteDrain"/>; <see cref="OnActiveStreamRemoved"/>
        /// is not used because it would start the close before that.
        /// </summary>
        internal bool TryRemoveHttp11RequiredStream(int streamId, out Http2Stream stream)
        {
            lock (_streamCreateLock)
            {
                if (!TryTakeActiveStream(streamId, out stream))
                    return false;

                MarkHttp11RequiredLocked();
                PumpAdmissionWaitersLocked();
                return true;
            }
        }

        private static UHttpException CreateLimitLoweredException()
        {
            return new Http2RetryableRequestException(
                new UHttpError(
                    UHttpErrorType.NetworkError,
                    "HTTP/2 peer lowered SETTINGS_MAX_CONCURRENT_STREAMS before the stream opened; the request was not sent"),
                requestNotProcessed: true);
        }

        // Open streams allowed before the server's SETTINGS arrived. The protocol sets no limit then (RFC 9113
        // Section 6.5.2), but a server may treat streams above the one it is about to announce as errors
        // (Section 5.1.2). 100 is the smallest limit Section 6.5.2 recommends, so a burst rarely exceeds it.
        internal const int MaxConcurrentStreamsBeforeServerSettings = 100;

        private int PeerMaxConcurrentStreamsLocked =>
            _serverSettingsApplied ? _remoteSettings.MaxConcurrentStreams : MaxConcurrentStreamsBeforeServerSettings;

        private int FreeStreamSlotsLocked()
        {
            long free = (long)PeerMaxConcurrentStreamsLocked - OpenStreamCount - _pendingAdmissions;
            return free <= 0 ? 0 : free >= int.MaxValue ? int.MaxValue : (int)free;
        }

        /// <summary>
        /// Reserves a stream slot, waiting in FIFO order while the peer's limit is reached. The caller
        /// owns the reservation and either registers a stream under _streamCreateLock (consuming it) or
        /// calls <see cref="ReleaseReservedStreamSlot"/>. Throws a not-processed
        /// <see cref="Http2RetryableRequestException"/> when the connection stops accepting streams.
        /// </summary>
        private ValueTask AcquireStreamSlotAsync(CancellationToken ct)
        {
            LinkedListNode<AdmissionWaiter> node;
            lock (_streamCreateLock)
            {
                if (!AcceptsNewStreamsCore())
                    throw CreateNotAcceptingException(requestBodyUnused: true);

                // Count first, then read the open-stream count: a concurrent removal either is seen by
                // FreeStreamSlotsLocked or sees the count in OnActiveStreamRemoved (no lost wakeup).
                Interlocked.Increment(ref _admissionWaiterCount);
                if (_admissionWaiters.Count == 0 && FreeStreamSlotsLocked() > 0)
                {
                    Interlocked.Decrement(ref _admissionWaiterCount);
                    _pendingAdmissions++;
                    return default;
                }

                if (ct.IsCancellationRequested)
                {
                    Interlocked.Decrement(ref _admissionWaiterCount);
                    ct.ThrowIfCancellationRequested();
                }

                node = _admissionWaiters.AddLast(new AdmissionWaiter(this, ct));
            }

            return new ValueTask(WaitForStreamSlotAsync(node));
        }

        private async Task WaitForStreamSlotAsync(LinkedListNode<AdmissionWaiter> node)
        {
            bool admitted;
            using (node.Value.Token.Register(s_cancelAdmissionWaiter, node, useSynchronizationContext: false))
            {
                // Completed by PumpAdmissionWaitersLocked (true: slot reserved for us; false: refused)
                // or cancelled by CancelAdmissionWaiter, exactly one of them.
                admitted = await node.Value.Task.ConfigureAwait(false);
            }

            if (!admitted)
                throw CreateNotAcceptingException(requestBodyUnused: true);
        }

        private void CancelAdmissionWaiter(LinkedListNode<AdmissionWaiter> node)
        {
            lock (_streamCreateLock)
            {
                if (node.List == null)
                    return; // already admitted or refused

                _admissionWaiters.Remove(node);
                Interlocked.Decrement(ref _admissionWaiterCount);
            }

            node.Value.TrySetCanceled(node.Value.Token);
        }

        /// <summary>
        /// Admits waiters while slots are free, or refuses all of them once the connection stops accepting
        /// streams (GOAWAY, failure, dispose). Continuations run asynchronously, never under the lock.
        /// </summary>
        private void PumpAdmissionWaitersLocked()
        {
            if (_admissionWaiters.First == null)
                return;

            bool accepting = AcceptsNewStreamsCore();
            int free = accepting ? FreeStreamSlotsLocked() : 0;
            while (_admissionWaiters.First != null && (!accepting || free > 0))
            {
                var node = _admissionWaiters.First;
                _admissionWaiters.RemoveFirst();
                Interlocked.Decrement(ref _admissionWaiterCount);
                if (accepting)
                {
                    _pendingAdmissions++;
                    free--;
                }

                node.Value.TrySetResult(accepting);
            }
        }

        private void ReleaseReservedStreamSlot()
        {
            lock (_streamCreateLock)
            {
                _pendingAdmissions--;
                PumpAdmissionWaitersLocked();
            }

            TryCompleteDrain(inline: false);
        }

        /// <summary>
        /// Called by every path that removed a stream from <see cref="_activeStreams"/>, except those that stop
        /// the connection and refuse its waiters themselves (GOAWAY, HTTP_1_1_REQUIRED, failure): frees its
        /// slot for a waiter and closes a draining connection once nothing is left on it.
        /// </summary>
        private void OnActiveStreamRemoved()
        {
            if (Interlocked.CompareExchange(ref _admissionWaiterCount, 0, 0) != 0)
            {
                lock (_streamCreateLock)
                    PumpAdmissionWaitersLocked();
            }

            if (IsDraining)
                TryCompleteDrain(inline: false);
        }

        /// <summary>
        /// RFC 9113 Section 6.8: after GOAWAY (or once stream ids are used up) the connection closes once
        /// the streams the peer may still process are done. Inline only from the read loop; other callers may sit inside a stream's
        /// own cleanup, so the close runs on the thread pool there.
        /// </summary>
        private void TryCompleteDrain(bool inline)
        {
            if (!IsDraining ||
                OpenStreamCount != 0 ||
                Volatile.Read(ref _pendingAdmissions) != 0 ||
                Interlocked.CompareExchange(ref _drainCloseStarted, 1, 0) != 0)
            {
                return;
            }

            if (inline)
                Dispose();
            else
                _ = Task.Run(Dispose); // Dispose never throws; the connection owns its own close
        }
    }
}
