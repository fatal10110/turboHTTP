namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Network quality class computed by <see cref="NetworkQualityDetector"/>, best first. A higher value is
    /// worse.
    /// </summary>
    public enum NetworkQuality
    {
        /// <summary>Every <c>Excellent*</c> limit of <see cref="NetworkQualityThresholds"/> is met.</summary>
        Excellent = 0,

        /// <summary>
        /// The <c>Good*</c> limits are met. Also the class of a new detector, before it has samples.
        /// </summary>
        Good = 1,

        /// <summary>The <c>Fair*</c> limits are met.</summary>
        Fair = 2,

        /// <summary>Worse than <see cref="Fair"/>.</summary>
        Poor = 3
    }

    /// <summary>
    /// Outcome of one finished request, the input of <see cref="NetworkQualityDetector.AddSample"/>.
    /// </summary>
    public readonly struct NetworkQualitySample
    {
        /// <summary>
        /// Creates a sample.
        /// </summary>
        /// <param name="latencyMs">Value of <see cref="LatencyMs"/>.</param>
        /// <param name="totalDurationMs">Value of <see cref="TotalDurationMs"/>.</param>
        /// <param name="wasTimeout">Value of <see cref="WasTimeout"/>.</param>
        /// <param name="wasTransportFailure">Value of <see cref="WasTransportFailure"/>.</param>
        /// <param name="bytesTransferred">Value of <see cref="BytesTransferred"/>.</param>
        /// <param name="wasSuccess">Value of <see cref="WasSuccess"/>.</param>
        public NetworkQualitySample(
            double latencyMs,
            double totalDurationMs,
            bool wasTimeout,
            bool wasTransportFailure,
            long bytesTransferred,
            bool wasSuccess)
        {
            LatencyMs = latencyMs;
            TotalDurationMs = totalDurationMs;
            WasTimeout = wasTimeout;
            WasTransportFailure = wasTransportFailure;
            BytesTransferred = bytesTransferred;
            WasSuccess = wasSuccess;
        }

        /// <summary>
        /// Time to the response head in milliseconds. The detector uses it only when <see cref="WasSuccess"/> is
        /// <see langword="true"/>.
        /// </summary>
        public double LatencyMs { get; }

        /// <summary>
        /// Duration of the request in milliseconds. Informational: the detector does not use it, and
        /// <see cref="AdaptiveInterceptor"/> reports the same value as <see cref="LatencyMs"/>.
        /// </summary>
        public double TotalDurationMs { get; }

        /// <summary>The request timed out; counts toward the timeout ratio.</summary>
        public bool WasTimeout { get; }

        /// <summary>
        /// The request failed with a network error other than a timeout. Informational: the detector counts failures
        /// by <see cref="WasSuccess"/>.
        /// </summary>
        public bool WasTransportFailure { get; }

        /// <summary>
        /// Known request and response body bytes. Informational: the detector does not use it. A response body that
        /// is still streaming when the head arrives counts as 0.
        /// </summary>
        public long BytesTransferred { get; }

        /// <summary>
        /// A response arrived, whatever its status code. <see langword="false"/> for a timeout or a network
        /// failure.
        /// </summary>
        public bool WasSuccess { get; }
    }

    /// <summary>
    /// Quality and the values it was computed from at one moment, from
    /// <see cref="NetworkQualityDetector.GetSnapshot"/>.
    /// </summary>
    public readonly struct NetworkQualitySnapshot
    {
        /// <summary>
        /// Creates a snapshot from the given values.
        /// </summary>
        /// <param name="quality">Value of <see cref="Quality"/>.</param>
        /// <param name="ewmaLatencyMs">Value of <see cref="EwmaLatencyMs"/>.</param>
        /// <param name="timeoutRatio">Value of <see cref="TimeoutRatio"/>.</param>
        /// <param name="successRatio">Value of <see cref="SuccessRatio"/>.</param>
        /// <param name="sampleCount">Value of <see cref="SampleCount"/>.</param>
        public NetworkQualitySnapshot(
            NetworkQuality quality,
            double ewmaLatencyMs,
            double timeoutRatio,
            double successRatio,
            int sampleCount)
        {
            Quality = quality;
            EwmaLatencyMs = ewmaLatencyMs;
            TimeoutRatio = timeoutRatio;
            SuccessRatio = successRatio;
            SampleCount = sampleCount;
        }

        /// <summary>
        /// The current class. It normally changes only after several samples in a row agree, so it can lag behind
        /// the values below; a timeout ratio at the Fair limit demotes it to Poor at once.
        /// </summary>
        public NetworkQuality Quality { get; }

        /// <summary>
        /// Exponentially weighted average latency of the successful samples, in milliseconds; 0 before the first
        /// one.
        /// </summary>
        public double EwmaLatencyMs { get; }

        /// <summary>Share of the window's samples that timed out, 0 to 1; 0 without samples.</summary>
        public double TimeoutRatio { get; }

        /// <summary>Share of the window's samples that succeeded, 0 to 1; 1 without samples.</summary>
        public double SuccessRatio { get; }

        /// <summary>Number of samples in the window, at most the detector's window size.</summary>
        public int SampleCount { get; }
    }

    /// <summary>
    /// Limits of the quality classes. A class applies when the latency and the timeout ratio are below its limits
    /// and the success ratio is at least its limit; the best such class wins, and otherwise the quality is
    /// <see cref="NetworkQuality.Poor"/>.
    /// </summary>
    /// <remarks>
    /// The values are not validated. The detector keeps a reference to the instance, not a copy, and reads it for
    /// every sample: set the values before passing it on and do not change them afterwards. One isolated failure
    /// in the window does not count against the ratio limits (see <see cref="NetworkQualityDetector"/>).
    /// </remarks>
    public sealed class NetworkQualityThresholds
    {
        /// <summary>Latency limit of Excellent, in milliseconds (exclusive). Default 120.</summary>
        public double ExcellentLatencyMs { get; set; } = 120;

        /// <summary>Latency limit of Good, in milliseconds (exclusive). Default 300.</summary>
        public double GoodLatencyMs { get; set; } = 300;

        /// <summary>Latency limit of Fair, in milliseconds (exclusive). Default 900.</summary>
        public double FairLatencyMs { get; set; } = 900;

        /// <summary>Timeout ratio limit of Excellent, 0 to 1 (exclusive). Default 0.01.</summary>
        public double ExcellentTimeoutRatio { get; set; } = 0.01;

        /// <summary>Timeout ratio limit of Good, 0 to 1 (exclusive). Default 0.03.</summary>
        public double GoodTimeoutRatio { get; set; } = 0.03;

        /// <summary>
        /// Timeout ratio limit of Fair, 0 to 1 (exclusive). Default 0.08. Reaching it demotes the quality to Poor at
        /// once, without waiting for further samples.
        /// </summary>
        public double FairTimeoutRatio { get; set; } = 0.08;

        /// <summary>Lowest success ratio of Excellent, 0 to 1 (inclusive). Default 0.99.</summary>
        public double ExcellentSuccessRatio { get; set; } = 0.99;

        /// <summary>Lowest success ratio of Good, 0 to 1 (inclusive). Default 0.97.</summary>
        public double GoodSuccessRatio { get; set; } = 0.97;

        /// <summary>Lowest success ratio of Fair, 0 to 1 (inclusive). Default 0.90.</summary>
        public double FairSuccessRatio { get; set; } = 0.90;
    }
}
