using System;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Classifies network quality from a sliding window of request samples.
    /// <para>Timeout and success ratios are true proportions over the last <c>windowSize</c> samples.
    /// A sample is unsuccessful only when the request failed before or while receiving its response
    /// (timeout or transport error); a response with any status line, 4xx and
    /// 5xx included, is a success. Classification tolerates one isolated failure: a ratio counts
    /// against a quality band only once the window holds at least two failing samples (or, for a
    /// one-sample window, one), so a single timeout or failure in an otherwise healthy window does
    /// not change the class at any sample count. Latency is an EWMA (<c>ewmaAlpha</c>) of the
    /// time to the response head over successful samples only, because a failed request has no
    /// response latency (a timed-out sample would otherwise contribute the whole timeout).</para>
    /// <para>Thread safety: every mutable field is owned by one lock (<c>_gate</c>);
    /// <see cref="AddSample"/> and <see cref="GetSnapshot"/> both take it, so a snapshot always
    /// describes the state after one complete sample (quality, ratios, latency and count agree).</para>
    /// </summary>
    public sealed class NetworkQualityDetector
    {
        // Owns every mutable field below. The state is updated once per completed request,
        // not per frame, so a lock is cheaper to reason about than per-field atomics.
        private readonly object _gate = new object();
        private readonly NetworkQualitySample[] _samples;
        private readonly NetworkQualityThresholds _thresholds;
        private readonly int _promoteAfterConsecutiveWindows;
        private readonly double _ewmaAlpha;
        // Failing samples the window must hold before a ratio counts against a band: 2 tolerates
        // one isolated failure; a one-sample window has room for one only.
        private readonly int _minFailuresToClassify;

        private int _count;
        private int _nextIndex;
        private int _timeoutCount;
        private int _failureCount;
        private bool _hasLatency;
        private int _currentQualityCode;
        private int _consecutiveBetter;
        private int _consecutiveWorse;
        private double _ewmaLatencyMs;

        /// <summary>Creates a detector.</summary>
        /// <param name="windowSize">Number of most recent samples the timeout and success ratios cover. Must be &gt; 0.</param>
        /// <param name="promoteAfterConsecutiveWindows">Consecutive samples that must classify better (or worse)
        /// than the current quality before it is promoted (or demoted one level). Must be &gt; 0.</param>
        /// <param name="ewmaAlpha">Weight of the newest successful sample in the latency EWMA, in (0, 1].</param>
        /// <param name="thresholds">Band thresholds; the defaults when <see langword="null"/>.</param>
        public NetworkQualityDetector(
            int windowSize = 64,
            int promoteAfterConsecutiveWindows = 3,
            double ewmaAlpha = 0.5,
            NetworkQualityThresholds thresholds = null)
        {
            if (windowSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(windowSize), "Must be > 0.");
            if (promoteAfterConsecutiveWindows <= 0)
                throw new ArgumentOutOfRangeException(nameof(promoteAfterConsecutiveWindows), "Must be > 0.");
            if (ewmaAlpha <= 0 || ewmaAlpha > 1)
                throw new ArgumentOutOfRangeException(nameof(ewmaAlpha), "Must be in (0, 1].");

            _samples = new NetworkQualitySample[windowSize];
            _thresholds = thresholds ?? new NetworkQualityThresholds();
            _promoteAfterConsecutiveWindows = promoteAfterConsecutiveWindows;
            _ewmaAlpha = ewmaAlpha;
            _minFailuresToClassify = Math.Min(2, windowSize);
            _currentQualityCode = (int)NetworkQuality.Good;
        }

        /// <summary>Adds one completed-request sample and reclassifies the quality.</summary>
        public void AddSample(NetworkQualitySample sample)
        {
            lock (_gate)
            {
                if (_count == _samples.Length)
                {
                    // The oldest sample leaves the window.
                    var evicted = _samples[_nextIndex];
                    if (evicted.WasTimeout)
                        _timeoutCount--;
                    if (!evicted.WasSuccess)
                        _failureCount--;
                }
                else
                {
                    _count++;
                }

                _samples[_nextIndex] = sample;
                _nextIndex = (_nextIndex + 1) % _samples.Length;
                if (sample.WasTimeout)
                    _timeoutCount++;
                if (!sample.WasSuccess)
                    _failureCount++;

                if (sample.WasSuccess)
                {
                    _ewmaLatencyMs = _hasLatency
                        ? (_ewmaAlpha * sample.LatencyMs) + ((1d - _ewmaAlpha) * _ewmaLatencyMs)
                        : sample.LatencyMs;
                    _hasLatency = true;
                }

                UpdateQuality_NoLock();
            }
        }

        /// <summary>The most recently added sample, for diagnostics and tests.</summary>
        internal bool TryGetLatestSample(out NetworkQualitySample sample)
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    sample = default;
                    return false;
                }

                sample = _samples[(_nextIndex - 1 + _samples.Length) % _samples.Length];
                return true;
            }
        }

        /// <summary>A consistent view of the current quality and the metrics it was computed from.</summary>
        public NetworkQualitySnapshot GetSnapshot()
        {
            lock (_gate)
            {
                return new NetworkQualitySnapshot(
                    (NetworkQuality)_currentQualityCode,
                    _ewmaLatencyMs,
                    TimeoutRatio_NoLock(),
                    SuccessRatio_NoLock(),
                    _count);
            }
        }

        private double TimeoutRatio_NoLock()
        {
            return _count == 0 ? 0d : (double)_timeoutCount / _count;
        }

        private double SuccessRatio_NoLock()
        {
            return _count == 0 ? 1d : (double)(_count - _failureCount) / _count;
        }

        // The ratios classification uses: an isolated failure (fewer failing samples than
        // _minFailuresToClassify) does not count against a band.
        private double ClassifiedTimeoutRatio_NoLock()
        {
            return _timeoutCount < _minFailuresToClassify ? 0d : TimeoutRatio_NoLock();
        }

        private double ClassifiedSuccessRatio_NoLock()
        {
            return _failureCount < _minFailuresToClassify ? 1d : SuccessRatio_NoLock();
        }

        private void UpdateQuality_NoLock()
        {
            var computed = Classify_NoLock();
            var current = (NetworkQuality)_currentQualityCode;

            if (computed == current)
            {
                _consecutiveBetter = 0;
                _consecutiveWorse = 0;
                return;
            }

            if (IsWorse(computed, current))
            {
                _consecutiveBetter = 0;
                if (ShouldDemoteImmediately_NoLock(computed))
                {
                    _currentQualityCode = (int)computed;
                    _consecutiveWorse = 0;
                    return;
                }

                _consecutiveWorse++;
                if (_consecutiveWorse >= _promoteAfterConsecutiveWindows)
                {
                    _currentQualityCode = (int)DemoteOneLevel(current, computed);
                    _consecutiveWorse = 0;
                }
                return;
            }

            _consecutiveWorse = 0;
            _consecutiveBetter++;
            if (_consecutiveBetter >= _promoteAfterConsecutiveWindows)
            {
                _currentQualityCode = (int)computed;
                _consecutiveBetter = 0;
            }
        }

        private NetworkQuality Classify_NoLock()
        {
            var timeoutRatio = ClassifiedTimeoutRatio_NoLock();
            var successRatio = ClassifiedSuccessRatio_NoLock();

            // No successful sample yet (so no latency) and no failure that counts: nothing to
            // classify from, keep the current quality.
            if (!_hasLatency && successRatio >= 1d)
                return (NetworkQuality)_currentQualityCode;

            var ewmaLatencyMs = _ewmaLatencyMs;

            if (ewmaLatencyMs < _thresholds.ExcellentLatencyMs &&
                timeoutRatio < _thresholds.ExcellentTimeoutRatio &&
                successRatio >= _thresholds.ExcellentSuccessRatio)
            {
                return NetworkQuality.Excellent;
            }

            if (ewmaLatencyMs < _thresholds.GoodLatencyMs &&
                timeoutRatio < _thresholds.GoodTimeoutRatio &&
                successRatio >= _thresholds.GoodSuccessRatio)
            {
                return NetworkQuality.Good;
            }

            if (ewmaLatencyMs < _thresholds.FairLatencyMs &&
                timeoutRatio < _thresholds.FairTimeoutRatio &&
                successRatio >= _thresholds.FairSuccessRatio)
            {
                return NetworkQuality.Fair;
            }

            return NetworkQuality.Poor;
        }

        private static bool IsWorse(NetworkQuality candidate, NetworkQuality current)
        {
            return (int)candidate > (int)current;
        }

        private bool ShouldDemoteImmediately_NoLock(NetworkQuality computed)
        {
            return computed == NetworkQuality.Poor &&
                   ClassifiedTimeoutRatio_NoLock() >= _thresholds.FairTimeoutRatio;
        }

        private static NetworkQuality DemoteOneLevel(NetworkQuality current, NetworkQuality computed)
        {
            if (!IsWorse(computed, current))
                return current;

            var oneStep = (NetworkQuality)Math.Min((int)current + 1, (int)NetworkQuality.Poor);
            return IsWorse(computed, oneStep) ? oneStep : computed;
        }
    }
}
