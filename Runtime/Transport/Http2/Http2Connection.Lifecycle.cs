using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    internal partial class Http2Connection
    {
        // --- Helpers and lifecycle ---

        private int AllocateNextStreamId()
        {
            while (true)
            {
                int current = Volatile.Read(ref _nextStreamId);

                // Keep one increment of headroom so _nextStreamId never wraps into negatives.
                if (current <= 0 || current >= int.MaxValue - 1)
                {
                    // Not sent: the request may be replayed on a fresh connection (RFC 9113 Section 5.1.1).
                    _streamIdsExhausted = true;
                    throw CreateNotAcceptingException(requestBodyUnused: false);
                }

                int next = current + 2;
                if (Interlocked.CompareExchange(ref _nextStreamId, next, current) == current)
                    return current;
            }
        }

        /// <summary>
        /// The read loop's GOAWAY before it fails the connection on a connection error (RFC 9113
        /// Section 5.4.1, a SHOULD). Written only when <see cref="_writeLock"/> is free at once: the read
        /// loop never waits for a writer (#686), whose write may be held by TCP back-pressure, so the
        /// connection fails now and the GOAWAY is skipped when a write is in progress. Queued control
        /// frames are not written after it.
        /// </summary>
        private async Task SendGoAwayAsync(Http2ErrorCode errorCode)
        {
            if (!_writeLock.Wait(0))
                return;

            try
            {
                await WriteControlFrameLockedAsync(CreateGoAwayFrame(errorCode)).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private Task SendRstStreamAsync(int streamId, Http2ErrorCode errorCode) =>
            SendControlFrameAsync(CreateRstStreamFrame(streamId, errorCode));

        /// <summary>
        /// Writes one connection-owned control frame through <see cref="WriteControlFrameLockedAsync"/>.
        /// The lock wait and the write both use the connection token only, never a caller's token: a
        /// control frame is connection bookkeeping and must not be dropped because a request was cancelled.
        /// The frame is silently not written when the connection is shutting down; other write failures fail
        /// the connection and propagate.
        /// </summary>
        private async Task SendControlFrameAsync(QueuedControlFrame frame)
        {
            try
            {
                // _cts.Token is read inside the try: it throws ObjectDisposedException once the
                // connection resources are released.
                await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    await WriteControlFrameLockedAsync(frame).ConfigureAwait(false);
                }
                finally
                {
                    await ReleaseWriteLockAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                // Connection is shutting down.
            }
            catch (ObjectDisposedException)
            {
                // Connection is shutting down.
            }
        }

        /// <summary>
        /// Removes <paramref name="stream"/> only while it is still the entry for
        /// <paramref name="streamId"/>. Returns true for the one caller that removed it: that caller owns
        /// ending the stream on the wire (RST_STREAM), so a stream is never reset twice.
        /// </summary>
        internal bool RemoveActiveStream(int streamId, Http2Stream stream)
        {
            if (!_activeStreams.Remove(streamId, stream))
                return false;

            UncountActiveStream();
            OnActiveStreamRemoved();
            Volatile.Read(ref TestHookAfterActiveStreamRemoved)?.Invoke(streamId);
            return true;
        }

        /// <summary>
        /// Test seam (#1308): runs on the removing thread right after <see cref="RemoveActiveStream"/>
        /// removed a stream, so a test can hold that path while the read loop handles a racing frame.
        /// Always null outside tests.
        /// </summary>
        internal Action<int> TestHookAfterActiveStreamRemoved;

        /// <summary>
        /// Takes a stream out of the active map for an off-loop reset (#1308). The stream is recorded as
        /// recently reset BEFORE it leaves the map, so a DATA frame the read loop handles in between finds
        /// it in one of the two and is ignored instead of answered with RST_STREAM(STREAM_CLOSED) (RFC 9113
        /// Sections 5.1, 6.4): the peer gets only this path's RST_STREAM. Only a stream that is still the
        /// active entry is tracked. Returns true for the one caller that removed it, which owns the reset.
        /// </summary>
        private bool TrackAndRemoveActiveStreamForReset(int streamId, Http2Stream stream)
        {
            if (!_activeStreams.Contains(streamId, stream))
                return false;

            TrackRecentlyResetStream(streamId);
            return RemoveActiveStream(streamId, stream);
        }

        /// <summary>
        /// Removes whatever stream is registered under <paramref name="streamId"/> and frees its slot. The caller
        /// that got true passes the lease to <see cref="FailTakenStream"/>.
        /// </summary>
        private bool TryRemoveActiveStream(int streamId, out Http2StreamLease lease)
        {
            if (!TryTakeActiveStream(streamId, out lease))
                return false;

            OnActiveStreamRemoved();
            return true;
        }

        /// <summary>
        /// Called after a frame carrying the request's END_STREAM was written. The stream leaves the
        /// active map once the response side is closed as well (RFC 9113 Section 5.1).
        /// </summary>
        private void OnRequestEndStreamSent(Http2Stream stream)
        {
            if (stream.MarkLocalClosed())
                RemoveActiveStream(stream.StreamId, stream);
        }

        /// <summary>
        /// Ends a stream whose request body will not be completed with RST_STREAM, unless another path
        /// (peer reset, request cancellation, body-source abort, a stream error) already removed and
        /// reset it. RST_STREAM is only sent after HEADERS, never on an idle stream (RFC 9113 Section 6.4).
        /// </summary>
        private async Task ResetStreamIfActiveAsync(int streamId, Http2Stream stream, Http2ErrorCode errorCode)
        {
            if (!TrackAndRemoveActiveStreamForReset(streamId, stream))
                return;

            await SendRstStreamAsync(streamId, errorCode).ConfigureAwait(false);
        }

        /// <summary>
        /// Fails a stream the caller took out of the active map and releases its lease. Nothing to fail when the
        /// exchange was already on its way back to the pool (an empty lease).
        /// </summary>
        private static void FailTakenStream(Http2StreamLease lease, Exception error)
        {
            using (lease)
                lease.Stream?.Fail(error);
        }

        /// <summary>
        /// Records <see cref="Http2Stream.PeerRefusal"/> under a lease. Call before the stream leaves the
        /// active map; <see cref="FailTakenStream"/> follows once it left.
        /// </summary>
        private void RecordPeerRefusal(int streamId, Http2RetryableRequestException refusal)
        {
            if (!_activeStreams.TryLease(streamId, out var lease))
                return;

            using (lease)
                lease.Stream.PeerRefusal = refusal;
        }

        internal void HandleRequestCancellation(Http2Stream stream, CancellationToken cancellationToken)
        {
            if (stream == null)
                return;

            int streamId = stream.StreamId;

            // Claim the stream before faulting it (#318). Faulting first resumed DispatchAsync on another
            // thread, and its cleanup could remove the still-open stream before this check, so neither
            // path sent RST_STREAM(CANCEL) and the peer kept the stream open (RFC 9113 Sections 5.1, 8.1).
            bool claimed = TrackAndRemoveActiveStreamForReset(streamId, stream);

            // Always fault the captured stream so DispatchAsync can finish even if
            // active-stream bookkeeping already raced with completion/cleanup.
            stream.Cancel(cancellationToken);

            if (claimed)
                _ = SendCancelRstAfterRequestCancellationAsync(streamId);
        }

        private async Task SendCancelRstAfterRequestCancellationAsync(int streamId)
        {
            try
            {
                await SendRstStreamAsync(streamId, Http2ErrorCode.Cancel).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailAllStreams(ex);
            }
        }

        /// <summary>
        /// True when no more response frames are expected for the stream: it is no longer active, or
        /// the peer's END_STREAM was received while the request body is still being sent.
        /// </summary>
        internal bool IsStreamClosedForReceive(int streamId)
        {
            if (!_activeStreams.TryLease(streamId, out var lease))
                return true;

            using (lease)
                return lease.Stream.IsRemoteClosed;
        }

        internal void TrackRecentlyResetStream(int streamId)
        {
            long nowTick = _timerClock();
            RecordRecentlyResetStream(streamId, nowTick);
            StartMaintenance(); // after the entry: maintenance runs until it is pruned

            if (RecentlyResetStreamCount > RecentlyResetStreamHardLimit)
                TrimRecentlyResetStreams(nowTick, enforceHardLimit: true);
        }

        /// <summary>
        /// Entries in <see cref="_recentlyResetStreams"/>, without the bucket locks its <c>Count</c> takes
        /// (#1932). An entry just being added may not count yet: the caller that added it checks the hard limit
        /// after counting it, so no excess goes unnoticed.
        /// </summary>
        internal int RecentlyResetStreamCount => Volatile.Read(ref _recentlyResetStreamCount);

        /// <summary>
        /// The only insert into <see cref="_recentlyResetStreams"/>. An id recorded again gets the new time and is
        /// not counted again. The indexer would not tell an update from an insert, which it becomes when a trim
        /// removes the entry in between; here the update fails then, and the id is added and counted anew.
        /// </summary>
        private void RecordRecentlyResetStream(int streamId, long nowTick)
        {
            while (!_recentlyResetStreams.TryAdd(streamId, nowTick))
            {
                if (_recentlyResetStreams.TryGetValue(streamId, out long recordedTick) &&
                    _recentlyResetStreams.TryUpdate(streamId, nowTick, recordedTick))
                {
                    return;
                }
            }

            Interlocked.Increment(ref _recentlyResetStreamCount);
        }

        /// <summary>
        /// The only removal from <see cref="_recentlyResetStreams"/>. False when the entry is gone or was recorded
        /// again since the caller read it: the newer entry stays.
        /// </summary>
        internal bool RemoveRecentlyResetStream(KeyValuePair<int, long> entry)
        {
            if (!((ICollection<KeyValuePair<int, long>>)_recentlyResetStreams).Remove(entry))
                return false;

            Interlocked.Decrement(ref _recentlyResetStreamCount);
            return true;
        }

        internal bool IsRecentlyResetStream(int streamId)
        {
            return _recentlyResetStreams.ContainsKey(streamId);
        }

        internal void OnResponseBytesBuffered(int flowControlledBytes)
        {
            if (flowControlledBytes <= 0)
                return;

            // Connection-level buffering follows HTTP/2 flow-controlled bytes, not payload bytes.
            _receiveWindow.OnBuffered(flowControlledBytes);
        }

        internal void OnResponseBytesConsumed(int flowControlledBytes)
        {
            if (flowControlledBytes <= 0)
                return;

            _receiveWindow.OnFreed(flowControlledBytes);
            ScheduleConnectionWindowUpdate();
        }

        internal void OnResponseBytesReleased(int flowControlledBytes)
        {
            if (flowControlledBytes <= 0)
                return;

            _receiveWindow.OnFreed(flowControlledBytes);
            ScheduleConnectionWindowUpdate();
        }

        /// <summary>
        /// Returns the stream window of consumed DATA (RFC 9113 Section 6.9): called by body readers for each
        /// finished chunk and by the read loop for padding-only frames. The credit is batched and a
        /// WINDOW_UPDATE queued once it reaches <see cref="_streamWindowUpdateThreshold"/> (#725). Never waits
        /// for <see cref="_writeLock"/>, and takes no reader token: the bytes are consumed, so a cancelled read
        /// must not lose their credit (Section 6.9.1).
        /// <paramref name="streamId"/> is the id the body source captured when it was created: the stream is
        /// touched only under a lease for that id (#688), so a reader that resumes after the body source
        /// was aborted and the stream went back to the pool (or was re-rented for another request) never
        /// credits that stream or sends a WINDOW_UPDATE for it.
        /// </summary>
        internal void OnStreamBytesConsumed(Http2Stream stream, int streamId, int flowControlledLength)
        {
            if (stream == null || flowControlledLength <= 0 ||
                !Http2StreamLease.TryAcquire(stream, streamId, this, out var lease))
            {
                return;
            }

            try
            {
                // A cheap early exit only: the stream can still be reset before the frame is written, so the
                // writer checks again under the write lock (TryTakeStreamCredit, #1565, #1572).
                if (stream.IsRemoteClosed || !_activeStreams.Contains(streamId, stream))
                    return;

                Volatile.Read(ref TestHookBeforeStreamWindowUpdate)?.Invoke(streamId);
                if (EnqueueStreamWindowUpdateIfDue(stream, streamId, flowControlledLength))
                    TryStartControlFrameDrain();
            }
            catch (ObjectDisposedException)
            {
                // The connection released its write lock: nothing is advertised any more.
            }
            finally
            {
                lease.Dispose();
            }
        }

        /// <summary>
        /// Test seam (#1565, #1572): called synchronously with the stream id by
        /// <see cref="OnStreamBytesConsumed"/>, after its closed-for-receive check and before the credit is
        /// counted, so a test can reset the stream in that gap. It runs on the reader's thread, or on the read
        /// loop (which must not block) for a padding-only frame. Always null outside tests.
        /// </summary>
        internal Action<int> TestHookBeforeStreamWindowUpdate;

        internal async Task AbortStreamFromBodySourceAsync(Http2Stream stream)
        {
            if (stream == null)
                return;

            int streamId = stream.StreamId;
            if (!TrackAndRemoveActiveStreamForReset(streamId, stream))
                return; // Another path already ended the stream (and sent its RST_STREAM).

            // The reset ends the upload too (RFC 9113 Section 5.1). Before it is written, so no DATA follows
            // it, and it wakes a sender that waits for window: nothing else would, and the dispatch keeps the
            // request body from being released until it ends (#1686).
            stream.AbortRequestBody();

            try
            {
                await SendRstStreamAsync(streamId, Http2ErrorCode.Cancel).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailAllStreams(ex);
            }
        }

        /// <summary>
        /// Queues a connection WINDOW_UPDATE when one is due (<see cref="Http2ReceiveWindow.TryQueueUpdate"/>) and
        /// starts its write. Never waits (#686): called by the read loop and by body consumers. Throws
        /// <see cref="Http2ProtocolException"/> (ENHANCE_YOUR_CALM) when the control-frame queue is full.
        /// </summary>
        private void QueueConnectionWindowUpdateIfNeeded()
        {
            if (_receiveWindow.TryQueueUpdate())
                TryStartControlFrameDrain();
        }

        bool Http2ReceiveWindow.IHost.EnqueueConnectionWindowUpdate(int increment) =>
            EnqueueControlFrame(CreateWindowUpdateFrame(0, increment));

        /// <summary>
        /// Body consumers: queues the connection WINDOW_UPDATE that freed buffer space allows. Runs on the
        /// consumer's thread and never waits for <see cref="_writeLock"/>; a full control-frame queue
        /// fails the connection.
        /// </summary>
        private void ScheduleConnectionWindowUpdate()
        {
            if (_cts.IsCancellationRequested)
                return;

            try
            {
                QueueConnectionWindowUpdateIfNeeded();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                FailAllStreams(ex);
            }
        }

        private async Task MaintenanceLoopAsync()
        {
            // Not disposed yet: disposal waits for this task (CollectBackgroundTasks).
            var ct = _cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var delay = _timerDelay(_maintenanceInterval, ct
#if UNITY_INCLUDE_TESTS
                        .EnclosedBy(_maintenanceDelayCallback)
#endif
                        );
                    TraceMaintenance("waits for its delay", delay);
                    await delay.ConfigureAwait(false);
                    TraceMaintenance("does its work");
                    CleanupRecentlyResetStreams();
                    ScanForStalledStreams();
                    if (FailConnectionIfSendStalled() || TryStopMaintenance())
                        return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TraceMaintenance("ends, the token ended its delay");
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ScanForStalledStreams() => ScanForStalledStreams(_timerClock());

        /// <summary>
        /// Aborts every body still being received whose reader has not consumed buffered data for the stall timeout
        /// as of <paramref name="nowTick"/> (a <see cref="Http2MonotonicClock"/> timestamp; tests pass a
        /// future one instead of waiting).
        /// </summary>
        internal void ScanForStalledStreams(long nowTick)
        {
            long stallTimeoutMs = _stallTimeoutMs;
            foreach (int streamId in _activeStreams)
            {
                if (!_activeStreams.TryLease(streamId, out var lease))
                    continue;

                using (lease)
                {
                    var stream = lease.Stream;
                    var bodySource = stream.ResponseBodySource;
                    if (bodySource != null && stream.IsStalled(nowTick, stallTimeoutMs))
                    {
                        // The reader gets a UHttpException naming the stall before the abort releases the
                        // buffered chunks and sends RST_STREAM(CANCEL) (#691); ObjectDisposedException is
                        // left for reads after the caller's own Dispose.
                        bodySource.Fault(CreateStallTimeoutError(stallTimeoutMs));
                        bodySource.Abort();
                    }
                }
            }

            ReleaseStalledEndedBodies(nowTick, stallTimeoutMs);
        }

        /// <summary>
        /// Bodies that already ended, completely or with a failure, are kept however long they stay unread, unless
        /// they are what holds the connection window back while a stream is open: then the ones nobody read for the
        /// stall timeout are dropped, the oldest first and only until credit is granted again. Without this, unread
        /// responses the caller neither reads nor disposes would stop every later response on the connection for
        /// good (#406).
        /// </summary>
        private void ReleaseStalledEndedBodies(long nowTick, long stallTimeoutMs)
        {
            if (OpenStreamCount == 0 || !_receiveWindow.IsCreditWithheld)
                return;

            foreach (int streamId in EndedBodies.SnapshotOldestFirst())
            {
                if (EndedBodies.TryLease(streamId, this, out var lease))
                {
                    using (lease)
                        lease.Stream.Body.AbortEndedBodyIfStalled(nowTick, stallTimeoutMs);
                }

                if (!_receiveWindow.IsCreditWithheld)
                    return;
            }
        }

        internal static UHttpException CreateStallTimeoutError(long stallTimeoutMs)
        {
            string seconds = (stallTimeoutMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            return new UHttpException(new UHttpError(
                UHttpErrorType.Timeout,
                $"HTTP/2 response body stalled: no buffered data was read for {seconds}s " +
                "(StreamingOptions.Http2StallTimeoutSeconds)"));
        }

        /// <summary>
        /// Send-side stall bound (#197). A started frame is finished with the connection token only,
        /// never the request token (RFC 9113 Sections 4.1 and 6.10), so a peer that stops reading would
        /// hold the frame write, <see cref="_writeLock"/> and every request deadline behind it with no
        /// bound. When the frame write in flight has made no progress for the stall timeout, the
        /// connection is failed (every stream gets a network error) and disposed: disposal closes the
        /// transport stream, which aborts a socket write that ignores cancellation.
        /// </summary>
        private bool FailConnectionIfSendStalled()
        {
            long stallTimeoutMs = _stallTimeoutMs;
            if (!_codec.IsWriteStalled(_timerClock(), stallTimeoutMs))
                return false;

            var error = new UHttpException(new UHttpError(
                UHttpErrorType.NetworkError,
                $"HTTP/2 connection send stalled: a frame write made no progress for {stallTimeoutMs} ms"));
            FailAllStreams(error);
            Dispose();
            return true;
        }

        private void CleanupRecentlyResetStreams()
        {
            TrimRecentlyResetStreams(_timerClock(), enforceHardLimit: false);
        }

        private void TrimRecentlyResetStreams(long nowTick, bool enforceHardLimit)
        {
            long stallTimeoutMs = _stallTimeoutMs;
            foreach (var kvp in _recentlyResetStreams)
            {
                if (!Http2MonotonicClock.HasElapsedMilliseconds(kvp.Value, nowTick, stallTimeoutMs))
                    continue;

                RemoveRecentlyResetStream(kvp);
            }

            if (!enforceHardLimit)
                return;

            int currentCount = RecentlyResetStreamCount;
            if (currentCount <= RecentlyResetStreamHardLimit)
                return;

            int excess = currentCount - RecentlyResetStreamSoftLimit;
            if (excess <= 0)
                return;

            var oldestEntries = new List<KeyValuePair<int, long>>(currentCount);
            foreach (var kvp in _recentlyResetStreams)
                oldestEntries.Add(kvp);

            oldestEntries.Sort(static (left, right) => left.Value.CompareTo(right.Value));
            for (int i = 0; i < excess && i < oldestEntries.Count; i++)
                RemoveRecentlyResetStream(oldestEntries[i]);
        }

        private void FailAllStreams(Exception ex)
        {
            var failure = TransportFailure.Map(ex).HttpError;
            // Before _cts.Cancel(): whoever sees the connection closed also sees why its handshake failed.
            if (!_serverSettingsApplied)
                Interlocked.CompareExchange(ref _handshakeFailure, failure, null);

            // Cancelling _cts makes IsAlive and AcceptsNewStreams false; queued requests are refused
            // as not sent (retryable), streams in flight fail with ex.
            CancelConnection();

            lock (_streamCreateLock)
                PumpAdmissionWaitersLocked();

            // A connection failure: a request whose response has not started may be replayed on a fresh
            // connection when it is idempotent (RawSocketTransport.ShouldRetryH2Request). Except the one whose
            // response header block was over the hard limit: a replay would only meet the limit again (#1754).
            var streamError = new Http2RetryableRequestException(failure, requestNotProcessed: false);
            foreach (int streamId in _activeStreams)
            {
                if (TryTakeActiveStream(streamId, out var lease))
                    FailTakenStream(lease, GetOverLimitError(streamId) ?? streamError);
            }

            // After _cts.Cancel(): blocked senders re-check and leave with a network error.
            WakeSendWindowWaiters();

            // Ends the ACK deadline (WatchSettingsAckAsync) and the requests waiting for the ACK.
            _settingsAckSignal.TrySetResult(false);

            // A failed connection is never reused, so it closes now instead of when a later request
            // evicts it (RFC 9113 Section 5.4.1: the TCP connection is closed after a connection error).
            ScheduleDisposeAfterFailure();
        }

        /// <summary>
        /// Cancels <see cref="_cts"/> and runs the callbacks on its token, on this thread. Never throws: what the
        /// caller does next (failing the streams, closing the transport stream, returning the pooled buffers) must
        /// happen whatever a callback did (#1719).
        /// </summary>
        private void CancelConnection()
        {
            Exception callbackFailure = null;
            TraceCancelBegins();
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A body consumer's WINDOW_UPDATE failed after the connection finished disposing:
                // Dispose cancelled _cts before it disposed it, so there is nothing left to cancel.
            }
            catch (AggregateException ex)
            {
                // A callback threw, e.g. one the transport stream registered for a pending read or write.
                // Cancel ran all the others first. The connection already ends for a reason of its own.
                callbackFailure = ex;
            }

            TraceCancelReturned(callbackFailure);
        }

        /// <summary>
        /// Queues <see cref="Dispose"/> once for a connection that <see cref="FailAllStreams"/> failed
        /// (read-loop error or peer EOF, frame-write failure, PING timeout, send stall). It runs on the
        /// thread pool, never inline: the callers are the read loop and frame writers, and Dispose starts
        /// the GOAWAY write and closes the transport stream (#694). Dispose itself calls
        /// FailAllStreams after setting <c>_disposed</c>, so it never queues itself.
        /// </summary>
        private void ScheduleDisposeAfterFailure()
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _disposeScheduled, 1) != 0)
                return;

            ThreadPool.QueueUserWorkItem(s_disposeAfterFailure, this);
        }

        private static void DisposeAfterFailure(object state)
        {
            try
            {
                ((Http2Connection)state).Dispose();
            }
            catch
            {
                // Best effort: an exception must never escape a thread-pool work item.
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            CancelConnection();
            StartGoAwayOnDispose();

            FailAllStreams(new ObjectDisposedException(nameof(Http2Connection)));

            // The read loop may still await a read on the stream closed below. On IL2CPP that read keeps
            // its I/O job keyed by the descriptor number until it ends, so no socket is created before
            // the loop ended (#375). Recorded here only: _disposed lets one caller through, and the
            // second DisposeStreamOnce in FinalizeResourceDispose runs after the loop ended.
            AbandonedSocketIo.Track(Volatile.Read(ref _readLoopTask), AbandonedSocketIo.SettleTimeoutOf(_stream));
            DisposeStreamOnce();

            var shutdownTasks = CollectBackgroundTasks();
            if (shutdownTasks.IsCompleted)
            {
                FinalizeResourceDispose(shutdownTasks);
                return;
            }

            _ = DisposeResourcesAfterShutdownAsync(shutdownTasks);
        }

        private Task CollectBackgroundTasks()
        {
            var tasks = new List<Task>(5);
            // Under the lock the timer loops start and stop under. _cts is cancelled, so none starts after this.
            lock (_streamCreateLock)
            {
                if (_readLoopTask != null)
                    tasks.Add(_readLoopTask);
                if (_settingsAckTask != null)
                    tasks.Add(_settingsAckTask);
                if (_keepAliveTask != null)
                    tasks.Add(_keepAliveTask);
                if (_maintenanceTask != null)
                    tasks.Add(_maintenanceTask);
                if (_idleCloseTask != null)
                    tasks.Add(_idleCloseTask);
            }

            return tasks.Count == 0
                ? Task.CompletedTask
                : Task.WhenAll(tasks);
        }

        private async Task DisposeResourcesAfterShutdownAsync(Task shutdownTasks)
        {
            try
            {
                await shutdownTasks.ConfigureAwait(false);
            }
            catch
            {
                // Best effort only.
            }
            finally
            {
                FinalizeResourceDispose(shutdownTasks);
            }
        }

        private void FinalizeResourceDispose(Task shutdownTasks)
        {
            if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0)
                return;

            // Both callers pass a completed task (Dispose checks IsCompleted; the async path has awaited
            // it), so nothing waits here: a faulted loop task only has its exception observed (#181).
            if (shutdownTasks != null && shutdownTasks.IsFaulted)
                _ = shutdownTasks.Exception;

            _cts?.Dispose();
            // _writeLock is deliberately not disposed. A frame write blocked past the shutdown (a
            // socket write may ignore its token, #197) still holds it, and requests queued behind
            // that write wait on it: SemaphoreSlim.Dispose never completes async waiters, and a
            // Release after Dispose throws. Each holder releases it in a finally, so every waiter is
            // granted in turn and fails on the closed connection. No AvailableWaitHandle is ever
            // created, so the semaphore owns no unmanaged resource.
            DisposeStreamOnce();
            ReleaseEncoder();
        }

        /// <summary>
        /// Returns the HPACK encoder's output buffer to the pool under <see cref="_writeLock"/> (#692). A
        /// request may still hold the lock between its accept check and the write of the block it encoded;
        /// then that holder releases the encoder when it releases the lock (<see cref="ReleaseWriteLockAsync"/>),
        /// and a later <see cref="HpackEncoder.Encode"/> fails without renting. The request is stored, then a
        /// full fence, then the lock is probed; the holder releases, then a full fence, then re-reads the
        /// request: at least one side sees the other (the handshake of the control-frame queue).
        /// </summary>
        private void ReleaseEncoder()
        {
            if (Interlocked.CompareExchange(ref _encoderReleaseState, 1, 0) != 0)
                return;

            Interlocked.MemoryBarrier();
            if (!_writeLock.Wait(0))
                return;

            ReleaseEncoderIfRequestedLocked();
            // The connection is cancelled: there is nothing left to drain, and the queue drops its frames.
            _writeLock.Release();
        }

#if UNITY_INCLUDE_TESTS
        /// <summary>
        /// Test builds only (#1719): what the release of the connection's pooled buffers waits for. The encoder buffer
        /// is returned once every background task ended (<see cref="CollectBackgroundTasks"/>) and
        /// <see cref="_writeLock"/> was free. For a loop that has not ended: where it waits, and the state of the
        /// task it waits for. A snapshot for a failure message, not synchronized as a whole.
        /// </summary>
        internal string DescribeReleaseStateForTest()
        {
            lock (_streamCreateLock)
            {
                return $"disposed={Volatile.Read(ref _disposed)}, resources disposed={Volatile.Read(ref _resourcesDisposed)}, "
                    + $"encoder release={Volatile.Read(ref _encoderReleaseState)} (2: returned), write lock free={_writeLock.CurrentCount == 1}, "
                    + $"frame write in flight={_codec.IsWriteInFlight}, open streams={_activeStreams.Count}, "
                    + $"tasks: read loop {Status(_readLoopTask, _readLoopTrace)}, SETTINGS ACK {Status(_settingsAckTask)}, "
                    + $"maintenance {Status(_maintenanceTask, _maintenanceTrace)}, keep-alive {Status(_keepAliveTask, _keepAliveTrace)}, "
                    + $"idle close {Status(_idleCloseTask)}; {DescribeCancellationForTest()}, {_liveness.DescribeForTest()}";
            }

            static string Status(Task task, LoopTrace trace = null) =>
                task == null ? "none"
                : trace == null || task.IsCompleted ? task.Status.ToString()
                : task.Status + " [" + trace.Describe() + "]";
        }
#endif

        private void DisposeStreamOnce()
        {
            if (Interlocked.Exchange(ref _streamDisposed, 1) == 0)
                _stream?.Dispose();
        }

        private static readonly Action<Task, object> s_afterDisposeGoAway = AfterDisposeGoAway;

        /// <summary>
        /// Starts the best-effort GOAWAY of <see cref="Dispose"/> (RFC 9113 Section 6.8, a SHOULD) without
        /// waiting for it (#693): a socket write may block on a full send buffer, and Dispose runs on the
        /// caller's thread (the Unity main thread) or inline on the read loop. Written only when
        /// <see cref="_writeLock"/> is free at once; the write owns the lock until it ends. Dispose closes
        /// the stream right after, which ends a write still pending, so the write is bounded by that close.
        /// Never throws.
        /// </summary>
        private void StartGoAwayOnDispose()
        {
            try
            {
                if (!_writeLock.Wait(0))
                    return;
            }
            catch
            {
                return;
            }

            Task write;
            try
            {
                // GOAWAY(NO_ERROR, last stream 0): client streams only, push is disabled. Not _cts.Token:
                // it is already cancelled. The stream close below bounds the write.
                write = WriteControlFrameLockedAsync(CreateGoAwayFrame(Http2ErrorCode.NoError), disposing: true);
            }
            catch
            {
                write = Task.CompletedTask;
            }

            if (write.IsCompleted)
            {
                AfterDisposeGoAway(write, this);
                return;
            }

            write.ContinueWith(
                s_afterDisposeGoAway,
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void AfterDisposeGoAway(Task write, object state)
        {
            // Observed: a write ended by the stream close faults, and that is expected.
            _ = write.Exception;
            var connection = (Http2Connection)state;
            connection.ReleaseEncoderIfRequestedLocked();
            connection._writeLock.Release();
            Interlocked.MemoryBarrier();
            // The encoder release may have been requested while this write held the lock.
            if (Volatile.Read(ref connection._encoderReleaseState) == 1 && connection._writeLock.Wait(0))
            {
                connection.ReleaseEncoderIfRequestedLocked();
                connection._writeLock.Release();
            }
        }
    }
}
