using System;

namespace TurboHTTP.Transport.Connection
{
    /// <summary>
    /// Options for Happy Eyeballs (RFC 8305) dual-stack connection racing.
    /// </summary>
    public sealed class HappyEyeballsOptions
    {
        private TimeSpan _familyStaggerDelay = TimeSpan.FromMilliseconds(250);
        private TimeSpan _attemptSpacingDelay = TimeSpan.FromMilliseconds(125);
        private int _maxConcurrentAttempts = 2;
        private bool _preferIpv6 = true;
        private bool _enable = true;

        // Set by every setter, even when it assigns the default value (#184): an explicitly
        // configured option is never treated as "untouched".
        private bool _explicitlySet;

        /// <summary>
        /// RFC 8305 section 5: "a subsequent connection MUST NOT be started within 10 milliseconds of
        /// the previous attempt". Delays below it are raised to it when the race is scheduled.
        /// </summary>
        internal static readonly TimeSpan MinConnectionAttemptDelay = TimeSpan.FromMilliseconds(10);

        /// <summary>
        /// Delay before the first attempt of the second address family. Default 250 ms (the RFC 8305
        /// default Connection Attempt Delay).
        /// </summary>
        /// <remarks>
        /// RFC 8305 section 5: a connection attempt never starts within 10 ms of the previous one, so a
        /// value below 10 ms (including zero) is applied as 10 ms; negative values fail
        /// <see cref="Validate"/>. The RFC recommends at least 100 ms (Minimum Connection Attempt
        /// Delay) and at most 2 s (Maximum Connection Attempt Delay).
        /// </remarks>
        public TimeSpan FamilyStaggerDelay
        {
            get => _familyStaggerDelay;
            set { _familyStaggerDelay = value; _explicitlySet = true; }
        }

        /// <summary>Delay between further connection attempts. Default 125 ms.</summary>
        /// <remarks>
        /// RFC 8305 section 5: a connection attempt never starts within 10 ms of the previous one, so a
        /// value below 10 ms (including zero) is applied as 10 ms; negative values fail
        /// <see cref="Validate"/>. The RFC recommends at least 100 ms (Minimum Connection Attempt
        /// Delay) and at most 2 s (Maximum Connection Attempt Delay).
        /// </remarks>
        public TimeSpan AttemptSpacingDelay
        {
            get => _attemptSpacingDelay;
            set { _attemptSpacingDelay = value; _explicitlySet = true; }
        }

        /// <summary><see cref="FamilyStaggerDelay"/> raised to the RFC 8305 10 ms floor.</summary>
        internal TimeSpan EffectiveFamilyStaggerDelay => AtLeastMinDelay(_familyStaggerDelay);

        /// <summary><see cref="AttemptSpacingDelay"/> raised to the RFC 8305 10 ms floor.</summary>
        internal TimeSpan EffectiveAttemptSpacingDelay => AtLeastMinDelay(_attemptSpacingDelay);

        private static TimeSpan AtLeastMinDelay(TimeSpan delay) =>
            delay < MinConnectionAttemptDelay ? MinConnectionAttemptDelay : delay;

        /// <summary>
        /// Maximum connection attempts in flight at once. Default 2. At the cap, a due address
        /// replaces the oldest attempt once that one has been in flight for two attempt delays
        /// (at least 100 ms), so stalled addresses cannot keep later ones from being tried. Each
        /// replacement doubles that age (up to 2 s, or the initial age when that is longer), so a
        /// slow but live link is not cancelled attempt after attempt.
        /// </summary>
        public int MaxConcurrentAttempts
        {
            get => _maxConcurrentAttempts;
            set { _maxConcurrentAttempts = value; _explicitlySet = true; }
        }

        /// <summary>Try IPv6 addresses first. Default true.</summary>
        public bool PreferIpv6
        {
            get => _preferIpv6;
            set { _preferIpv6 = value; _explicitlySet = true; }
        }

        /// <summary>Race address families; when false, addresses are tried one at a time. Default true.</summary>
        public bool Enable
        {
            get => _enable;
            set { _enable = value; _explicitlySet = true; }
        }

        /// <summary>Returns an independent copy of these options.</summary>
        public HappyEyeballsOptions Clone()
        {
            return new HappyEyeballsOptions
            {
                _familyStaggerDelay = _familyStaggerDelay,
                _attemptSpacingDelay = _attemptSpacingDelay,
                _maxConcurrentAttempts = _maxConcurrentAttempts,
                _preferIpv6 = _preferIpv6,
                _enable = _enable,
                _explicitlySet = _explicitlySet
            };
        }

        /// <summary>True when no option was ever assigned (assigning a default value counts as set).</summary>
        internal bool IsDefault()
        {
            return !_explicitlySet;
        }

        /// <summary>Throws when an option is out of range.</summary>
        public void Validate()
        {
            if (FamilyStaggerDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(FamilyStaggerDelay), "Must be >= 0.");
            if (AttemptSpacingDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(AttemptSpacingDelay), "Must be >= 0.");
            if (MaxConcurrentAttempts <= 0)
                throw new ArgumentOutOfRangeException(nameof(MaxConcurrentAttempts), "Must be > 0.");
        }
    }
}
