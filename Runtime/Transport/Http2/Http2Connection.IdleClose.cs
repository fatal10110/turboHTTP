using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Http2
{
    internal partial class Http2Connection
    {
        // Idle close (#717): a connection without open streams closes itself with GOAWAY (RFC 9113 Sections 6.8
        // and 9.1) once it was idle for the pool's ConnectionIdleTimeout. The maintenance loop starts
        // IdleCloseLoopAsync at the first tick without an open stream, whether or not it goes on itself for a
        // recently reset stream or a frame write. The wait is one timer and no tick (#690). A wait that ends
        // early, because streams ran meanwhile, waits for the rest; one that finds an open stream ends the loop,
        // and the maintenance loop starts it again.
        // The close is decided under _streamCreateLock, where requests reserve their slots: a request either holds
        // a slot, which keeps the connection, or is refused unsent and goes to another connection.
        private readonly long _connectionIdleTicks; // Http2MonotonicClock ticks; 0: never closed for being idle
        private long _idleSinceTimestamp; // last removal of a stream, or the initialization; Interlocked only
        private Task _idleCloseTask; // guarded by _streamCreateLock, null while the loop does not run
        private volatile bool _idleTimedOut; // written once under _streamCreateLock, never cleared

        /// <summary>
        /// Runs after the connection closed itself for being idle, on the thread pool. Set before
        /// <see cref="InitializeAsync"/>; the manager drops its reference there.
        /// </summary>
        internal Action<Http2Connection> IdleClosedCallback { get; set; }

        /// <summary>Starts the idle period (<see cref="UncountActiveStream"/> and the initialization).</summary>
        private void RecordIdleSince()
        {
            if (_connectionIdleTicks != 0)
                Interlocked.Exchange(ref _idleSinceTimestamp, _timerClock());
        }

        /// <summary>Starts the idle-close loop, unless it runs or would end at once (no more requests taken).</summary>
        private void StartIdleCloseLocked()
        {
            if (_connectionIdleTicks != 0 && _idleCloseTask == null && AcceptsNewStreamsCore())
                _idleCloseTask = Task.Run(IdleCloseLoopAsync, CancellationToken.None);
        }

        private async Task IdleCloseLoopAsync()
        {
            // Not disposed yet: disposal waits for this task (CollectBackgroundTasks).
            var ct = _cts.Token;
            try
            {
                while (TryGetIdleWait(out var wait))
                {
                    TraceDelayStarts("idle close", ct);
                    var delay = _timerDelay(wait, ct);
                    TraceDelayStarted("idle close", ct);
                    await delay.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }

            if (!_idleTimedOut)
                return;

            Dispose(); // sends the GOAWAY and closes the stream, a CONNECT tunnel included
            IdleClosedCallback?.Invoke(this);
        }

        /// <summary>
        /// Idle-close loop: true with the time to wait before the next look. False when the loop must end: a
        /// stream is open, the connection takes no more requests anyway, or it was idle for the whole timeout and
        /// takes none from now on (<see cref="_idleTimedOut"/>).
        /// </summary>
        private bool TryGetIdleWait(out TimeSpan wait)
        {
            wait = default;
            lock (_streamCreateLock)
            {
                if (OpenStreamCount != 0 || !AcceptsNewStreamsCore())
                {
                    _idleCloseTask = null;
                    return false;
                }

                // A request is about to open a stream or waits for a slot: not idle.
                if (_admissions.HasRequestsLocked)
                {
                    wait = _maintenanceInterval;
                    return true;
                }

                long elapsed = Math.Max(0, _timerClock() - Interlocked.Read(ref _idleSinceTimestamp));
                if (elapsed < _connectionIdleTicks)
                {
                    wait = Http2MonotonicClock.ToDelay(_connectionIdleTicks - elapsed);
                    return true;
                }

                _idleTimedOut = true; // the task stays recorded: Dispose waits for it
                return false;
            }
        }
    }
}
