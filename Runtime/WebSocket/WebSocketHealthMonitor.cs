using System;

namespace TurboHTTP.WebSocket
{
    /// <summary>Connection quality derived from keep-alive round-trip time measurements.</summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public enum ConnectionQuality
    {
        /// <summary>Not enough measurements yet.</summary>
        Unknown = 0,
        /// <summary>Excellent.</summary>
        Excellent = 1,
        /// <summary>Good.</summary>
        Good = 2,
        /// <summary>Fair.</summary>
        Fair = 3,
        /// <summary>Poor.</summary>
        Poor = 4,
        /// <summary>Critical.</summary>
        Critical = 5
    }

    /// <summary>Point-in-time connection health: round-trip times, throughput and the derived quality.</summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public readonly struct WebSocketHealthSnapshot
    {
        /// <summary>Snapshot with no measurements.</summary>
        public static readonly WebSocketHealthSnapshot Unknown = new WebSocketHealthSnapshot(
            currentRtt: TimeSpan.Zero,
            averageRtt: TimeSpan.Zero,
            rttJitter: TimeSpan.Zero,
            recentThroughput: 0d,
            quality: ConnectionQuality.Unknown);

        /// <summary>Creates a snapshot.</summary>
        public WebSocketHealthSnapshot(
            TimeSpan currentRtt,
            TimeSpan averageRtt,
            TimeSpan rttJitter,
            double recentThroughput,
            ConnectionQuality quality)
        {
            CurrentRtt = currentRtt;
            AverageRtt = averageRtt;
            RttJitter = rttJitter;
            RecentThroughput = recentThroughput;
            Quality = quality;
        }

        /// <summary>Most recent ping/pong round-trip time.</summary>
        public TimeSpan CurrentRtt { get; }

        /// <summary>Average round-trip time over the recent sample window.</summary>
        public TimeSpan AverageRtt { get; }

        /// <summary>Standard deviation of the recent round-trip times.</summary>
        public TimeSpan RttJitter { get; }

        /// <summary>Bytes per second, sent plus received, since the previous metrics sample.</summary>
        public double RecentThroughput { get; }

        /// <summary>Quality derived from the round-trip measurements.</summary>
        public ConnectionQuality Quality { get; }
    }

    internal sealed class WebSocketHealthMonitor
    {
        private static readonly double StopwatchFrequency = System.Diagnostics.Stopwatch.Frequency;

        private readonly object _gate = new object();
        private readonly TimeSpan[] _rttWindow = new TimeSpan[10];

        private int _rttWindowCount;
        private int _rttWindowWriteIndex;
        private int _baselineSampleCount;

        private TimeSpan _baselineRtt;
        private TimeSpan _currentRtt;
        private TimeSpan _averageRtt;
        private TimeSpan _rttJitter;
        private ConnectionQuality _quality = ConnectionQuality.Unknown;

        private long _lastThroughputBytesTotal;
        private long _lastThroughputStopwatchTimestamp;
        private double _recentThroughput;

        public event Action<ConnectionQuality> OnQualityChanged;

        public void RecordMetricsSnapshot(WebSocketMetrics metrics)
        {
            ConnectionQuality? changedQuality = null;

            lock (_gate)
            {
                UpdateThroughput(metrics);
                changedQuality = UpdateQuality_NoLock(metrics);
            }

            if (changedQuality.HasValue)
                OnQualityChanged?.Invoke(changedQuality.Value);
        }

        public void RecordRttSample(TimeSpan rtt, WebSocketMetrics metrics)
        {
            if (rtt < TimeSpan.Zero)
                rtt = TimeSpan.Zero;

            ConnectionQuality? changedQuality = null;

            lock (_gate)
            {
                _currentRtt = rtt;
                _rttWindow[_rttWindowWriteIndex] = rtt;
                _rttWindowWriteIndex = (_rttWindowWriteIndex + 1) % _rttWindow.Length;
                if (_rttWindowCount < _rttWindow.Length)
                    _rttWindowCount++;

                RecomputeRttStatistics_NoLock();
                if (_baselineSampleCount < 3)
                {
                    _baselineSampleCount++;
                    if (_baselineSampleCount == 1)
                    {
                        _baselineRtt = rtt;
                    }
                    else
                    {
                        double combinedTicks =
                            ((double)_baselineRtt.Ticks * (_baselineSampleCount - 1)) + rtt.Ticks;
                        _baselineRtt = TicksToTimeSpan(combinedTicks / _baselineSampleCount);
                    }
                }

                changedQuality = UpdateQuality_NoLock(metrics);
            }

            if (changedQuality.HasValue)
                OnQualityChanged?.Invoke(changedQuality.Value);
        }

