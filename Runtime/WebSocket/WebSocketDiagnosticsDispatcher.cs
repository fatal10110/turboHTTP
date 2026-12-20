using System;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Raises a connection's diagnostics events (<c>MetricsUpdated</c>, <c>ConnectionQualityChanged</c>) off the
    /// path that produced them (#1480): the receive loop, the keep-alive loop and senders only post, so a slow
    /// handler cannot delay a frame read, a Pong reply or Close processing (RFC 6455 section 5.5.2).
    /// </summary>
    /// <remarks>
    /// <para>Bounded: one coalescing slot per event. A post replaces the pending value of its event, so a
    /// blocked handler holds at most one pending metrics snapshot and one pending quality. Posters serialize
    /// on <see cref="SyncRoot"/>, so a metrics snapshot taken and posted under it is never replaced by an
    /// older one: handlers see snapshots in the order they were taken, possibly with intermediate ones
    /// skipped. A coalesced quality equal to the last raised one is not raised again.</para>
    /// <para>One worker at a time drains the slots, started by the post that finds it idle and owned here
    /// (<see cref="WorkerTask"/>); when both slots are drained it ends. <see cref="Stop"/> (the connection's
    /// finalization) drops the pending values and refuses later posts; the worker checks it under the lock
    /// when it takes a value, so nothing posted after <see cref="Stop"/> and nothing still pending at
    /// <see cref="Stop"/> is raised. A value the worker had already taken before <see cref="Stop"/> may still
    /// be raised once (the raise runs outside the lock), and a raise already running finishes on the worker;
    /// neither is awaited, so a handler that never returns cannot block a close.</para>
    /// </remarks>
    internal sealed class WebSocketDiagnosticsDispatcher
    {
        private readonly object _gate = new object();
        private readonly Action<WebSocketMetrics> _raiseMetrics;
        private readonly Action<ConnectionQuality> _raiseQuality;
        private readonly Action _drain;

        // All fields below are owned by _gate.
        private WebSocketMetrics _pendingMetrics;
        private bool _hasPendingMetrics;
        private ConnectionQuality _pendingQuality;
        private bool _hasPendingQuality;
        private ConnectionQuality _lastRaisedQuality = ConnectionQuality.Unknown;
        private bool _running;
        private bool _stopped;
        private Task _workerTask = Task.CompletedTask;

        public WebSocketDiagnosticsDispatcher(
            Action<WebSocketMetrics> raiseMetrics,
            Action<ConnectionQuality> raiseQuality)
        {
            _raiseMetrics = raiseMetrics ?? throw new ArgumentNullException(nameof(raiseMetrics));
            _raiseQuality = raiseQuality ?? throw new ArgumentNullException(nameof(raiseQuality));
            _drain = Drain;
        }

        /// <summary>
        /// The lock posters hold while they take and post a snapshot, so snapshots are posted in the order
        /// they were taken. Never held while a handler runs.
        /// </summary>
        public object SyncRoot => _gate;

        /// <summary>The current (or last) worker; completed when no worker ran yet (test observation).</summary>
        internal Task WorkerTask
        {
            get
            {
                lock (_gate)
                    return _workerTask;
            }
        }

        public void PostMetrics(WebSocketMetrics snapshot)
        {
            lock (_gate)
            {
                if (_stopped)
                    return;

                _pendingMetrics = snapshot;
                _hasPendingMetrics = true;
                EnsureWorker_NoLock();
            }
        }

        public void PostQuality(ConnectionQuality quality)
        {
            lock (_gate)
            {
                if (_stopped)
                    return;

                _pendingQuality = quality;
                _hasPendingQuality = true;
                EnsureWorker_NoLock();
            }
        }

        /// <summary>Drops the pending values and refuses later posts. Idempotent; never waits for a handler.</summary>
        public void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
                _hasPendingMetrics = false;
                _hasPendingQuality = false;
                _pendingMetrics = default;
            }
        }

        private void EnsureWorker_NoLock()
        {
            if (_running)
                return;

            _running = true;
            _workerTask = Task.Run(_drain);
        }

        private void Drain()
        {
            while (true)
            {
                bool raiseQuality = false;
                ConnectionQuality quality = default;
                WebSocketMetrics metrics = default;

                lock (_gate)
                {
                    if (_stopped)
                    {
                        _running = false;
                        return;
                    }

                    // A quality change is raised before a pending snapshot: the monitor reports it while the
                    // snapshot that caused it is being posted, as the synchronous raise did before #1480.
                    if (_hasPendingQuality)
                    {
                        _hasPendingQuality = false;
                        if (_pendingQuality == _lastRaisedQuality)
                            continue;

                        quality = _pendingQuality;
                        _lastRaisedQuality = quality;
                        raiseQuality = true;
                    }
                    else if (_hasPendingMetrics)
                    {
                        metrics = _pendingMetrics;
                        _hasPendingMetrics = false;
                        _pendingMetrics = default;
                    }
                    else
                    {
                        _running = false;
                        return;
                    }
                }

                // The raisers isolate a throwing handler (WebSocketCallbacks, #1116); this catch only keeps a failing
                // raiser from leaving _running set, which would end every later raise.
                try
                {
                    if (raiseQuality)
                        _raiseQuality(quality);
                    else
                        _raiseMetrics(metrics);
                }
                catch (Exception ex)
                {
                    TurboDiagnostics.Log("[TurboHTTP] A WebSocket diagnostics raise failed.", ex);
                }
            }
        }
    }
}
