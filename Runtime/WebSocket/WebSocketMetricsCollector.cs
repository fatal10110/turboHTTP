using System;

namespace TurboHTTP.WebSocket
{
    internal sealed class WebSocketMetricsCollector
    {
        // TimeSpan ticks per Stopwatch tick. The conversion goes through TimeSpan.FromTicks, which is exact on every
        // runtime: TimeSpan.FromSeconds rounds to whole milliseconds on the .NET Framework class library Unity's Mono
        // and IL2CPP use (#1522), so a sub-millisecond interval or RTT came out as zero there.
        private static readonly double TimeSpanTicksPerStopwatchTick =
            (double)TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency;
        // Lock-based counters avoid torn 64-bit writes/reads on 32-bit IL2CPP targets.
        private readonly object _gate = new object();

        private long _bytesSent;
        private long _bytesReceived;
        private long _messagesSent;
        private long _messagesReceived;
        private long _framesSent;
        private long _framesReceived;
        private long _pingsSent;
        private long _pongsReceived;
        private long _uncompressedBytesSent;
        private long _compressedBytesSent;
        private long _compressedBytesReceived;

        private long _connectedAtStopwatchTimestamp;
        private long _lastActivityStopwatchTimestamp;
        private long _lastPublishStopwatchTimestamp;
        private long _messageEventsSinceLastPublish;

        // Diagnostics and tests only.
        private long _lockedCalls;

        public WebSocketMetricsCollector()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            _connectedAtStopwatchTimestamp = now > 0 ? now - 1 : 0;
            _lastActivityStopwatchTimestamp = now;
            _lastPublishStopwatchTimestamp = now;
        }

        /// <summary>Locked calls so far; tests assert one per message (#1156).</summary>
        internal long LockedCalls
        {
            get
            {
                lock (_gate)
                    return _lockedCalls;
            }
        }

        public void RecordFrameSent(long byteCount)
        {
            lock (_gate)
            {
                _lockedCalls++;
                if (byteCount > 0)
                    _bytesSent += byteCount;

                _framesSent++;
                TouchActivity_NoLock();
            }
        }

        /// <summary>
        /// Counts a received frame that completes no message: a control frame, a fragment before the last, or the
        /// last frame of a message that was rejected (<paramref name="compressedSize"/> is that message's compressed
        /// size, 0 when it was not compressed).
        /// </summary>
        public void RecordFrameReceived(int byteCount, int compressedSize = 0)
        {
            lock (_gate)
            {
                _lockedCalls++;
                AddReceivedFrame_NoLock(byteCount, compressedSize);
                TouchActivity_NoLock();
            }
        }

        /// <summary>
        /// Counts a sent message, all its frames and its compression (sizes are 0 when it was not compressed) in one
        /// locked call with one clock read (#1156).
        /// </summary>
        /// <returns>
        /// True when a snapshot is due. A hint: nothing is reset here, <see cref="TryTakeDueSnapshot"/> decides.
        /// </returns>
        public bool RecordMessageSent(
            int frameCount,
            long byteCount,
            int originalSize,
            int compressedSize,
            int messageInterval,
            TimeSpan minInterval)
        {
            lock (_gate)
            {
                _lockedCalls++;
                if (byteCount > 0)
                    _bytesSent += byteCount;

                if (frameCount > 0)
                    _framesSent += frameCount;

                if (originalSize > 0)
                    _uncompressedBytesSent += originalSize;

                if (compressedSize > 0)
                    _compressedBytesSent += compressedSize;

                _messagesSent++;
                _messageEventsSinceLastPublish++;
                return IsSnapshotDue_NoLock(messageInterval, minInterval, TouchActivity_NoLock());
            }
        }

