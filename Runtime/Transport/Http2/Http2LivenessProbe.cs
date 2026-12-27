using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Http2
{
    using LivenessCycleResult = Http2Connection.LivenessCycleResult;

    /// <summary>
    /// The PING liveness probe (RFC 9113 Section 6.7): sends a PING and decides from its ACK, or from any other
    /// inbound frame, whether the peer still answers. Each PING carries a unique non-zero payload; the read loop
    /// clears the outstanding one when the ACK echoes it.
    /// The read loop counts every inbound frame: a probe whose ACK is late but that saw frames arrive meanwhile
    /// (the ACK queued behind DATA or behind our own upload on a slow link) does not declare the connection dead.
    /// One PING is outstanding at a time: the keep-alive loop and the idle-reuse probe share the probe in flight,
    /// so concurrent callers never overwrite each other's payload and a burst of requests on an idle connection
    /// sends one PING, not one each. When to probe is the connection's decision; the probe holds no lock. The
    /// owner of every field is stated at the field.
    /// </summary>
    internal sealed partial class Http2LivenessProbe
    {
        /// <summary>What the probe needs from its connection.</summary>
        internal interface IHost
        {
            /// <summary>
            /// Cancelled when the connection closes. Throws <see cref="ObjectDisposedException"/> once the
            /// connection released its resources.
            /// </summary>
            CancellationToken ConnectionToken { get; }

            /// <summary>Writes a PING with <paramref name="payload"/>; ends early when the connection closes.</summary>
            Task SendPingAsync(long payload);

            /// <summary>Fails the open streams with <paramref name="error"/> and closes the connection.</summary>
            void CloseUnresponsive(UHttpException error);
        }

        // Set once in the constructor.
        private readonly IHost _host;
        private readonly TimeSpan _timeout;
        // Idle-reuse probe (Http2Options.ReuseProbeIdleThreshold: on by default on iOS/Android players only, #717;
        // off when 0), in Stopwatch ticks.
        private readonly long _reuseIdleTicks;

        // Interlocked only (longs: 32-bit IL2CPP). The probe in flight sets the outstanding payload; the read loop
        // (ACK) and that probe (deadline) race to clear it, and the one that does decides the result.
        private long _pingPayloadCounter;
        private long _outstandingPingPayload;

        // Volatile: published by the probe in flight before its payload, read by the read loop.
        private TaskCompletionSource<bool> _pingAckSignal;

        // Written by the read loop (Interlocked), read by the probe in flight (Volatile).
        private int _inboundFrameCount;

        // The probe in flight or the last one: replaced by Interlocked.CompareExchange, read with Volatile.
        private Task<LivenessCycleResult> _activeProbe;

        // Stopwatch timestamp, Interlocked only (a long): written by the read loop on every inbound frame while
        // the idle-reuse probe is on.
        private long _lastInboundTimestamp = Stopwatch.GetTimestamp();

        /// <param name="timeout">How long a PING may stay without an answer.</param>
        /// <param name="reuseProbeIdleThreshold">Idle time after which reuse needs a probe; zero: never.</param>
        /// <param name="host">The connection.</param>
        internal Http2LivenessProbe(TimeSpan timeout, TimeSpan reuseProbeIdleThreshold, IHost host)
        {
            _timeout = timeout;
            _reuseIdleTicks = Http2MonotonicClock.ToTimestampTicks(reuseProbeIdleThreshold);
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        /// <summary>Read loop: any inbound frame proves the peer is alive (see <see cref="ProbeAsync"/>).</summary>
        internal void OnFrameReceived()
        {
            Interlocked.Increment(ref _inboundFrameCount);
            if (_reuseIdleTicks != 0)
                Interlocked.Exchange(ref _lastInboundTimestamp, Stopwatch.GetTimestamp());
        }

        /// <summary>Read loop: a PING ACK completes the probe whose payload it echoes.</summary>
        internal void OnPingAck(byte[] payload)
        {
            long value = 0;
            for (int i = 0; i < 8; i++)
                value = (value << 8) | payload[i];

            if (value != 0 && Interlocked.CompareExchange(ref _outstandingPingPayload, 0, value) == value)
                Volatile.Read(ref _pingAckSignal)?.TrySetResult(true);
        }

        /// <summary>
        /// True when the idle-reuse probe is on and no frame arrived for its threshold: the next request calls
        /// <see cref="ProbeBeforeReuseAsync"/> first.
        /// </summary>
        internal bool IsDueBeforeReuse =>
            _reuseIdleTicks != 0 &&
            Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastInboundTimestamp) >= _reuseIdleTicks;

        /// <summary>Moves the last inbound activity into the past (tests only: no wall-clock waits).</summary>
        internal void BackdateInboundActivityForTest(TimeSpan by) =>
            Interlocked.Add(ref _lastInboundTimestamp, -Http2MonotonicClock.ToTimestampTicks(by));

        /// <summary>
        /// One probe, shared with whoever else probes now: sends a PING and waits up to the PING timeout for its
        /// ACK. Without an ACK, and without any other inbound frame since the PING was sent, the connection is
        /// presumed dead and <see cref="IHost.CloseUnresponsive"/> is called before the result is known. Cancelled
        /// when the connection closes; <paramref name="ct"/> ends only this caller's wait.
        /// </summary>
        internal Task<LivenessCycleResult> ProbeAsync(CancellationToken ct)
        {
            var probe = GetOrStartProbe();
            var wait = AwaitProbeAsync(probe, ct);
            TraceWaiter(probe, ct, wait);
            return wait;
        }

        /// <summary>
        /// Idle-reuse probe: one PING before a request reuses a connection that received no frame for
        /// the configured threshold. Returns when the peer answered (ACK or any other frame). Throws a
        /// not-processed <see cref="Http2RetryableRequestException"/> when the probe timed out or the
        /// connection closed meanwhile; the connection is then disposed and nothing was sent for the
        /// request, so the transport replays it on a fresh connection.
        /// </summary>
        internal async Task ProbeBeforeReuseAsync(CancellationToken ct)
        {
            LivenessCycleResult result;
            try
            {
                result = await ProbeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The probe was cancelled by the connection token: the connection closed meanwhile.
                result = LivenessCycleResult.TimedOut;
            }

            if (result == LivenessCycleResult.TimedOut)
            {
                throw new Http2RetryableRequestException(
                    new UHttpError(
                        UHttpErrorType.NetworkError,
                        "HTTP/2 idle connection did not answer its reuse PING; the request was not sent"),
                    requestNotProcessed: true,
                    requestBodyUnused: true);
            }
        }

        /// <summary>
        /// The PING probe in flight, or a new one. The probe runs under the connection token, not a
        /// caller's, because several callers may share it; it always completes its task (result,
        /// or cancelled when the connection closes), which is its owner.
        /// </summary>
        private Task<LivenessCycleResult> GetOrStartProbe()
        {
            while (true)
            {
                var current = Volatile.Read(ref _activeProbe);
                if (current != null && !current.IsCompleted)
                    return current;

                var source = new TaskCompletionSource<LivenessCycleResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                if (Interlocked.CompareExchange(ref _activeProbe, source.Task, current) != current)
                    continue;

                _ = RunProbeIntoAsync(source);
                return source.Task;
            }
        }

        private async Task RunProbeIntoAsync(TaskCompletionSource<LivenessCycleResult> source)
        {
            try
            {
                source.TrySetResult(await RunProbeAsync(_host.ConnectionToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                source.TrySetCanceled();
            }
            catch (ObjectDisposedException)
            {
                source.TrySetCanceled();
            }
            catch (Exception ex)
            {
                source.TrySetException(ex);
            }
        }

        /// <summary>Waits for a shared probe, giving up (only this caller) when <paramref name="ct"/> fires.</summary>
        private static async Task<LivenessCycleResult> AwaitProbeAsync(
            Task<LivenessCycleResult> probe,
            CancellationToken ct)
        {
            if (!probe.IsCompleted && ct.CanBeCanceled)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (ct.Register(
                           state =>
                           {
                               TraceWaitCallback(state, ends: false);
                               ((TaskCompletionSource<bool>)state).TrySetResult(true);
                               TraceWaitCallback(state, ends: true);
                           },
                           cancelled,
                           useSynchronizationContext: false))
                {
                    var first = Task.WhenAny(probe, cancelled.Task);
                    TraceWait(probe, ct, "waits for the probe or its token", first, cancelled);
                    var ended = await first.ConfigureAwait(false);
                    TraceWait(probe, ct, "was resumed and disposes its token registration");
                    if (ended != probe)
                        ct.ThrowIfCancellationRequested();
                }
            }

            TraceWait(probe, ct, "waits for the probe", probe);
            var result = await probe.ConfigureAwait(false);
            TraceWait(probe, ct, "has the result of the probe");
            return result;
        }

        private async Task<LivenessCycleResult> RunProbeAsync(CancellationToken ct)
        {
            long payload = Interlocked.Increment(ref _pingPayloadCounter);
            int framesBeforePing = Volatile.Read(ref _inboundFrameCount);
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _pingAckSignal, ack);
            Interlocked.Exchange(ref _outstandingPingPayload, payload);

            Task send = null;
            try
            {
                using (var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct
#if UNITY_INCLUDE_TESTS
                    .EnclosedBy(_deadlineCallback)
#endif
                    ))
                {
                    // The deadline starts before the write: a peer that stopped reading can block the
                    // write itself once the socket buffers are full.
                    var deadline = Task.Delay(_timeout, deadlineCts.Token);
                    send = _host.SendPingAsync(payload);
                    var first = await Task.WhenAny(ack.Task, deadline).ConfigureAwait(false);
                    deadlineCts.Cancel();
                    if (first == ack.Task)
                        return LivenessCycleResult.Acknowledged;
                }

                ct.ThrowIfCancellationRequested();
                if (Interlocked.CompareExchange(ref _outstandingPingPayload, 0, payload) != payload)
                    return LivenessCycleResult.Acknowledged; // the ACK raced the deadline

                // Frames kept arriving: the peer is alive and the ACK is only delayed behind them. The
                // outstanding payload is cleared above, so a late ACK is ignored; the next cycle re-probes.
                if (Volatile.Read(ref _inboundFrameCount) != framesBeforePing)
                    return LivenessCycleResult.PeerActive;

                var error = new UHttpException(new UHttpError(
                    UHttpErrorType.NetworkError,
                    $"HTTP/2 connection presumed dead: no PING ACK within {(long)_timeout.TotalMilliseconds} ms"));
                _host.CloseUnresponsive(error);
                return LivenessCycleResult.TimedOut;
            }
            finally
            {
                if (send != null)
                {
                    try
                    {
                        // Completes promptly: written (ACK seen) or aborted by the connection token.
                        await send.ConfigureAwait(false);
                    }
                    catch
                    {
                        // The connection is failing; the read loop or the timeout reports it.
                    }
                }
            }
        }
    }
}
