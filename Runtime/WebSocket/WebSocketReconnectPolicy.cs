#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Configuration policy for automatic WebSocket reconnection.
    /// </summary>
    public sealed class WebSocketReconnectPolicy
    {
        private readonly Func<WebSocketCloseCode, bool> _reconnectOnCloseCode;

        /// <summary>No reconnection.</summary>
        public static readonly WebSocketReconnectPolicy None = new WebSocketReconnectPolicy(maxRetries: 0);

        /// <summary>Up to 5 retries, 1 s initial delay doubling up to 30 s, 10% jitter.</summary>
        public static readonly WebSocketReconnectPolicy Default = new WebSocketReconnectPolicy();

        /// <summary>Unlimited retries with the default backoff.</summary>
        public static readonly WebSocketReconnectPolicy Infinite = new WebSocketReconnectPolicy(maxRetries: -1);

        /// <summary>Creates a policy. <paramref name="maxRetries"/> -1 retries forever and 0 disables reconnection; the delays default to 1 s and 30 s, and <paramref name="maxDelay"/> is at most <see cref="int.MaxValue"/> milliseconds (about 24.8 days); <paramref name="reconnectOnCloseCode"/> decides which close codes reconnect (default: 1001, 1006, 1011, 1012 and 1013).</summary>
        public WebSocketReconnectPolicy(
            int maxRetries = 5,
            TimeSpan? initialDelay = null,
            TimeSpan? maxDelay = null,
            double backoffMultiplier = 2.0,
            double jitterFactor = 0.1,
            Func<WebSocketCloseCode, bool> reconnectOnCloseCode = null)
        {
            if (maxRetries < -1)
                throw new ArgumentOutOfRangeException(nameof(maxRetries), "Must be -1, 0, or greater.");

            TimeSpan resolvedInitialDelay = initialDelay ?? TimeSpan.FromSeconds(1);
            TimeSpan resolvedMaxDelay = maxDelay ?? TimeSpan.FromSeconds(30);

            if (resolvedInitialDelay <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(initialDelay), "Initial delay must be greater than zero.");
            if (resolvedMaxDelay <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be greater than zero.");
            if (resolvedMaxDelay < resolvedInitialDelay)
                throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be >= initial delay.");
            // #1142: every delay is at most MaxDelay and runs through Task.Delay, which rejects more than
            // int.MaxValue milliseconds on Mono and IL2CPP.
            if (resolvedMaxDelay > WebSocketConnectionOptions.MaxTimerDelay)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDelay),
                    "Max delay must be <= int.MaxValue milliseconds (about 24.8 days).");
            }
            // Negated so NaN is rejected too: a NaN multiplier would make every delay after the first NaN.
            if (!(backoffMultiplier >= 1.0))
                throw new ArgumentOutOfRangeException(nameof(backoffMultiplier), "Backoff multiplier must be >= 1.0.");
            if (jitterFactor < 0.0 || jitterFactor > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(jitterFactor),
                    "Jitter factor must be between 0.0 and 1.0.");
            }

            MaxRetries = maxRetries;
            InitialDelay = resolvedInitialDelay;
            MaxDelay = resolvedMaxDelay;
            BackoffMultiplier = backoffMultiplier;
            JitterFactor = jitterFactor;
            _reconnectOnCloseCode = reconnectOnCloseCode ?? DefaultReconnectOnCloseCode;
        }

        /// <summary> Maximum number of retry attempts (-1 for infinite). </summary>
        public int MaxRetries { get; }

        /// <summary> Base delay before the first retry attempt. </summary>
        public TimeSpan InitialDelay { get; }

        /// <summary> Maximum allowed retry delay. </summary>
        public TimeSpan MaxDelay { get; }

        /// <summary> Exponential backoff multiplier. </summary>
        public double BackoffMultiplier { get; }

        /// <summary> Randomization factor for backoff delay (0.0 to 1.0). </summary>
        public double JitterFactor { get; }

        /// <summary> True if retries are enabled. </summary>
        public bool Enabled => MaxRetries != 0;

        /// <summary>Delay before the 1-based <paramref name="attempt"/>: <see cref="InitialDelay"/> times <see cref="BackoffMultiplier"/> to the power attempt - 1, capped at <see cref="MaxDelay"/>, with up to <see cref="JitterFactor"/> random jitter either way.</summary>
        public TimeSpan ComputeDelay(int attempt)
        {
            if (attempt < 1)
                throw new ArgumentOutOfRangeException(nameof(attempt), "Attempt must be >= 1.");

            double initialDelayMs = InitialDelay.TotalMilliseconds;
            double cappedMaxMs = MaxDelay.TotalMilliseconds;

            double rawDelayMs;
            if (attempt == 1)
            {
                rawDelayMs = initialDelayMs;
            }
            else
            {
                double power = Math.Pow(BackoffMultiplier, attempt - 1);
                rawDelayMs = initialDelayMs * power;
            }

            if (rawDelayMs > cappedMaxMs)
                rawDelayMs = cappedMaxMs;

            if (JitterFactor > 0d && rawDelayMs > 0d)
            {
                double jitterRange = rawDelayMs * JitterFactor;
                double jitter = (BackoffJitter.NextDouble() * 2d - 1d) * jitterRange;

                rawDelayMs += jitter;
                if (rawDelayMs < 0d)
                    rawDelayMs = 0d;
            }

            if (rawDelayMs > cappedMaxMs)
                rawDelayMs = cappedMaxMs;

            // MaxDelay itself at the cap, so no double round trip can exceed the Task.Delay limit (#1142). Below it
            // the conversion is tick precise: TimeSpan.FromMilliseconds(double) rounds to whole milliseconds on
            // Unity's Mono runtime (#1557); rawDelayMs is then in [0, int.MaxValue ms), so the cast cannot overflow.
            return rawDelayMs >= cappedMaxMs
                ? MaxDelay
                : TimeSpan.FromTicks((long)(rawDelayMs * TimeSpan.TicksPerMillisecond));
        }

        /// <summary>Whether the 1-based <paramref name="attempt"/> may run after a close with <paramref name="closeCode"/> (null when no close code applies).</summary>
        public bool ShouldReconnect(int attempt, WebSocketCloseCode? closeCode)
        {
            if (!Enabled)
                return false;

            if (attempt < 1)
                return false;

            if (MaxRetries > 0 && attempt > MaxRetries)
                return false;

            if (closeCode.HasValue && !_reconnectOnCloseCode(closeCode.Value))
                return false;

            return true;
        }

        // RFC 6455 section 11.7 (IANA registry): 1012 Service Restart and 1013 Try Again Later. The enum names
        // no member for them; a peer may send both (WebSocketConstants.ValidateCloseCode accepts 1012-1014).
        private const WebSocketCloseCode ServiceRestart = (WebSocketCloseCode)1012;
        private const WebSocketCloseCode TryAgainLater = (WebSocketCloseCode)1013;

        // Conditions a later attempt can succeed after (#1158): the endpoint is going away or restarting, asks the
        // client to try again later, failed internally, or the connection dropped. 1000, 1002, 1003 and 1007-1010
        // repeat on every attempt and stay terminal.
        private static bool DefaultReconnectOnCloseCode(WebSocketCloseCode closeCode)
        {
            return closeCode == WebSocketCloseCode.GoingAway ||
                   closeCode == WebSocketCloseCode.AbnormalClosure ||
                   closeCode == WebSocketCloseCode.InternalServerError ||
                   closeCode == ServiceRestart ||
                   closeCode == TryAgainLater;
        }
    }
}