        /// <summary>
        /// Counts a received message, its last frame and its compressed size (0 when it was not compressed) in one
        /// locked call with one clock read (#1156).
        /// </summary>
        /// <returns>
        /// True when a snapshot is due. A hint: nothing is reset here, <see cref="TryTakeDueSnapshot"/> decides.
        /// </returns>
        public bool RecordMessageReceived(
            int lastFrameByteCount,
            int compressedSize,
            int messageInterval,
            TimeSpan minInterval)
        {
            lock (_gate)
            {
                _lockedCalls++;
                AddReceivedFrame_NoLock(lastFrameByteCount, compressedSize);
                _messagesReceived++;
                _messageEventsSinceLastPublish++;
                return IsSnapshotDue_NoLock(messageInterval, minInterval, TouchActivity_NoLock());
            }
        }

        public void RecordPingSent()
        {
            lock (_gate)
            {
                _lockedCalls++;
                _pingsSent++;
                TouchActivity_NoLock();
            }
        }

        public void RecordPongReceived()
        {
            lock (_gate)
            {
                _lockedCalls++;
                _pongsReceived++;
                TouchActivity_NoLock();
            }
        }

        /// <summary>
        /// Takes a snapshot and restarts both intervals when one of them is reached (0 disables an interval).
        /// </summary>
        public bool TryTakeDueSnapshot(int messageInterval, TimeSpan minInterval, out WebSocketMetrics snapshot)
        {
            lock (_gate)
            {
                _lockedCalls++;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!IsSnapshotDue_NoLock(messageInterval, minInterval, now))
                {
                    snapshot = default;
                    return false;
                }

                _messageEventsSinceLastPublish = 0;
                _lastPublishStopwatchTimestamp = now;
                snapshot = CreateSnapshot_NoLock(now);
                return true;
            }
        }

        public WebSocketMetrics GetSnapshot()
        {
            lock (_gate)
            {
                _lockedCalls++;
                return CreateSnapshot_NoLock(System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }

        private void AddReceivedFrame_NoLock(int byteCount, int compressedSize)
        {
            if (byteCount > 0)
                _bytesReceived += byteCount;

            if (compressedSize > 0)
                _compressedBytesReceived += compressedSize;

            _framesReceived++;
        }

        private bool IsSnapshotDue_NoLock(int messageInterval, TimeSpan minInterval, long now)
        {
            if (messageInterval > 0 && _messageEventsSinceLastPublish >= messageInterval)
                return true;

            return minInterval > TimeSpan.Zero &&
                ElapsedBetween(_lastPublishStopwatchTimestamp, now) >= minInterval;
        }

        private WebSocketMetrics CreateSnapshot_NoLock(long now)
        {
            TimeSpan uptime = ElapsedBetween(_connectedAtStopwatchTimestamp, now);
            if (uptime <= TimeSpan.Zero)
                uptime = TimeSpan.FromTicks(1);

            return new WebSocketMetrics(
                _bytesSent,
                _bytesReceived,
                _messagesSent,
                _messagesReceived,
                _framesSent,
                _framesReceived,
                _pingsSent,
                _pongsReceived,
                _uncompressedBytesSent,
                _compressedBytesSent,
                _compressedBytesReceived,
                uptime,
                ElapsedBetween(_lastActivityStopwatchTimestamp, now));
        }

        private long TouchActivity_NoLock()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            _lastActivityStopwatchTimestamp = now;
            return now;
        }

        private static TimeSpan ElapsedBetween(long fromTimestamp, long now)
        {
            return fromTimestamp <= 0 ? TimeSpan.Zero : StopwatchDeltaToTimeSpan(now - fromTimestamp);
        }

        /// <summary>
        /// Converts a Stopwatch tick delta to a <see cref="TimeSpan"/> at tick precision (zero for a delta of zero
        /// or less, <see cref="TimeSpan.MaxValue"/> past its range). Shared by the connection's RTT and keep-alive
        /// timing.
        /// </summary>
        internal static TimeSpan StopwatchDeltaToTimeSpan(long stopwatchDelta)
        {
            if (stopwatchDelta <= 0)
                return TimeSpan.Zero;

            double ticks = stopwatchDelta * TimeSpanTicksPerStopwatchTick;
            if (ticks >= long.MaxValue)
                return TimeSpan.MaxValue;

            return TimeSpan.FromTicks((long)ticks);
        }
    }
}
