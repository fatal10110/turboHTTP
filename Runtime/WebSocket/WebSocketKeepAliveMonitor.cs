#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// The timers of a <see cref="WebSocketConnection"/>: the keep-alive Ping with its Pong deadline (RFC 6455 section
    /// 5.5.2) and the idle timeout. It owns the activity, Ping and Pong timestamps they are measured from; the
    /// send and receive paths report to it, and it ends a dead connection through the close coordinator.
    /// </summary>
    internal sealed class WebSocketKeepAliveMonitor
    {
        private const string IdleTimeoutCloseReason = "Idle timeout";

        // Stopwatch timestamp of the last application resume the platform layer reported (#1132). Process
        // wide: a suspension freezes every connection. Interlocked written and read (64-bit, 32-bit IL2CPP).
        private static long s_applicationResumedTimestamp;

        private readonly WebSocketConnection _connection;
        private readonly WebSocketSendPipeline _sendPipeline;
        private readonly WebSocketCloseCoordinator _close;

        // Set once by Open, before the connection leaves Connecting. The monitor only reads the reader's timestamp of
        // the last bytes received; the receive loop owns the reader.
        private WebSocketConnectionOptions _options;
        private WebSocketFrameReader _frameReader;

        // The timer source and the task of both loops. Start publishes them, the task before the source; whoever
        // exchanges the source out (StopTimers) cancels and disposes it. Interlocked/Volatile owned.
        private CancellationTokenSource _timerCts;
        private Task _timerTask;

        // Interlocked owned: written by senders and the receive loop (TouchActivity), read by the timer loops and,
        // for LastActivityUtc, by user threads.
        private long _lastActivityStopwatchTimestamp;
        private long _lastActivityUtcTicks;
        private long _lastApplicationMessageStopwatchTimestamp;

        // Interlocked owned: written by the receive loop, read by the keep-alive loop.
        private long _lastPongTimestamp;

        // The last keep-alive Ping (counter and send timestamp), published before its write so a Pong that
        // arrives at once is matched (#1130). Written by the keep-alive loop, read by the receive loop; Volatile.
        private KeepAlivePing _lastPing;

        // Interlocked owned; only the keep-alive loop increments it.
        private long _pingCounter;

        // Interlocked owned: published by the keep-alive loop for one wait, taken by whoever completes it (a Pong on
        // the receive loop, or the finalization) or by the end of that wait.
        private TaskCompletionSource<long> _pongWaiter;

        // Receive-loop backpressure (#78): 1 while the read loop waits for space in the receive queue, plus the
        // Stopwatch timestamp of the last time such a wait ended. Written by the receive loop, read by the timer
        // loops; Interlocked/Volatile.
        private int _receiveParked;
        private long _receiveUnparkedTimestamp;

        // Interlocked owned, written by the keep-alive loop; diagnostics and tests only. The suspend row of the player
        // smoke (Tools~/unity/player-smoke) reads the last two and s_applicationResumedTimestamp by reflection.
        private long _backpressureSkips;
        private long _livenessExtensions;
        private long _pongGraceWaits;

        internal WebSocketKeepAliveMonitor(
            WebSocketConnection connection,
            WebSocketSendPipeline sendPipeline,
            WebSocketCloseCoordinator close)
        {
            _connection = connection;
            _sendPipeline = sendPipeline;
            _close = close;
        }

        /// <summary>
        /// Iterations that skipped a ping or forgave a pong timeout because the read loop was parked on the full
        /// receive queue (#78).
        /// </summary>
        internal long BackpressureSkips => Interlocked.Read(ref _backpressureSkips);

        /// <summary>Windows extended because the peer sent bytes or the application resumed (#1131, #1132).</summary>
        internal long LivenessExtensions => Interlocked.Read(ref _livenessExtensions);

        /// <summary>Timeouts that entered the grace re-check before declaring the peer dead (#1132).</summary>
        internal long PongGraceWaits => Interlocked.Read(ref _pongGraceWaits);

        /// <summary>UTC ticks of the last activity; zero before the connection opened.</summary>
        internal long LastActivityUtcTicks => Volatile.Read(ref _lastActivityUtcTicks);

        internal bool IsReceiveParked => Volatile.Read(ref _receiveParked) != 0;

        /// <summary>True while a timer source is published and not yet released (#1138).</summary>
        internal bool TimerSourceHeld => Volatile.Read(ref _timerCts) != null;

        internal static long ApplicationResumedTimestamp => Interlocked.Read(ref s_applicationResumedTimestamp);

        /// <summary>See <see cref="WebSocketConnection.NotifyApplicationResumed"/>.</summary>
        internal static void NotifyApplicationResumed()
        {
            Interlocked.Exchange(ref s_applicationResumedTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        /// <summary>Called once by ConnectAsync, before the connection is Open: the timers count from here.</summary>
        internal void Open(WebSocketConnectionOptions options, WebSocketFrameReader frameReader)
        {
            _options = options;
            _frameReader = frameReader;
            TouchActivity(applicationMessage: false);
            Interlocked.Exchange(ref _lastPongTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        /// <summary>
        /// Starts the timer loops the options ask for. Called once by ConnectAsync, after the receive loop started.
        /// </summary>
        internal void Start(CancellationToken lifecycleToken)
        {
            // The idle timer runs on its own, so IdleTimeout holds with PingInterval zero (#1137). Both
            // timer loops share _timerCts; FinalizeClose cancels it and disposes it once both ended.
            bool keepAlive = _options.PingInterval > TimeSpan.Zero;
            bool idleTimeout = _options.IdleTimeout > TimeSpan.Zero;

            // #1138: no timers for a connection the receive loop already finalized. Otherwise the source is built and
            // used through a local (FinalizeClose may clear the field at any time), the task is published
            // before the source, and finalization is re-checked after publishing: a close that ran in
            // between (FinalizeClose found no source) leaves no undisposed source behind.
            if ((!keepAlive && !idleTimeout) || _close.IsFinalized)
                return;

            var timerCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleToken);
            var timerToken = timerCts.Token;
            var keepAliveTask = keepAlive ? RunKeepAliveLoopAsync(timerToken) : null;
            var idleTask = idleTimeout ? RunIdleTimeoutLoopAsync(timerToken) : null;
            var timerTask = keepAliveTask == null ? idleTask
                : idleTask == null ? keepAliveTask
                : Task.WhenAll(keepAliveTask, idleTask);
            Volatile.Write(ref _timerTask, timerTask);
            Interlocked.Exchange(ref _timerCts, timerCts);
            if (_close.IsFinalized)
                StopTimers();
        }

        /// <summary>
        /// Cancels the timer loops; their source is disposed once both ended. Called by the finalization, and by
        /// <see cref="Start"/> when that ran before the source was published.
        /// </summary>
        internal void StopTimers()
        {
            // #1138: the source is taken before its owner task is read. Start publishes the task before the
            // source, so a source taken here comes with its task.
            WebSocketConnection.CancelAndDisposeAfterTaskCompletion(
                Interlocked.Exchange(ref _timerCts, null),
                Volatile.Read(ref _timerTask));
        }

        /// <summary>Releases a wait for a Pong; called by the finalization after the loops were canceled.</summary>
        internal void CancelPongWait()
        {
            Interlocked.Exchange(ref _pongWaiter, null)?.TrySetCanceled();
        }

        internal void TouchActivity(bool applicationMessage)
        {
            long nowStopwatch = System.Diagnostics.Stopwatch.GetTimestamp();
            long nowUtcTicks = DateTimeOffset.UtcNow.UtcTicks;

            Interlocked.Exchange(ref _lastActivityStopwatchTimestamp, nowStopwatch);
            Interlocked.Exchange(ref _lastActivityUtcTicks, nowUtcTicks);

            if (applicationMessage || Volatile.Read(ref _lastApplicationMessageStopwatchTimestamp) == 0)
                Interlocked.Exchange(ref _lastApplicationMessageStopwatchTimestamp, nowStopwatch);
        }

        /// <summary>The receive loop stopped reading: it waits for the application to drain the receive queue (#78).</summary>
        internal void OnReceiveParked()
        {
            Interlocked.Exchange(ref _receiveParked, 1);
        }

        internal void OnReceiveUnparked()
        {
            Interlocked.Exchange(ref _receiveUnparkedTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
            Interlocked.Exchange(ref _receiveParked, 0);
        }

        /// <summary>Records a Pong on the receive loop and releases the keep-alive loop waiting for it.</summary>
        internal void OnPong(ReadOnlyMemory<byte> payload)
        {
            // #1130: the Ping this Pong may answer is read before the Pong is published (_lastPongTimestamp,
            // _pongWaiter): the keep-alive loop publishes its next Ping only after it saw this Pong, so a
            // timely echo is always matched against its own Ping, however late this thread runs on.
            var lastPing = Volatile.Read(ref _lastPing);
            long pongTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _lastPongTimestamp, pongTimestamp);
            // RFC 6455 section 5.5.3: a Pong echoes its Ping's payload, here the 8-byte keep-alive counter.
            bool hasPongCounter = payload.Length == 8;
            long pongCounter = hasPongCounter
                ? unchecked((long)BinaryPrimitives.ReadUInt64BigEndian(payload.Span))
                : 0;

            Interlocked.Exchange(ref _pongWaiter, null)?.TrySetResult(pongTimestamp);
            _connection.MetricsCollector?.RecordPongReceived();

            // #1126: read once; FinalizeClose (an Abort on another thread) clears the field.
            // #1130: an RTT sample only for the Pong that echoes the last Ping's counter, against that Ping's
            // timestamp; an unsolicited Pong or a stale echo is no measurement.
            var healthMonitor = _connection.HealthMonitor;
            if (healthMonitor != null &&
                hasPongCounter &&
                lastPing != null &&
                lastPing.Counter == pongCounter &&
                pongTimestamp >= lastPing.Timestamp)
            {
                var rtt = ElapsedBetweenStopwatch(lastPing.Timestamp, pongTimestamp);
                healthMonitor.RecordRttSample(rtt);
            }
        }

        private bool ReceiveLoopParkedSince(long timestamp)
        {
            return Volatile.Read(ref _receiveParked) != 0 ||
                Volatile.Read(ref _receiveUnparkedTimestamp) >= timestamp;
        }

        /// <summary>
        /// Enforces <see cref="WebSocketConnectionOptions.IdleTimeout"/> on its own timer, whatever PingInterval is
        /// (#1137). Once no application message was sent or received for the timeout, a Close frame with 1001
        /// (Going Away) is sent and the connection is finalized with <see cref="WebSocketError.ConnectionClosed"/>;
        /// a Close that cannot be written within CloseHandshakeTimeout falls back to an abort.
        /// </summary>
        private async Task RunIdleTimeoutLoopAsync(CancellationToken ct)
        {
            var idleTimeout = _options.IdleTimeout;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var idleFor = ElapsedSinceStopwatch(
                        Volatile.Read(ref _lastApplicationMessageStopwatchTimestamp));
                    if (idleFor < idleTimeout)
                    {
                        await Task.Delay(ClampTimerDelay(idleTimeout - idleFor), ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_connection.State != WebSocketState.Open)
                        break;

                    if (Volatile.Read(ref _receiveParked) != 0)
                    {
                        // Received messages wait for the application to read them: the connection is in use.
                        await Task.Delay(ClampTimerDelay(idleTimeout), ct).ConfigureAwait(false);
                        continue;
                    }

                    var idleError = new WebSocketException(
                        WebSocketError.ConnectionClosed,
                        "WebSocket idle timeout elapsed.",
                        null,
                        WebSocketCloseCode.GoingAway,
                        IdleTimeoutCloseReason);

                    await _close.SendCloseAndFinalizeAsync(
                        new WebSocketCloseStatus(WebSocketCloseCode.GoingAway, IdleTimeoutCloseReason),
                        idleError,
                        ct).ConfigureAwait(false);
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                var wsEx = ex as WebSocketException ??
                    new WebSocketException(WebSocketError.ConnectionClosed, ex.Message, ex);

                _close.FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
            }
        }

        // Task.Delay rejects delays above int.MaxValue milliseconds (about 24.8 days).
        private static TimeSpan ClampTimerDelay(TimeSpan delay)
        {
            return delay.TotalMilliseconds > int.MaxValue
                ? TimeSpan.FromMilliseconds(int.MaxValue)
                : delay;
        }

        private async Task RunKeepAliveLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var dueIn = _options.PingInterval - ElapsedSinceStopwatch(
                        Volatile.Read(ref _lastActivityStopwatchTimestamp));
                    if (dueIn > TimeSpan.Zero)
                        await Task.Delay(dueIn, ct).ConfigureAwait(false);

                    if (_connection.State != WebSocketState.Open)
                        break;

                    if (Volatile.Read(ref _receiveParked) != 0)
                    {
                        // The application is applying backpressure; a pong could not be read anyway.
                        Interlocked.Increment(ref _backpressureSkips);
                        await Task.Delay(_options.PingInterval, ct).ConfigureAwait(false);
                        continue;
                    }

                    long pingCounter = Interlocked.Increment(ref _pingCounter);
                    long pingTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

                    // #1130: published before the write, so a Pong that arrives while the write (or anything
                    // after it) is still running is matched to this Ping.
                    var ping = new KeepAlivePing(pingCounter, pingTimestamp);
                    Volatile.Write(ref _lastPing, ping);

                    bool pingWritten = false;
                    byte[] pingPayload = ByteArrayPool.Rent(8);
                    try
                    {
                        BinaryPrimitives.WriteUInt64BigEndian(
                            new Span<byte>(pingPayload, 0, 8),
                            unchecked((ulong)pingCounter));

                        try
                        {
                            pingWritten = await WriteKeepAlivePingAsync(
                                new ReadOnlyMemory<byte>(pingPayload, 0, 8),
                                pingTimestamp,
                                ct).ConfigureAwait(false);

                            if (pingWritten)
                                _connection.MetricsCollector?.RecordPingSent();
                        }
                        catch (Exception ex) when (
                            (ex is InvalidOperationException || ex is WebSocketException) &&
                            _connection.State != WebSocketState.Open)
                        {
                            // Closing or closed meanwhile: not a keep-alive failure.
                            break;
                        }
                    }
                    finally
                    {
                        // WriteKeepAlivePingAsync returns only once the write ended, so the payload is free.
                        ByteArrayPool.Return(pingPayload);

                        // A Ping that was never written gets no Pong: withdraw it unless a newer one replaced it.
                        if (!pingWritten)
                            Interlocked.CompareExchange(ref _lastPing, null, ping);
                    }

                    if (!pingWritten)
                        break;

                    // #1118: diagnostics are raised after the write's try blocks, never inside them.
                    _connection.TryPublishMetricsUpdate();

                    bool gotPong = await WaitForPeerLivenessAsync(pingTimestamp, ct).ConfigureAwait(false);
                    if (!gotPong)
                    {
                        if (ReceiveLoopParkedSince(pingTimestamp))
                        {
                            // The pong may sit unread behind backpressured data: not evidence of a dead peer.
                            Interlocked.Increment(ref _backpressureSkips);
                            continue;
                        }

                        var timeoutEx = new WebSocketException(
                            WebSocketError.PongTimeout,
                            "Pong timeout elapsed.");

                        _close.FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), timeoutEx);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                var wsEx = ex as WebSocketException ??
                    new WebSocketException(WebSocketError.PongTimeout, ex.Message, ex);

                _close.FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
            }
        }

        /// <summary>
        /// Writes the keep-alive Ping, bounded by PongTimeout (#1129): a Ping that cannot reach the wire within
        /// PongTimeout (the frame lock is held by a data write stalled on TCP backpressure, or the Ping write
        /// itself stalls) means the peer is not reading, so the connection is finalized with PongTimeout.
        /// Disposing the stream there faults the stalled write, which releases the frame lock and fails the
        /// stalled send. Returns false when the connection was finalized; it returns only after the write
        /// ended, so the caller may return the payload buffer.
        /// </summary>
        private async Task<bool> WriteKeepAlivePingAsync(ReadOnlyMemory<byte> payload, long pingTimestamp, CancellationToken ct)
        {
            var writeTask = _sendPipeline.SendControlFrameAsync(
                WebSocketOpcode.Ping,
                payload,
                allowClosingState: false,
                ct);

            var timeout = _options.PongTimeout;
            if (timeout > TimeSpan.Zero && !writeTask.IsCompleted)
            {
                long windowStart = pingTimestamp;
                while (!await WebSocketConnection.CompletesWithinAsync(writeTask, timeout, ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested)
                        break;

                    // A suspension during the window froze the write, not the peer: restart the deadline (#1132).
                    if (ApplicationResumedSince(windowStart))
                    {
                        windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        Interlocked.Increment(ref _livenessExtensions);
                        continue;
                    }

                    // Grace re-check (#1132): after a resume the expired timer can run before the write completion.
                    Interlocked.Increment(ref _pongGraceWaits);
                    if (await WebSocketConnection.CompletesWithinAsync(writeTask, GetKeepAliveGracePeriod(), ct).ConfigureAwait(false))
                        break;

                    if (ApplicationResumedSince(windowStart))
                    {
                        windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        Interlocked.Increment(ref _livenessExtensions);
                        continue;
                    }

                    if (ct.IsCancellationRequested)
                        break;

                    _close.FinalizeClose(
                        new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure),
                        new WebSocketException(
                            WebSocketError.PongTimeout,
                            "Keep-alive ping could not be written within the pong timeout; the peer is not reading."));

                    try
                    {
                        // The disposed stream faults the stalled write; observe it before the buffer is returned.
                        await writeTask.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The connection is already finalized with PongTimeout.
                    }

                    return false;
                }
            }

            await writeTask.ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Waits for the Pong to a keep-alive Ping (RFC 6455 5.5.2). Any bytes read from the peer during a
        /// PongTimeout window count as liveness and extend the wait by another window (#1131): a Pong cannot
        /// interleave a frame in transit (5.4 interleaves control frames only between frames), so a large frame
        /// arriving over a slow link delays it. An application resume during a window restarts it, and a window
        /// that elapsed silently gets a bounded grace re-check before the peer is declared dead (#1132). A
        /// silent peer still ends after PongTimeout plus the grace period.
        /// </summary>
        private async Task<bool> WaitForPeerLivenessAsync(long pingTimestamp, CancellationToken ct)
        {
            var timeout = _options.PongTimeout;
            long windowStart = pingTimestamp;
            while (true)
            {
                if (await WaitForPongAfterAsync(pingTimestamp, timeout, ct).ConfigureAwait(false))
                    return true;

                // Shutdown is not a pong timeout: the caller's cancellation handler ends the loop.
                ct.ThrowIfCancellationRequested();

                if (PeerLivenessSince(windowStart))
                {
                    windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref _livenessExtensions);
                    continue;
                }

                // Local backpressure: the caller forgives it without a grace wait.
                if (ReceiveLoopParkedSince(pingTimestamp))
                    return false;

                // WaitForPongAfterAsync treats a zero timeout as "pong checking disabled": skip a zero grace.
                Interlocked.Increment(ref _pongGraceWaits);
                var grace = GetKeepAliveGracePeriod();
                if (grace > TimeSpan.Zero &&
                    await WaitForPongAfterAsync(pingTimestamp, grace, ct).ConfigureAwait(false))
                {
                    return true;
                }

                ct.ThrowIfCancellationRequested();
                if (!PeerLivenessSince(windowStart))
                    return false;

                windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                Interlocked.Increment(ref _livenessExtensions);
            }
        }

        private bool PeerLivenessSince(long timestamp)
        {
            return _frameReader.LastBytesReceivedTimestamp >= timestamp ||
                ApplicationResumedSince(timestamp);
        }

        private static bool ApplicationResumedSince(long timestamp)
        {
            return Interlocked.Read(ref s_applicationResumedTimestamp) >= timestamp;
        }

        private TimeSpan GetKeepAliveGracePeriod()
        {
            var overridden = _connection.KeepAliveGracePeriodOverride;
            if (overridden.HasValue)
                return overridden.Value;

            var pongTimeout = _options.PongTimeout;
            return pongTimeout < WebSocketConstants.KeepAliveTimeoutGracePeriod
                ? pongTimeout
                : WebSocketConstants.KeepAliveTimeoutGracePeriod;
        }

        private async Task<bool> WaitForPongAfterAsync(long pingTimestamp, TimeSpan timeout, CancellationToken ct)
        {
            if (timeout <= TimeSpan.Zero)
                return true;

            if (Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp)
                return true;

            var waiter = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _pongWaiter, waiter);

            if (Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp)
            {
                Interlocked.CompareExchange(ref _pongWaiter, null, waiter);
                return true;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await WebSocketConnection.AwaitWithCancellation(waiter.Task, timeoutCts.Token).ConfigureAwait(false);
                return Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp;
            }
            finally
            {
                Interlocked.CompareExchange(ref _pongWaiter, null, waiter);
            }
        }

        private static TimeSpan ElapsedSinceStopwatch(long fromTimestamp)
        {
            if (fromTimestamp <= 0)
                return TimeSpan.MaxValue;

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            return WebSocketMetricsCollector.StopwatchDeltaToTimeSpan(now - fromTimestamp);
        }

        private static TimeSpan ElapsedBetweenStopwatch(long startTimestamp, long endTimestamp)
        {
            if (startTimestamp <= 0 || endTimestamp <= startTimestamp)
                return TimeSpan.Zero;

            return WebSocketMetricsCollector.StopwatchDeltaToTimeSpan(endTimestamp - startTimestamp);
        }

        /// <summary>One keep-alive Ping: the counter it carries and its Stopwatch send timestamp (#1130).</summary>
        private sealed class KeepAlivePing
        {
            public KeepAlivePing(long counter, long timestamp)
            {
                Counter = counter;
                Timestamp = timestamp;
            }

            public long Counter { get; }

            public long Timestamp { get; }
        }
    }
}
