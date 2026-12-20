using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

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
                    throw CreateNotAcceptingException();
                }

                int next = current + 2;
                if (Interlocked.CompareExchange(ref _nextStreamId, next, current) == current)
                    return current;
            }
        }

        /// <summary>
        /// Sends a stream WINDOW_UPDATE under the connection token only. Returns false when it was not
        /// sent because the connection is shutting down or the stream closed for receive before the
        /// write lock was taken (<see cref="SendFrameWithPooledPayloadAsync"/>); the caller then
        /// withdraws the credit it applied.
        /// </summary>
        private Task<bool> SendStreamWindowUpdateAsync(int streamId, int increment)
        {
            return SendFrameWithPooledPayloadAsync(
                Http2FrameType.WindowUpdate,
                streamId,
                4,
                payload =>
                {
                    payload[0] = (byte)((increment >> 24) & 0x7F);
                    payload[1] = (byte)((increment >> 16) & 0xFF);
                    payload[2] = (byte)((increment >> 8) & 0xFF);
                    payload[3] = (byte)(increment & 0xFF);
                },
                skipIfStreamClosedForReceive: true);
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
                // Client-initiated GOAWAY uses lastStreamId=0: server push is disabled.
                var payload = _controlFramePayload;
                payload[0] = 0;
                payload[1] = 0;
                payload[2] = 0;
                payload[3] = 0;
                payload[4] = (byte)(((uint)errorCode >> 24) & 0xFF);
                payload[5] = (byte)(((uint)errorCode >> 16) & 0xFF);
                payload[6] = (byte)(((uint)errorCode >> 8) & 0xFF);
                payload[7] = (byte)((uint)errorCode & 0xFF);
                await WriteFrameLockedAsync(
                        Http2FrameType.GoAway,
                        Http2FrameFlags.None,
                        0,
                        new ReadOnlyMemory<byte>(payload, 0, 8))
                    .ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task SendRstStreamAsync(int streamId, Http2ErrorCode errorCode)
        {
            await SendFrameWithPooledPayloadAsync(
                Http2FrameType.RstStream,
                streamId,
                4,
                payload =>
                {
                    payload[0] = (byte)(((uint)errorCode >> 24) & 0xFF);
                    payload[1] = (byte)(((uint)errorCode >> 16) & 0xFF);
                    payload[2] = (byte)(((uint)errorCode >> 8) & 0xFF);
                    payload[3] = (byte)((uint)errorCode & 0xFF);
                }).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes one connection-owned control frame. The lock wait and the write both use the
        /// connection token only, never a caller's token: a control frame (WINDOW_UPDATE in
        /// particular, RFC 9113 Section 6.9) is connection bookkeeping and must not be dropped because
        /// a request or read was cancelled. Returns true once the frame is written and false when it
        /// was not written because the connection is shutting down; other write failures fail the
        /// connection and propagate.
        /// With <paramref name="skipIfStreamClosedForReceive"/> the frame is also not written (false) when
        /// the stream is closed for receive once the lock is held (#1565). Every RST_STREAM the client
        /// sends is queued or written only after its stream left <see cref="_activeStreams"/>, and only a
        /// lock holder writes frames, so this re-check under the lock sees every reset already on the
        /// wire; a reset that removes the stream after the check is written behind this frame. A stream
        /// WINDOW_UPDATE therefore never follows the client's own RST_STREAM for that stream (RFC 9113
        /// Section 5.1: a closed stream gets no frames but PRIORITY).
        /// </summary>
        private async Task<bool> SendFrameWithPooledPayloadAsync(
            Http2FrameType type,
            int streamId,
            int payloadLength,
            Action<byte[]> fillPayload,
            bool skipIfStreamClosedForReceive = false)
        {
            var payload = ByteArrayPool.Rent(payloadLength);
            try
            {
                fillPayload?.Invoke(payload);

                // _cts.Token is read inside the try: it throws ObjectDisposedException once the
                // connection resources are released.
                await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    if (skipIfStreamClosedForReceive && IsStreamClosedForReceive(streamId))
                        return false;

                    await WriteFrameLockedAsync(
                            type,
                            Http2FrameFlags.None,
                            streamId,
                            new ReadOnlyMemory<byte>(payload, 0, payloadLength))
                        .ConfigureAwait(false);
                }
                finally
                {
                    await ReleaseWriteLockAsync().ConfigureAwait(false);
                }

                return true;
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                // Connection is shutting down.
                return false;
            }
            catch (ObjectDisposedException)
            {
                // Connection is shutting down.
                return false;
            }
            finally
            {
                ByteArrayPool.Return(payload);
            }
        }

        /// <summary>
        /// Removes <paramref name="stream"/> only while it is still the entry for
        /// <paramref name="streamId"/>. Returns true for the one caller that removed it: that caller owns
        /// ending the stream on the wire (RST_STREAM), so a stream is never reset twice.
        /// </summary>
        internal bool RemoveActiveStream(int streamId, Http2Stream stream)
        {
            if (!((ICollection<KeyValuePair<int, Http2Stream>>)_activeStreams)
                    .Remove(new KeyValuePair<int, Http2Stream>(streamId, stream)))
            {
                return false;
            }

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
            if (!_activeStreams.TryGetValue(streamId, out var active) || !ReferenceEquals(active, stream))
                return false;

            TrackRecentlyResetStream(streamId);
            return RemoveActiveStream(streamId, stream);
        }

        /// <summary>
        /// Removes whatever stream is registered under <paramref name="streamId"/> and frees its slot.
        /// </summary>
        private bool TryRemoveActiveStream(int streamId, out Http2Stream stream)
        {
            if (!_activeStreams.TryRemove(streamId, out stream))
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
        /// Fails a stream found through a lookup (already removed by the caller) under a lease, so a
        /// stream that was returned to the pool or re-rented in the meantime is never touched.
        /// </summary>
        private void FailStreamUnderLease(int streamId, Http2Stream stream, Exception error)
        {
            if (stream == null || !stream.TryAcquireLease(streamId, this))
                return;

            try
            {
                stream.Fail(error);
            }
            finally
            {
                stream.ReleaseLease();
            }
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
            return !_activeStreams.TryGetValue(streamId, out var stream) || stream.IsRemoteClosed;
        }

        internal void TrackRecentlyResetStream(int streamId)
        {
            long nowTick = Http2MonotonicClock.GetTimestamp();
            _recentlyResetStreams[streamId] = nowTick;

            if (_recentlyResetStreams.Count > RecentlyResetStreamHardLimit)
                TrimRecentlyResetStreams(nowTick, enforceHardLimit: true);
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
            Interlocked.Add(ref _connectionBufferedBytes, flowControlledBytes);
        }

        internal void OnResponseBytesConsumed(int flowControlledBytes)
        {
            if (flowControlledBytes <= 0)
                return;

            Interlocked.Add(ref _connectionBufferedBytes, -flowControlledBytes);
            ScheduleConnectionWindowUpdate();
        }

        internal void OnResponseBytesReleased(int flowControlledBytes)
        {
            if (flowControlledBytes <= 0)
                return;

            Interlocked.Add(ref _connectionBufferedBytes, -flowControlledBytes);
            ScheduleConnectionWindowUpdate();
        }

        /// <summary>
        /// Advertises the stream window freed by a consumed body chunk. Deliberately takes no reader
        /// token: the bytes are already consumed, so a cancelled read must not drop the WINDOW_UPDATE
        /// while the credit stays applied (that would shrink the peer's window for good, RFC 9113
        /// Section 6.9.1). The frame is sent under the connection token only.
        /// <paramref name="streamId"/> is the id the body source captured when it was created: the stream is
        /// touched only under a lease for that id (#688), so a reader that resumes after the body source
        /// was aborted and the stream went back to the pool (or was re-rented for another request) never
        /// credits that stream or sends a WINDOW_UPDATE for it.
        /// </summary>
        internal async ValueTask OnStreamChunkConsumedAsync(Http2Stream stream, int streamId, int flowControlledLength)
        {
            if (stream == null || flowControlledLength <= 0 || !stream.TryAcquireLease(streamId, this))
                return;

            try
            {
                // A cheap early exit only: the stream can still be reset before the write lock is taken,
                // so SendStreamWindowUpdateAsync checks again under the lock (#1565).
                if (IsStreamClosedForReceive(streamId))
                    return;

                // Credit the local receive window BEFORE the WINDOW_UPDATE is written (RFC 9113 Section
                // 6.9). The read loop runs concurrently with this consumer: once the frame is on the wire
                // the peer may send DATA using the new credit, and the read loop must already count it.
                // Withdrawn again when the frame was not sent (SendStreamWindowUpdateAsync returned false
                // because the connection is shutting down or the stream was closed meanwhile, or the
                // write threw).
                stream.AdjustRecvWindowSize(flowControlledLength);
                bool sent;
                try
                {
                    var hook = Volatile.Read(ref TestHookBeforeStreamWindowUpdate);
                    if (hook != null)
                        await hook(streamId).ConfigureAwait(false);

                    sent = await SendStreamWindowUpdateAsync(streamId, flowControlledLength).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    stream.AdjustRecvWindowSize(-flowControlledLength);
                    FailAllStreams(ex);
                    return;
                }

                if (!sent)
                {
                    // Connection is shutting down, or the stream was closed: nothing is advertised.
                    stream.AdjustRecvWindowSize(-flowControlledLength);
                }
            }
            finally
            {
                stream.ReleaseLease();
            }
        }

        /// <summary>
        /// Test seam (#1565): awaited by <see cref="OnStreamChunkConsumedAsync"/> with the stream id after
        /// its early closed-for-receive check and before the WINDOW_UPDATE is sent, so a test can reset
        /// the stream in that gap. Always null outside tests.
        /// </summary>
        internal Func<int, Task> TestHookBeforeStreamWindowUpdate;

        internal async Task AbortStreamFromBodySourceAsync(Http2Stream stream)
        {
            if (stream == null)
                return;

            int streamId = stream.StreamId;
            if (!TrackAndRemoveActiveStreamForReset(streamId, stream))
                return; // Another path already ended the stream (and sent its RST_STREAM).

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
        /// Queues a connection WINDOW_UPDATE once the receive window fell below half its target and the
        /// buffered bytes are within MaxConnectionBufferedBytes. Never waits (#686): called by the read
        /// loop and by body consumers. The credit is applied before the frame is queued (RFC 9113
        /// Section 6.9: once it is on the wire the read loop must already count the DATA it allows); a
        /// queued frame is dropped only when the connection fails, which never uses the window again.
        /// Throws <see cref="Http2ProtocolException"/> (ENHANCE_YOUR_CALM) when the control-frame queue
        /// is full.
        /// </summary>
        private void QueueConnectionWindowUpdateIfNeeded()
        {
            if (!ShouldScheduleConnectionWindowUpdate())
                return;

            bool queued = false;
            lock (_connectionRecvWindowUpdateGate)
            {
                int currentWindow = Interlocked.CompareExchange(ref _connectionRecvWindow, 0, 0);
                if (currentWindow >= _connectionRecvWindowTarget / 2)
                    return;

                // The read loop can continue decrementing the receive window between the optimistic
                // read above and this serialized update. That may slightly over-advertise capacity,
                // but aggregate buffering remains bounded by MaxConnectionBufferedBytes and the gate
                // prevents overlapping WINDOW_UPDATE decisions from compounding the race.
                if (Interlocked.Read(ref _connectionBufferedBytes) > _maxConnectionBufferedBytes)
                    return;

                int increment = _connectionRecvWindowTarget - currentWindow;
                if (increment <= 0)
                    return;

                Interlocked.Add(ref _connectionRecvWindow, increment);
                queued = EnqueueControlFrame(CreateWindowUpdateFrame(0, increment));
            }

            // Outside the gate: a drain that starts here may write synchronously.
            if (queued)
                TryStartControlFrameDrain();
        }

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

        private bool ShouldScheduleConnectionWindowUpdate()
        {
            int currentWindow = Interlocked.CompareExchange(ref _connectionRecvWindow, 0, 0);
            if (currentWindow >= _connectionRecvWindowTarget / 2)
                return false;

            return Interlocked.Read(ref _connectionBufferedBytes) <= _maxConnectionBufferedBytes;
        }

        private async Task MaintenanceLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(_maintenanceInterval, ct).ConfigureAwait(false);
                    CleanupRecentlyResetStreams();
                    ScanForStalledStreams();
                    if (FailConnectionIfSendStalled())
                        return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ScanForStalledStreams() => ScanForStalledStreams(Http2MonotonicClock.GetTimestamp());

        /// <summary>
        /// Aborts every streamed body whose reader has not consumed buffered data for the stall timeout
        /// as of <paramref name="nowTick"/> (a <see cref="Http2MonotonicClock"/> timestamp; tests pass a
        /// future one instead of waiting).
        /// </summary>
        internal void ScanForStalledStreams(long nowTick)
        {
            long stallTimeoutMs = _stallTimeoutMs;
            foreach (var kvp in _activeStreams)
            {
                var stream = kvp.Value;
                if (!stream.TryAcquireLease(kvp.Key, this))
                    continue;

                try
                {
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
                finally
                {
                    stream.ReleaseLease();
                }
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
            if (!_codec.IsWriteStalled(Http2MonotonicClock.GetTimestamp(), stallTimeoutMs))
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
            TrimRecentlyResetStreams(Http2MonotonicClock.GetTimestamp(), enforceHardLimit: false);
        }

        private void TrimRecentlyResetStreams(long nowTick, bool enforceHardLimit)
        {
            long stallTimeoutMs = _stallTimeoutMs;
            foreach (var kvp in _recentlyResetStreams)
            {
                if (!Http2MonotonicClock.HasElapsedMilliseconds(kvp.Value, nowTick, stallTimeoutMs))
                    continue;

                _recentlyResetStreams.TryRemove(kvp.Key, out _);
            }

            if (!enforceHardLimit)
                return;

            int currentCount = _recentlyResetStreams.Count;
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
                _recentlyResetStreams.TryRemove(oldestEntries[i].Key, out _);
        }

        private void FailAllStreams(Exception ex)
        {
            // Cancelling _cts makes IsAlive and AcceptsNewStreams false; queued requests are refused
            // as not sent (retryable), streams in flight fail with ex.
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // A body consumer's WINDOW_UPDATE failed after the connection finished disposing:
                // Dispose cancelled _cts before it disposed it, so there is nothing left to cancel.
            }

            lock (_streamCreateLock)
                PumpAdmissionWaitersLocked();

            // A connection failure: a request whose response has not started may be replayed on a fresh
            // connection when it is idempotent (RawSocketTransport.ShouldRetryH2Request).
            var streamError = new Http2RetryableRequestException(MapException(ex).HttpError, requestNotProcessed: false);
            foreach (var kvp in _activeStreams)
            {
                if (_activeStreams.TryRemove(kvp.Key, out var stream))
                    FailStreamUnderLease(kvp.Key, stream, streamError);
            }

            // After _cts.Cancel(): blocked senders re-check and leave with a network error.
            WakeSendWindowWaiters();

            // A connection that dies before the SETTINGS ACK (an invalid server preface, a closed stream)
            // fails InitializeAsync now with that error instead of at the ACK timeout.
            TryCompleteSettingsAck(MapException(ex));

            // A failed connection is never reused, so it closes now instead of when a later request
            // evicts it (RFC 9113 Section 5.4.1: the TCP connection is closed after a connection error).
            ScheduleDisposeAfterFailure();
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

            _cts.Cancel();
            StartGoAwayOnDispose();

            FailAllStreams(new ObjectDisposedException(nameof(Http2Connection)));

            // The read loop may still await a read on the stream closed below. On IL2CPP that read keeps
            // its I/O job keyed by the descriptor number until it ends, so no socket is created before
            // the loop ended (#375). Recorded here only: _disposed lets one caller through, and the
            // second DisposeStreamOnce in FinalizeResourceDispose runs after the loop ended.
            AbandonedSocketIo.Track(Volatile.Read(ref _readLoopTask));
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
            var tasks = new List<Task>(3);
            if (_readLoopTask != null)
                tasks.Add(_readLoopTask);
            if (_keepAliveTask != null)
                tasks.Add(_keepAliveTask);
            if (_maintenanceTask != null)
                tasks.Add(_maintenanceTask);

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

        private void DisposeStreamOnce()
        {
            if (Interlocked.Exchange(ref _streamDisposed, 1) == 0)
                _stream?.Dispose();
        }

        // GOAWAY(NO_ERROR, last stream 0) for Dispose: client streams only, push is disabled. Never written to.
        private static readonly byte[] s_disposeGoAwayPayload = new byte[8];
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
                // Not _cts.Token: it is already cancelled. The stream close below bounds the write.
                write = _codec.WriteFrameAsync(
                    Http2FrameType.GoAway,
                    Http2FrameFlags.None,
                    0,
                    s_disposeGoAwayPayload,
                    CancellationToken.None);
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