        public WebSocketHealthSnapshot GetSnapshot()
        {
            lock (_gate)
            {
                return new WebSocketHealthSnapshot(
                    _currentRtt,
                    _averageRtt,
                    _rttJitter,
                    _recentThroughput,
                    _quality);
            }
        }

        private void UpdateThroughput(WebSocketMetrics metrics)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long totalBytes = unchecked(metrics.BytesSent + metrics.BytesReceived);

            if (_lastThroughputStopwatchTimestamp > 0)
            {
                long deltaTicks = now - _lastThroughputStopwatchTimestamp;
                if (deltaTicks > 0)
                {
                    long deltaBytes = totalBytes - _lastThroughputBytesTotal;
                    if (deltaBytes < 0)
                        deltaBytes = 0;

                    double seconds = deltaTicks / StopwatchFrequency;
                    if (seconds > 0)
                        _recentThroughput = deltaBytes / seconds;
                }
            }

            _lastThroughputBytesTotal = totalBytes;
            _lastThroughputStopwatchTimestamp = now;
        }

        private void RecomputeRttStatistics_NoLock()
        {
            if (_rttWindowCount == 0)
            {
                _averageRtt = TimeSpan.Zero;
                _rttJitter = TimeSpan.Zero;
                return;
            }

            // Computed in TimeSpan ticks: TimeSpan.FromMilliseconds(double) rounds to whole milliseconds on
            // Unity's Mono runtime, which would report sub-millisecond loopback RTTs as zero (#1557).
            double sumTicks = 0d;
            for (int i = 0; i < _rttWindowCount; i++)
                sumTicks += _rttWindow[i].Ticks;

            double meanTicks = sumTicks / _rttWindowCount;
            _averageRtt = TicksToTimeSpan(meanTicks);

            double varianceSum = 0d;
            for (int i = 0; i < _rttWindowCount; i++)
            {
                double delta = _rttWindow[i].Ticks - meanTicks;
                varianceSum += delta * delta;
            }

            _rttJitter = TicksToTimeSpan(Math.Sqrt(varianceSum / _rttWindowCount));
        }

        /// <summary>
        /// Converts a computed tick count to a <see cref="TimeSpan"/> at tick precision on every runtime (zero for
        /// zero, less or NaN, <see cref="TimeSpan.MaxValue"/> past its range).
        /// </summary>
        internal static TimeSpan TicksToTimeSpan(double ticks)
        {
            if (!(ticks > 0d))
                return TimeSpan.Zero;

            if (ticks >= long.MaxValue)
                return TimeSpan.MaxValue;

            return TimeSpan.FromTicks((long)ticks);
        }

        private ConnectionQuality? UpdateQuality_NoLock(WebSocketMetrics metrics)
        {
            var nextQuality = ComputeQuality_NoLock(metrics);
            if (nextQuality == _quality)
                return null;

            _quality = nextQuality;
            return nextQuality;
        }

        private ConnectionQuality ComputeQuality_NoLock(WebSocketMetrics metrics)
        {
            if (_baselineSampleCount < 3)
                return ConnectionQuality.Unknown;

            double baselineMs = Math.Max(1d, _baselineRtt.TotalMilliseconds);
            double avgMs = Math.Max(1d, _averageRtt.TotalMilliseconds);
            double rttRatio = avgMs / baselineMs;
            double rttScore = Clamp01(1d / rttRatio);

            long pings = metrics.PingsSent;
            long pongs = metrics.PongsReceived;
            double lossRate = pings <= 0
                ? 0d
                : Clamp01((double)Math.Max(0L, pings - pongs) / pings);

            double qualityScore = (0.6d * rttScore) + (0.4d * (1d - lossRate));

            if (qualityScore >= 0.9d) return ConnectionQuality.Excellent;
            if (qualityScore >= 0.7d) return ConnectionQuality.Good;
            if (qualityScore >= 0.5d) return ConnectionQuality.Fair;
            if (qualityScore >= 0.3d) return ConnectionQuality.Poor;
            return ConnectionQuality.Critical;
        }

        private static double Clamp01(double value)
        {
            if (value < 0d)
                return 0d;
            if (value > 1d)
                return 1d;
            return value;
        }
    }
}
