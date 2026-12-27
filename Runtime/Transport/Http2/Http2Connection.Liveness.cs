using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Http2
{
    internal partial class Http2Connection
    {
        // When to probe (Http2LivenessProbe sends the PING and judges the answer). PING liveness (RFC 9113
        // Section 6.7) runs only while streams are open: an idle connection sends no PINGs (battery, and peers may
        // treat frequent PINGs as abuse, Section 10.5).
        private readonly TimeSpan _pingInterval; // set once in the constructor; zero: no keep-alive loop
        private readonly Http2LivenessProbe _liveness;

        internal enum LivenessCycleResult
        {
            Idle,
            Acknowledged,
            PeerActive,
            TimedOut
        }

        /// <summary>
        /// The deadline for the peer's ACK of our SETTINGS (RFC 9113 Section 6.5.3, SETTINGS_TIMEOUT), run in
        /// the background while requests already use the connection (#714). Without the ACK the connection
        /// fails: its open streams fail as replayable and it is disposed. Ends with the ACK or with the
        /// connection, whichever comes first (<see cref="FailAllStreams"/> completes the signal).
        /// </summary>
        private async Task WatchSettingsAckAsync()
        {
            using (var deadlineCts = new CancellationTokenSource())
            {
                await Task.WhenAny(_settingsAckSignal.Task, Task.Delay(_settingsAckTimeout, deadlineCts.Token))
                    .ConfigureAwait(false);
                deadlineCts.Cancel(); // releases the timer
            }

            FailIfSettingsNotAcknowledged();
        }

        /// <summary>What <see cref="WatchSettingsAckAsync"/> does at the deadline; tests call it instead of waiting.</summary>
        internal void FailIfSettingsNotAcknowledged()
        {
            if (_settingsAckSignal.Task.IsCompleted)
                return;

            FailAllStreams(new UHttpException(new UHttpError(
                UHttpErrorType.Timeout,
                "HTTP/2 SETTINGS ACK timeout")));
        }

        private async Task KeepAliveLoopAsync()
        {
            // Not disposed yet: disposal waits for this task (CollectBackgroundTasks).
            var ct = _cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var delay = _timerDelay(_pingInterval, ct
#if UNITY_INCLUDE_TESTS
                        .EnclosedBy(_keepAliveDelayCallback)
#endif
                        );
                    TraceKeepAlive("waits for its delay", delay);
                    await delay.ConfigureAwait(false);
                    if (TryStopKeepAlive())
                        return;

                    var cycle = RunLivenessCycleAsync(ct);
                    TraceKeepAlive("waits for its PING cycle", cycle);
                    if (await cycle.ConfigureAwait(false) == LivenessCycleResult.TimedOut)
                        return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during disposal.
                TraceKeepAlive("ends, the token ended its wait");
            }
            catch (ObjectDisposedException)
            {
                // Connection is shutting down.
            }
            catch
            {
                // Liveness must never crash the process.
            }
        }

        /// <summary>
        /// One liveness probe (<see cref="Http2LivenessProbe.ProbeAsync"/>) while streams are open. When the peer
        /// does not answer, the streams fail with a network error and the connection is disposed, so the manager
        /// hands new requests a fresh one.
        /// </summary>
        internal async Task<LivenessCycleResult> RunLivenessCycleAsync(CancellationToken ct)
        {
            if (OpenStreamCount == 0 || !IsAlive)
                return LivenessCycleResult.Idle;

            return await _liveness.ProbeAsync(ct).ConfigureAwait(false);
        }

        CancellationToken Http2LivenessProbe.IHost.ConnectionToken => _cts.Token;

        Task Http2LivenessProbe.IHost.SendPingAsync(long payload) =>
            SendControlFrameAsync(new QueuedControlFrame(Http2FrameType.Ping, Http2FrameFlags.None, 0, 8, payload));

        void Http2LivenessProbe.IHost.CloseUnresponsive(UHttpException error)
        {
            FailAllStreams(error);
            Dispose();
        }

        /// <summary>Moves the last inbound activity into the past (tests only: no wall-clock waits).</summary>
        internal void BackdateInboundActivityForTest(TimeSpan by) => _liveness.BackdateInboundActivityForTest(by);
    }
}
