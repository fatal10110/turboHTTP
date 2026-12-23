using System;

namespace TurboHTTP.WebSocket
{
    /// <summary>Quality of the link to the peer, derived from keep-alive round-trip time measurements.</summary>
    /// <remarks>
    /// <para>The average and the jitter (<see cref="WebSocketHealthSnapshot.AverageRtt"/>,
    /// <see cref="WebSocketHealthSnapshot.RttJitter"/>) of the last 10 round trips are each placed in an absolute band
    /// of <see cref="WebSocketConnectionOptions.QualityBands"/>, and the worse of the two is the quality. The trend is
    /// secondary: while the average is at least twice the connection's baseline (the mean of its first 3 round trips)
    /// and at least 50 ms above it, the average counts as one value worse, down to <see cref="Critical"/>, before the
    /// two are compared. The trend never moves the jitter band and never improves the quality. Lost pongs are not
    /// scored: a missed pong ends the connection (<see cref="WebSocketConnectionOptions.PongTimeout"/>), and with that
    /// timeout disabled it only adds no measurement. The limits named below are the defaults.</para>
    /// <para>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</para>
    /// </remarks>
    public enum ConnectionQuality
    {
        /// <summary>
        /// Fewer than 3 round trips measured. One is measured per <see cref="WebSocketConnectionOptions.PingInterval"/>,
        /// so with the default 25 s the first verdict takes about 75 s; with pings disabled it never arrives.
        /// </summary>
        Unknown = 0,
        /// <summary>Average round trip up to 100 ms and jitter up to 50 ms.</summary>
        Excellent = 1,
        /// <summary>Average round trip up to 250 ms and jitter up to 125 ms.</summary>
        Good = 2,
        /// <summary>Average round trip up to 500 ms and jitter up to 250 ms: interactive use notices the delay.</summary>
        Fair = 3,
        /// <summary>Average round trip up to 1 s and jitter up to 500 ms: interactive use suffers.</summary>
        Poor = 4,
        /// <summary>Average round trip above 1 s or jitter above 500 ms: the link is barely usable interactively.</summary>
        Critical = 5
    }

