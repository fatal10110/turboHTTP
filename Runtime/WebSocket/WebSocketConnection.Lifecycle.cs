using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    internal sealed partial class WebSocketConnection
    {
        public void Abort()
        {
            ThrowIfDisposed();
            _close.Abort();

            // #1117: an aborted connection's backlog is never read; its pooled buffers go back now.
            DrainReceiveQueue();
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            // The send locks are not disposed: a send racing Dispose must still release or acquire them
            // and then fail with WebSocketException, not ObjectDisposed/SemaphoreFull (#84). SemaphoreSlim
            // holds no unmanaged resource unless AvailableWaitHandle is used, which it never is here.
            _close.Abort();
            DrainReceiveQueue();
        }

        /// <summary>
        /// Completes the receive queue and disposes every message still in it, returning their pooled
        /// buffers (#1117). Called by <see cref="Abort"/>, <see cref="Dispose"/>, <see cref="DisposeAsync"/>
        /// and the owning client once nothing will read the queue again; a normal close keeps the backlog
        /// readable ahead of the closed error (#217). A message a concurrent ReceiveAsync already dequeued
        /// belongs to that caller; anything the receive loop offers afterwards finds the queue completed and
        /// is disposed there.
        /// </summary>
        internal void DrainReceiveQueue()
        {
            WebSocketReceiveFrontEnd.CompleteAndDrain(
                Volatile.Read(ref _receiveQueue),
                _close.TerminalError);
        }

        /// <summary>
        /// The timer of every wait in the closing handshake: the configured
        /// <see cref="WebSocketConnectionOptions.CloseHandshakeTimeout"/>, or <see cref="Timeout.InfiniteTimeSpan"/>
        /// for zero, which means no limit (#1122): <c>CancelAfter(TimeSpan.Zero)</c> would cancel at once.
        /// </summary>
        internal static TimeSpan GetCloseHandshakeLimit(WebSocketConnectionOptions options)
        {
            var timeout = options.CloseHandshakeTimeout;
            return timeout > TimeSpan.Zero ? timeout : Timeout.InfiniteTimeSpan;
        }

        /// <summary>
        /// Tests only (#1738): takes the place of the <c>CloseHandshakeTimeout</c> timer in the wait for the
        /// server to close the TCP connection. It receives that wait's source before its first read starts;
        /// cancelling the source is the timeout. Set before connecting; null otherwise.
        /// </summary>
        internal Action<CancellationTokenSource> TransportCloseTimerTestHook { get; set; }

        /// <summary>
        /// How long <see cref="DisposeAsync"/> waits for the closing handshake before it aborts: the configured
        /// <see cref="WebSocketConnectionOptions.CloseHandshakeTimeout"/> (#1122). Zero means no limit for
        /// <see cref="CloseAsync"/>, but disposal must not hang on a silent peer, so it falls back to the default.
        /// </summary>
        internal static TimeSpan GetDisposeCloseBudget(WebSocketConnectionOptions options)
        {
            var timeout = options?.CloseHandshakeTimeout ?? TimeSpan.Zero;
            return timeout > TimeSpan.Zero ? timeout : WebSocketConstants.DefaultCloseHandshakeTimeout;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            try
            {
                var state = State;
                if (state == WebSocketState.Open || state == WebSocketState.Closing)
                {
                    // The close core, not CloseAsync: CloseAsync rejects the disposed connection, so the Close
                    // frame was never sent and the peer saw an abnormal closure (#301). The budget bounds the
                    // wait for the peer's Close and FIN; when it expires the canceled close aborts (#86), also
                    // under a Close write stalled on backpressure that ignores its token (#1374).
                    using var cts = new CancellationTokenSource(GetDisposeCloseBudget(_options));
                    await _close.CloseAsync(WebSocketCloseCode.NormalClosure, "Disposing connection.", cts.Token)
                        .ConfigureAwait(false);
                }
                else
                {
                    _close.Abort();
                }
            }
            catch
            {
                _close.Abort();
            }
            finally
            {
                DrainReceiveQueue();
            }
        }

        internal bool TryTransitionState(WebSocketState expected, WebSocketState next)
        {
            if (!TrySetState(expected, next))
                return false;

            RaiseStateChanged(next);
            return true;
        }

        /// <summary>Moves the state without raising <see cref="StateChanged"/> (the caller raises it).</summary>
        private bool TrySetState(WebSocketState expected, WebSocketState next)
        {
            if (!IsTransitionAllowed(expected, next))
                return false;

            int previous = Interlocked.CompareExchange(ref _state, (int)next, (int)expected);
            return previous == (int)expected;
        }

        private void RaiseStateChanged(WebSocketState state)
        {
            WebSocketCallbacks.Invoke(StateChanged, this, state, "[TurboHTTP] A WebSocket StateChanged handler threw.");
        }

        /// <summary>
        /// Records the receive loop, which may still await a read on the stream about to be closed, until
        /// it ends: on IL2CPP that read keeps its I/O job keyed by the descriptor number, so no socket is
        /// created before it ended (#375). Called right before the stream is closed under the loop (the
        /// close-handshake timeout, <see cref="FinalizeClose"/>); records the loop once. A loop that has
        /// not started or has ended is not recorded.
        /// </summary>
        internal void TrackAbandonedReceiveLoop()
        {
            if (Interlocked.Exchange(ref _receiveLoopTracked, 1) == 0)
                AbandonedSocketIo.Track(
                    Volatile.Read(ref _receiveLoopTask), AbandonedSocketIo.SettleTimeoutOf(TransportStream));
        }

        /// <summary>Entry point of the send pipeline, the receive loop and ConnectAsync to the one finalization.</summary>
        internal void FinalizeClose(WebSocketCloseStatus status, Exception terminalError)
        {
            _close.FinalizeClose(status, terminalError);
        }

        /// <summary>First step of the finalization: called once, by <see cref="WebSocketCloseCoordinator.FinalizeClose"/>.</summary>
        internal void StopDiagnostics()
        {
            _diagnostics.Stop();
        }

        /// <summary>
        /// Releases what the connection owns once the close status is published, then raises the close events. Called
        /// once, by <see cref="WebSocketCloseCoordinator.FinalizeClose"/>, on any thread.
        /// </summary>
        internal void ReleaseAfterClose(Exception terminalError)
        {
            _keepAlive.StopTimers();
            CancelAndDisposeAfterTaskCompletion(
                Interlocked.Exchange(ref _lifecycleCts, null),
                Volatile.Read(ref _receiveLoopTask));
            _keepAlive.CancelPongWait();

            _receiveQueue?.Complete(terminalError);

            bool closedHere = false;
            var state = State;
            while (state != WebSocketState.Closed)
            {
                if (state == WebSocketState.Open)
                {
                    if (TrySetState(WebSocketState.Open, WebSocketState.Closed))
                    {
                        closedHere = true;
                        break;
                    }
                }
                else if (state == WebSocketState.Closing)
                {
                    if (TrySetState(WebSocketState.Closing, WebSocketState.Closed))
                    {
                        closedHere = true;
                        break;
                    }
                }
                else if (state == WebSocketState.Connecting)
                {
                    if (TrySetState(WebSocketState.Connecting, WebSocketState.Closed))
                    {
                        closedHere = true;
                        break;
                    }
                }
                else if (state == WebSocketState.None)
                {
                    if (TrySetState(WebSocketState.None, WebSocketState.Closed))
                    {
                        closedHere = true;
                        break;
                    }
                }
                else
                {
                    break;
                }

                state = State;
            }

            // Disposing the stream faults any pending read or write, so the receive loop and an in-flight
            // send finish; the writer, extensions and assembler go when the last of them releases (#84).
            TrackAbandonedReceiveLoop();
            SafeDispose(Interlocked.Exchange(ref _stream, null));
            ReleaseResources();

            var healthMonitor = Interlocked.Exchange(ref _healthMonitor, null);
            if (healthMonitor != null)
                healthMonitor.OnQualityChanged -= HandleHealthQualityChanged;

            if (terminalError != null)
                WebSocketCallbacks.Invoke(Error, this, terminalError, "[TurboHTTP] A WebSocket Error handler threw.");

            if (closedHere)
                RaiseStateChanged(WebSocketState.Closed);
        }

        internal bool TryAcquireResources()
        {
            while (true)
            {
                int count = Volatile.Read(ref _resourceRefCount);
                if (count <= 0)
                    return false;

                if (Interlocked.CompareExchange(ref _resourceRefCount, count + 1, count) == count)
                    return true;
            }
        }

        internal void ReleaseResources()
        {
            if (Interlocked.Decrement(ref _resourceRefCount) != 0)
                return;

            SafeDispose(_sendPipeline.ReleaseWriter());
            // No send or receive holds a reference any more, so no transform runs: Reset, then Dispose (#1095).
            var extensions = Interlocked.Exchange(
                ref _activeExtensions,
                (IReadOnlyList<IWebSocketExtension>)Array.Empty<IWebSocketExtension>());
            ResetExtensions(extensions);
            DisposeExtensions(extensions);
            _messageAssembler?.Reset();
        }

        /// <summary>Number of control frames waiting for the frame lock (test observation, #86).</summary>
        internal int ControlFramesWaitingForSendLock => _sendPipeline.ControlFramesWaiting;

        internal static void SafeDispose(IDisposable disposable)
        {
            if (disposable == null)
                return;

            try
            {
                disposable.Dispose();
            }
            catch
            {
                // Best effort shutdown path.
            }
        }

        private static void CancelAndDisposeAfterTaskCompletion(
            ref CancellationTokenSource ctsField,
            Task ownerTask)
        {
            CancelAndDisposeAfterTaskCompletion(Interlocked.Exchange(ref ctsField, null), ownerTask);
        }

        internal static void CancelAndDisposeAfterTaskCompletion(CancellationTokenSource cts, Task ownerTask)
        {
            if (cts == null)
                return;

            try
            {
                cts.Cancel();
            }
            catch
            {
                // Cancellation source may already be disposed in racey shutdown paths.
            }

            if (ownerTask == null || ownerTask.IsCompleted)
            {
                cts.Dispose();
                return;
            }

            _ = ownerTask.ContinueWith(
                static (_, state) =>
                {
                    try
                    {
                        ((CancellationTokenSource)state).Dispose();
                    }
                    catch
                    {
                        // Best effort cleanup.
                    }
                },
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        /// <summary>
        /// Takes a metrics snapshot when an interval is reached and posts it to the diagnostics dispatcher, which
        /// raises <see cref="MetricsUpdated"/> on its worker (#1480): no handler runs on the calling loop. The
        /// message paths call it only when the collector's count said a snapshot may be due (#1156).
        /// </summary>
        internal void TryPublishMetricsUpdate()
        {
            var metrics = _metrics;
            var options = _options;
            if (metrics == null || options == null)
                return;

            // Under the dispatcher lock (never held by a handler), so snapshots are taken, recorded by the health
            // monitor and posted in one order. Lock order: dispatcher, then the collector's or the monitor's own
            // lock; neither calls out while holding its lock (the monitor raises OnQualityChanged after its lock,
            // from RecordRttSample on the receive loop, which takes this lock to post the quality).
            lock (_diagnostics.SyncRoot)
            {
                if (!metrics.TryTakeDueSnapshot(
                    options.MetricsUpdateMessageInterval,
                    options.MetricsUpdateInterval,
                    out var snapshot))
                {
                    return;
                }

                Volatile.Read(ref _healthMonitor)?.RecordMetricsSnapshot(snapshot);
                _diagnostics.PostMetrics(snapshot);
            }
        }

        /// <summary>Health-monitor callback: posts the new quality; the dispatcher raises it (#1480).</summary>
        private void HandleHealthQualityChanged(ConnectionQuality quality)
        {
            _diagnostics.PostQuality(quality);
        }

        private void RaiseMetricsUpdated(WebSocketMetrics snapshot)
        {
            WebSocketCallbacks.Invoke(MetricsUpdated, this, snapshot, "[TurboHTTP] A WebSocket MetricsUpdated handler threw.");
        }

        private void RaiseConnectionQualityChanged(ConnectionQuality quality)
        {
            WebSocketCallbacks.Invoke(
                ConnectionQualityChanged,
                this,
                quality,
                "[TurboHTTP] A WebSocket ConnectionQualityChanged handler threw.");
        }

        internal void TouchActivity(bool applicationMessage)
        {
            _keepAlive.TouchActivity(applicationMessage);
        }

        internal static async Task AwaitWithCancellation(Task task, CancellationToken ct)
        {
            if (task.IsCompleted)
            {
                await task.ConfigureAwait(false);
                return;
            }

            var cancellationTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(
                static state => ((TaskCompletionSource<bool>)state).TrySetResult(true),
                cancellationTcs);

            var completed = await Task.WhenAny(task, cancellationTcs.Task).ConfigureAwait(false);
            if (!ReferenceEquals(completed, task))
                throw new OperationCanceledException(ct);

            await task.ConfigureAwait(false);
        }

        /// <summary>
        /// True when <paramref name="task"/> completed within <paramref name="timeout"/>; false on timeout or when
        /// <paramref name="ct"/> was cancelled first. Never throws for the task's own fault (the caller awaits it).
        /// </summary>
        internal static async Task<bool> CompletesWithinAsync(Task task, TimeSpan timeout, CancellationToken ct)
        {
            if (task.IsCompleted)
                return true;

            if (timeout <= TimeSpan.Zero)
                return false;

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(timeout, delayCts.Token);
            var first = await Task.WhenAny(task, delay).ConfigureAwait(false);
            delayCts.Cancel();
            return ReferenceEquals(first, task);
        }

        private async Task ObserveReceiveLoopTerminationAsync()
        {
            var receiveLoopTask = Volatile.Read(ref _receiveLoopTask);
            if (receiveLoopTask == null)
                return;

            // CompletesWithinAsync cancels its delay when the loop ends first: no timer outlives the wait (#1092).
            if (!await CompletesWithinAsync(receiveLoopTask, TimeSpan.FromSeconds(1), CancellationToken.None)
                    .ConfigureAwait(false))
                return;

            try
            {
                await receiveLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // FinalizeClose already recorded the terminal error path.
            }
        }

        private static bool IsTransitionAllowed(WebSocketState expected, WebSocketState next)
        {
            if (!AllowedTransitions.TryGetValue(expected, out var allowed))
                return false;

            for (int i = 0; i < allowed.Length; i++)
            {
                if (allowed[i] == next)
                    return true;
            }

            return false;
        }

        internal void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(WebSocketConnection));
        }

        /// <summary>
        /// The stream to read the next frame from: the transport's own once the bytes prefetched with the 101 response
        /// are used up (#1119). Called by the receive loop between frame reads.
        /// </summary>
        private Stream UnwrapDrainedStream(Stream stream)
        {
            if (!(stream is PrefetchedStream prefetched) || !prefetched.IsDrained)
                return stream;

            // Only the wrapper is replaced: a null left by FinalizeClose stays, and it disposes the inner stream through
            // the wrapper it took. A sender that already read the wrapper writes through it to the same stream.
            Interlocked.CompareExchange(ref _stream, prefetched.Inner, prefetched);
            return prefetched.Inner;
        }
    }
}
