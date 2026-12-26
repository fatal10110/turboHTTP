using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Http2
{
    internal partial class Http2Connection
    {
        // The maintenance loop (MaintenanceLoopAsync) and the keep-alive loop (KeepAliveLoopAsync) run only while
        // they have work, so an idle connection does not tick and allocates nothing (#690): the one timer it holds
        // is the wait for its idle close (Http2Connection.IdleClose.cs), which the maintenance loop starts at the
        // first tick that finds no open stream. Work starts a loop; a loop that finds no work at a tick ends. A
        // connection that goes idle and busy again between two ticks keeps its loop, so sequential requests do
        // not start one each.
        // Both decisions are made under _streamCreateLock: work is recorded first, then the start takes the
        // lock, so it either finds a loop that will see the work at its next tick or starts a new one. A loop is
        // recorded in its field before the lock is released, and none starts once _cts is cancelled, so
        // CollectBackgroundTasks finds every loop.
        private static readonly Func<TimeSpan, CancellationToken, Task> s_systemDelay = Task.Delay;
        private static readonly Func<long> s_systemClock = Http2MonotonicClock.GetTimestamp;
        private readonly Func<TimeSpan, CancellationToken, Task> _timerDelay;
        private readonly Func<long> _timerClock;

        /// <summary>True while the maintenance loop runs (tests and diagnostics).</summary>
        internal bool IsMaintenanceRunning
        {
            get
            {
                lock (_streamCreateLock)
                    return _maintenanceTask != null;
            }
        }

        /// <summary>True while the keep-alive loop runs (tests and diagnostics).</summary>
        internal bool IsKeepAliveRunning
        {
            get
            {
                lock (_streamCreateLock)
                    return _keepAliveTask != null;
            }
        }

        /// <summary>Starts both loops, unless they run, for a stream that was just counted.</summary>
        private void StartStreamTimersLocked()
        {
            StartMaintenanceLocked();

            // PING liveness while streams are open (RFC 9113 Section 6.7); TimeSpan.Zero disables it.
            if (_keepAliveTask == null && _pingInterval > TimeSpan.Zero && !_cts.IsCancellationRequested)
            {
                TraceKeepAlive("is queued to the thread pool");
                _keepAliveTask = Task.Run(KeepAliveLoopAsync, CancellationToken.None);
            }
        }

        /// <summary>
        /// Starts the maintenance loop, unless it runs, for work that is no open stream: a recently reset entry or
        /// a frame write in flight. The caller recorded the work before.
        /// </summary>
        private void StartMaintenance()
        {
            lock (_streamCreateLock)
                StartMaintenanceLocked();
        }

        private void StartMaintenanceLocked()
        {
            if (_maintenanceTask == null && !_cts.IsCancellationRequested)
            {
                TraceMaintenance("is queued to the thread pool");
                _maintenanceTask = Task.Run(MaintenanceLoopAsync, CancellationToken.None);
            }
        }

        /// <summary>
        /// Maintenance loop, after its work: true when nothing is left to watch and the loop must end. Starts the
        /// idle-close wait when no stream is open, also when the loop itself goes on.
        /// </summary>
        private bool TryStopMaintenance()
        {
            lock (_streamCreateLock)
            {
                if (OpenStreamCount != 0)
                    return false;

                // Before the checks below: a reset entry stays for the stall timeout, and a peer can renew it.
                StartIdleCloseLocked();
                if (!_recentlyResetStreams.IsEmpty || _codec.IsWriteInFlight)
                    return false;

                _maintenanceTask = null;
                return true;
            }
        }

        /// <summary>Keep-alive loop, before a PING: true when no stream is open and the loop must end.</summary>
        private bool TryStopKeepAlive()
        {
            lock (_streamCreateLock)
            {
                if (OpenStreamCount != 0)
                    return false;

                _keepAliveTask = null;
                return true;
            }
        }
    }
}