    /// <summary>
    /// Upper limits (inclusive) of the round-trip time and jitter bands behind <see cref="ConnectionQuality"/>. A value
    /// above the Poor limit is <see cref="ConnectionQuality.Critical"/>. Immutable, so one instance can be shared.
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public sealed class ConnectionQualityBands
    {
        private const int DefaultExcellentMaxRttMs = 100;
        private const int DefaultGoodMaxRttMs = 250;
        private const int DefaultFairMaxRttMs = 500;
        private const int DefaultPoorMaxRttMs = 1000;

        // Half the RTT limit of the same band.
        private const int DefaultExcellentMaxJitterMs = 50;
        private const int DefaultGoodMaxJitterMs = 125;
        private const int DefaultFairMaxJitterMs = 250;
        private const int DefaultPoorMaxJitterMs = 500;

        /// <summary>Round-trip limits 100, 250, 500 and 1000 ms; jitter limits 50, 125, 250 and 500 ms.</summary>
        public static readonly ConnectionQualityBands Default = new ConnectionQualityBands();

        /// <summary>
        /// Creates bands; an omitted limit keeps its <see cref="Default"/> value. Limits must be greater than zero and
        /// must not decrease from Excellent to Poor (equal limits leave the worse band empty), or
        /// <see cref="ArgumentOutOfRangeException"/> is thrown. Set all four jitter limits to
        /// <see cref="TimeSpan.MaxValue"/> to ignore jitter.
        /// </summary>
        public ConnectionQualityBands(
            TimeSpan? excellentMaxRtt = null,
            TimeSpan? goodMaxRtt = null,
            TimeSpan? fairMaxRtt = null,
            TimeSpan? poorMaxRtt = null,
            TimeSpan? excellentMaxJitter = null,
            TimeSpan? goodMaxJitter = null,
            TimeSpan? fairMaxJitter = null,
            TimeSpan? poorMaxJitter = null)
        {
            ExcellentMaxRtt = excellentMaxRtt ?? TimeSpan.FromMilliseconds(DefaultExcellentMaxRttMs);
            GoodMaxRtt = goodMaxRtt ?? TimeSpan.FromMilliseconds(DefaultGoodMaxRttMs);
            FairMaxRtt = fairMaxRtt ?? TimeSpan.FromMilliseconds(DefaultFairMaxRttMs);
            PoorMaxRtt = poorMaxRtt ?? TimeSpan.FromMilliseconds(DefaultPoorMaxRttMs);
            ExcellentMaxJitter = excellentMaxJitter ?? TimeSpan.FromMilliseconds(DefaultExcellentMaxJitterMs);
            GoodMaxJitter = goodMaxJitter ?? TimeSpan.FromMilliseconds(DefaultGoodMaxJitterMs);
            FairMaxJitter = fairMaxJitter ?? TimeSpan.FromMilliseconds(DefaultFairMaxJitterMs);
            PoorMaxJitter = poorMaxJitter ?? TimeSpan.FromMilliseconds(DefaultPoorMaxJitterMs);

            if (ExcellentMaxRtt <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(excellentMaxRtt), "Must be > 0.");
            ThrowIfBelow(GoodMaxRtt, ExcellentMaxRtt, nameof(goodMaxRtt), "Excellent");
            ThrowIfBelow(FairMaxRtt, GoodMaxRtt, nameof(fairMaxRtt), "Good");
            ThrowIfBelow(PoorMaxRtt, FairMaxRtt, nameof(poorMaxRtt), "Fair");

            if (ExcellentMaxJitter <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(excellentMaxJitter), "Must be > 0.");
            ThrowIfBelow(GoodMaxJitter, ExcellentMaxJitter, nameof(goodMaxJitter), "Excellent");
            ThrowIfBelow(FairMaxJitter, GoodMaxJitter, nameof(fairMaxJitter), "Good");
            ThrowIfBelow(PoorMaxJitter, FairMaxJitter, nameof(poorMaxJitter), "Fair");
        }

        /// <summary>Largest average round trip rated <see cref="ConnectionQuality.Excellent"/> (default 100 ms).</summary>
        public TimeSpan ExcellentMaxRtt { get; }

        /// <summary>Largest average round trip rated <see cref="ConnectionQuality.Good"/> (default 250 ms).</summary>
        public TimeSpan GoodMaxRtt { get; }

        /// <summary>Largest average round trip rated <see cref="ConnectionQuality.Fair"/> (default 500 ms).</summary>
        public TimeSpan FairMaxRtt { get; }

        /// <summary>Largest average round trip rated <see cref="ConnectionQuality.Poor"/> (default 1 s); above it is <see cref="ConnectionQuality.Critical"/>.</summary>
        public TimeSpan PoorMaxRtt { get; }

        /// <summary>Largest jitter rated <see cref="ConnectionQuality.Excellent"/> (default 50 ms).</summary>
        public TimeSpan ExcellentMaxJitter { get; }

        /// <summary>Largest jitter rated <see cref="ConnectionQuality.Good"/> (default 125 ms).</summary>
        public TimeSpan GoodMaxJitter { get; }

        /// <summary>Largest jitter rated <see cref="ConnectionQuality.Fair"/> (default 250 ms).</summary>
        public TimeSpan FairMaxJitter { get; }

        /// <summary>Largest jitter rated <see cref="ConnectionQuality.Poor"/> (default 500 ms); above it is <see cref="ConnectionQuality.Critical"/>.</summary>
        public TimeSpan PoorMaxJitter { get; }

        internal ConnectionQuality RateRtt(TimeSpan averageRtt) =>
            Rate(averageRtt, ExcellentMaxRtt, GoodMaxRtt, FairMaxRtt, PoorMaxRtt);

        internal ConnectionQuality RateJitter(TimeSpan jitter) =>
            Rate(jitter, ExcellentMaxJitter, GoodMaxJitter, FairMaxJitter, PoorMaxJitter);

        private static ConnectionQuality Rate(
            TimeSpan value,
            TimeSpan excellentMax,
            TimeSpan goodMax,
            TimeSpan fairMax,
            TimeSpan poorMax)
        {
            if (value <= excellentMax) return ConnectionQuality.Excellent;
            if (value <= goodMax) return ConnectionQuality.Good;
            if (value <= fairMax) return ConnectionQuality.Fair;
            if (value <= poorMax) return ConnectionQuality.Poor;
            return ConnectionQuality.Critical;
        }

        private static void ThrowIfBelow(TimeSpan limit, TimeSpan betterLimit, string name, string betterBand)
        {
            if (limit < betterLimit)
                throw new ArgumentOutOfRangeException(name, "Must be >= the " + betterBand + " limit.");
        }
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

        /// <summary>Standard deviation of the round-trip times in the recent sample window.</summary>
        public TimeSpan RttJitter { get; }

        /// <summary>Bytes per second, sent plus received, since the previous metrics sample.</summary>
        public double RecentThroughput { get; }

        /// <summary>Quality derived from <see cref="AverageRtt"/>, <see cref="RttJitter"/> and the round-trip trend; see <see cref="ConnectionQuality"/>.</summary>
        public ConnectionQuality Quality { get; }
    }

    /// <summary>
    /// What a connection needs from its health monitor. The connection names only this interface, so a linker can
    /// drop <see cref="WebSocketHealthMonitor"/> from a build that never turns health monitoring on (#1136).
    /// </summary>
    internal interface IWebSocketHealthMonitor
    {
        event Action<ConnectionQuality> OnQualityChanged;

        void RecordMetricsSnapshot(WebSocketMetrics metrics);

        void RecordRttSample(TimeSpan rtt);

        WebSocketHealthSnapshot GetSnapshot();
    }

    internal sealed class WebSocketHealthMonitor : IWebSocketHealthMonitor
    {
        private static readonly double StopwatchFrequency = System.Diagnostics.Stopwatch.Frequency;

        /// <summary>Round trips scored. One outlier moves the average by a tenth of its excess, and stays until it leaves the window.</summary>
        private const int RttWindowSize = 10;

        /// <summary>First round trips that form the trend baseline; quality is Unknown until they are in.</summary>
        private const int BaselineSampleTarget = 3;

        /// <summary>Average RTT over baseline RTT from which the trend counts as degraded.</summary>
        private const double TrendDegradedRatio = 2d;

        /// <summary>Rise over the baseline (50 ms) below which the ratio is ignored: 5 ms to 15 ms is no worse link.</summary>
        private const long TrendMinimumRiseTicks = 50 * TimeSpan.TicksPerMillisecond;

        private readonly object _gate = new object();
        private readonly ConnectionQualityBands _bands;
        private readonly TimeSpan[] _rttWindow = new TimeSpan[RttWindowSize];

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

        public WebSocketHealthMonitor(ConnectionQualityBands bands = null)
        {
            _bands = bands ?? ConnectionQualityBands.Default;
        }

        public event Action<ConnectionQuality> OnQualityChanged;

        /// <summary>Updates the throughput estimate. Quality depends on round trips only, so it never changes here.</summary>
        public void RecordMetricsSnapshot(WebSocketMetrics metrics)
        {
            lock (_gate)
            {
                UpdateThroughput(metrics);
            }
        }

        public void RecordRttSample(TimeSpan rtt)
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
                if (_baselineSampleCount < BaselineSampleTarget)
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

                changedQuality = UpdateQuality_NoLock();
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

        private ConnectionQuality? UpdateQuality_NoLock()
        {
            var nextQuality = ComputeQuality_NoLock();
            if (nextQuality == _quality)
                return null;

            _quality = nextQuality;
            return nextQuality;
        }

        /// <summary>
        /// The worse of the RTT band, taken one worse while the RTT trend is degraded, and the jitter band (#1154).
        /// The trend leaves the jitter band alone: one late pong raises the jitter and the average, and must not count twice.
        /// </summary>
        private ConnectionQuality ComputeQuality_NoLock()
        {
            if (_baselineSampleCount < BaselineSampleTarget)
                return ConnectionQuality.Unknown;

            // The enum grows from Excellent to Critical, so the larger value is the worse one.
            var rttQuality = _bands.RateRtt(_averageRtt);
            if (rttQuality < ConnectionQuality.Critical && IsRttTrendDegraded_NoLock())
                rttQuality++;

            var jitterQuality = _bands.RateJitter(_rttJitter);
            return rttQuality > jitterQuality ? rttQuality : jitterQuality;
        }

        private bool IsRttTrendDegraded_NoLock()
        {
            double averageTicks = _averageRtt.Ticks;
            double baselineTicks = _baselineRtt.Ticks;
            return averageTicks >= baselineTicks * TrendDegradedRatio
                && averageTicks - baselineTicks >= TrendMinimumRiseTicks;
        }
    }
}
