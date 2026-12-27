using System;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Configuration options for the HTTP/2 connection manager and client settings.
    /// Assigning any property, even to its default value, counts as configuring these options: a client
    /// built from them then creates its own transport instead of sharing the default one.
    /// </summary>
    public sealed class Http2Options
    {
        // 0 = no transport cap (#147).
        internal const long DefaultMaxResponseBodySize = 0;
        internal const int DefaultMaxConcurrentStreams = 100;
        // The advertised default, 1 MiB (#406). Not Http2Constants.DefaultInitialWindowSize: that 65535 is the
        // protocol's window until SETTINGS applies (RFC 9113 Section 6.9.2), too small for a fast download.
        internal const int DefaultInitialWindowSize = 1024 * 1024;
        // Smallest accepted InitialWindowSize: a zero receive window never opens (#680).
        internal const int MinInitialWindowSize = 1;
        // Largest accepted InitialWindowSize: 2^31-1, the RFC 9113 Section 6.5.2 maximum (#679).
        internal const int MaxInitialWindowSize = int.MaxValue;
        // RFC 9113 Section 6.5.2 bounds and initial value of SETTINGS_MAX_FRAME_SIZE (Http2Constants.MaxFrameSizeMin/Max).
        internal const int DefaultMaxFrameSize = 16384;
        internal const int MinMaxFrameSize = 16384;
        internal const int MaxMaxFrameSize = 16777215;
        internal const int DefaultMaxHeaderListSize = 64 * 1024;
        internal const int DefaultMaxConnectionsPerOrigin = 1;
        internal static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan DefaultPingTimeout = TimeSpan.FromSeconds(10);
        internal static readonly TimeSpan DefaultReuseProbeIdleThreshold = PlatformConfig.RecommendedReuseProbeIdleThreshold;

        private bool _enabled = true;
        private bool _enablePush; // RFC 9113 Section 8.4: push is refused, so it is not advertised (#520)
        private int _maxConcurrentStreams = DefaultMaxConcurrentStreams;
        private long _maxResponseBodySize = DefaultMaxResponseBodySize;
        private int _initialWindowSize = DefaultInitialWindowSize;
        private int _maxFrameSize = DefaultMaxFrameSize;
        private int _maxHeaderListSize = DefaultMaxHeaderListSize;
        private int _maxDecodedHeaderBytes = UHttpClientOptions.DefaultHttp2MaxDecodedHeaderBytes;
        private TimeSpan _pingInterval = DefaultPingInterval;
        private TimeSpan _pingTimeout = DefaultPingTimeout;
        private bool _enableHttp2ThroughConnectTunnels;
        private int _maxConnectionsPerOrigin = DefaultMaxConnectionsPerOrigin;
        private TimeSpan _reuseProbeIdleThreshold = DefaultReuseProbeIdleThreshold;

        // Set by every setter, even when it assigns the default value (#184, #521), so IsDefault()
        // means "never configured", not "equal to the defaults".
        private bool _explicitlySet;

        /// <summary>
        /// Whether this client may use HTTP/2. Defaults to true: a direct <c>https://</c> connection offers
        /// <c>h2</c> then <c>http/1.1</c> in the TLS handshake (ALPN, RFC 7301 Section 3.1) and uses HTTP/2
        /// when the server selects it. When false, every TLS handshake of the client, direct or inside a
        /// CONNECT proxy tunnel, offers only <c>http/1.1</c>, every request uses HTTP/1.1, and the other
        /// options of this class have no effect (<see cref="EnableHttp2ThroughConnectTunnels"/> included).
        /// There is no per-request override; use a second client.
        /// </summary>
        /// <remarks>
        /// With HTTP/2 enabled, a server can still ask for HTTP/1.1: after the error code HTTP_1_1_REQUIRED
        /// (RFC 9113 Section 7) the client uses HTTP/1.1 for that origin from then on. The refused request
        /// is sent once more over HTTP/1.1 when its body can be sent again and either the server did not
        /// process it (RFC 9113 Section 8.7) or its method is idempotent (RFC 9110 Section 9.2.2);
        /// otherwise it fails with <see cref="UHttpErrorType.NetworkError"/>.
        /// </remarks>
        public bool Enabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Advertised as SETTINGS_ENABLE_PUSH in the initial SETTINGS frame (RFC 9113 Section 6.5.2).
        /// Defaults to false: the client sends ENABLE_PUSH = 0, and a PUSH_PROMISE received anyway is a
        /// connection error of type PROTOCOL_ERROR (RFC 9113 Section 8.4). Server push is not
        /// implemented, so setting it to true only lets the server send PUSH_PROMISE frames that the
        /// client then refuses one by one with RST_STREAM(REFUSED_STREAM).
        /// </summary>
        public bool EnablePush
        {
            get => _enablePush;
            set
            {
                _enablePush = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Advertised as SETTINGS_MAX_CONCURRENT_STREAMS in the initial SETTINGS frame
        /// (RFC 9113 Section 6.5.2). It limits only the streams the server may open towards this
        /// client (server push), not the requests the client sends: those are limited by the server's
        /// own MAX_CONCURRENT_STREAMS and <see cref="MaxConnectionsPerOrigin"/>. Defaults to 100.
        /// </summary>
        public int MaxConcurrentStreams
        {
            get => _maxConcurrentStreams;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "Must be non-negative.");
                _maxConcurrentStreams = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Optional hard cap, in bytes, on every HTTP/2 response body, buffered or streamed. A response
        /// that exceeds it is reset (RST_STREAM CANCEL) and its body faults with
        /// <see cref="UHttpErrorType.LimitExceeded"/>, which is not retried.
        /// Defaults to 0 (no transport cap): streamed bodies never accumulate in memory, and buffered
        /// responses are capped by <see cref="UHttpClientOptions.MaxBufferedResponseBodySize"/>.
        /// </summary>
        public long MaxResponseBodySize
        {
            get => _maxResponseBodySize;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "Must be non-negative.");
                _maxResponseBodySize = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Advertised as SETTINGS_INITIAL_WINDOW_SIZE in the initial SETTINGS frame (RFC 9113
        /// Section 6.5.2): the receive window each response stream starts with. Must be between 1 and
        /// 2147483647 (2^31-1, the largest window RFC 9113 Sections 6.5.2 and 6.9.1 allow): the client
        /// only sends a stream WINDOW_UPDATE for body bytes it has consumed (RFC 9113 Section 6.9.1),
        /// so a zero window would stall every response body. Defaults to 1048576 (1 MiB).
        /// The connection-level receive window is derived from this value: it is raised right after the
        /// SETTINGS frame, and then topped up, to
        /// max(65535, min(<see cref="StreamingOptions.MaxConnectionBufferedBytes"/>, max(1 MiB, InitialWindowSize))),
        /// so one stream can use its whole window as long as the connection buffer allows it. The
        /// connection stops topping its window up while more than
        /// <see cref="StreamingOptions.MaxConnectionBufferedBytes"/> are buffered unread.
        /// </summary>
        /// <remarks>
        /// A larger window lets a download run faster on a connection with a long round trip: one stream
        /// receives at most one window per round trip. The cost is memory for a response that is read slowly
        /// or not at all. No buffer is allocated up front, but the client keeps what the server sends until it
        /// is read, up to this many bytes per response (1 MiB by default). All unread responses of one connection
        /// together keep at most <see cref="StreamingOptions.MaxConnectionBufferedBytes"/> plus one connection
        /// window (8 MiB plus 1 MiB by default). Once they use that up, no response on the connection receives
        /// more data until some of it is read or disposed, or until
        /// <see cref="StreamingOptions.Http2StallTimeoutSeconds"/> aborts responses nobody reads. With the
        /// defaults that takes about nine unread responses of 1 MiB or more. Set a smaller value (for example
        /// 65535) to lower the memory per slow response and to let more of them share a connection.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The value is below 1.</exception>
        public int InitialWindowSize
        {
            get => _initialWindowSize;
            set
            {
                if (value < MinInitialWindowSize || value > MaxInitialWindowSize)
                    throw new ArgumentOutOfRangeException(nameof(value),
                        "Must be between 1 and 2147483647: a zero receive window never opens, so every response body would stall.");
                _initialWindowSize = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Advertised as SETTINGS_MAX_FRAME_SIZE in the initial SETTINGS frame when it differs from the
        /// protocol default of 16384 (RFC 9113 Section 6.5.2): the largest frame payload the server may
        /// send. Frames above 16384 bytes are accepted only once the server has acknowledged the
        /// SETTINGS frame (RFC 9113 Section 4.2). Defaults to 16384.
        /// </summary>
        public int MaxFrameSize
        {
            get => _maxFrameSize;
            set
            {
                if (value < MinMaxFrameSize || value > MaxMaxFrameSize)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be between 16384 and 16777215.");
                _maxFrameSize = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Advertised as SETTINGS_MAX_HEADER_LIST_SIZE in the initial SETTINGS frame (RFC 9113
        /// Section 6.5.2): the largest response field section, counted as name + value + 32 bytes per
        /// field, the client accepts. A larger list that still fits the hard limit
        /// (<see cref="MaxDecodedHeaderBytes"/>, raised to this value when lower) fails only its own
        /// request (stream error) with a non-retryable <see cref="UHttpErrorType.LimitExceeded"/>; the
        /// connection stays usable. Values above 4 MiB are advertised and
        /// enforced as 4 MiB, the transport's absolute header block ceiling. Defaults to 65536 (64 KB).
        /// </summary>
        public int MaxHeaderListSize
        {
            get => _maxHeaderListSize;
            set
            {
                if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value), "Must be greater than 0.");
                _maxHeaderListSize = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Hard limit, in bytes, on one HTTP/2 header block: the decoded field bytes (name + value) and
        /// the buffered encoded block. Used as decompression-bomb protection for HPACK decoding; a block
        /// above it is a connection error, because the HPACK state cannot be kept in sync without
        /// decoding the block (RFC 9113 Section 4.3): the request it answers fails with a non-retryable
        /// <see cref="UHttpErrorType.LimitExceeded"/>, the other requests on the connection with a retryable
        /// <see cref="UHttpErrorType.NetworkError"/>. The connection uses the larger of this value and
        /// <see cref="MaxHeaderListSize"/>, so every list within the advertised size is accepted, capped
        /// at 4 MiB (the transport's absolute header block ceiling). Default is 256KB.
        /// </summary>
        public int MaxDecodedHeaderBytes
        {
            get => _maxDecodedHeaderBytes;
            set
            {
                if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value), "Must be greater than 0.");
                _maxDecodedHeaderBytes = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// How long a connection with open streams waits between liveness PINGs (RFC 9113 Section 6.7).
        /// A connection with no open streams sends no PINGs. <see cref="TimeSpan.Zero"/> disables liveness
        /// PINGs. Defaults to 30 seconds. A server may close a connection that gets many PINGs without other
        /// traffic (GOAWAY <c>too_many_pings</c>), so an interval of a few seconds can end a paused download.
        /// </summary>
        public TimeSpan PingInterval
        {
            get => _pingInterval;
            set
            {
                if (value < TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be between zero and int.MaxValue milliseconds.");
                _pingInterval = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// How long a liveness PING may wait for its ACK. Without an ACK in time the connection is
        /// presumed dead: its streams fail with a network error and new requests use a fresh connection.
        /// Defaults to 10 seconds.
        /// </summary>
        public TimeSpan PingTimeout
        {
            get => _pingTimeout;
            set
            {
                if (value <= TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be greater than zero and at most int.MaxValue milliseconds.");
                _pingTimeout = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Offers HTTP/2 inside HTTPS CONNECT proxy tunnels. Defaults to false: the TLS handshake
        /// inside a tunnel offers only ALPN <c>http/1.1</c>, so requests through a proxy use HTTP/1.1.
        /// When true, the tunnel offers <c>h2</c> then <c>http/1.1</c> (RFC 7301 Section 3.1), like a
        /// direct connection, and an origin that selects <c>h2</c> gets one shared HTTP/2 connection
        /// per origin and proxy. HTTP/2 through CONNECT is validated in the Editor only, not yet on
        /// iOS or Android devices. This option does not affect direct connections. It has no effect while
        /// <see cref="Enabled"/> is false.
        /// </summary>
        public bool EnableHttp2ThroughConnectTunnels
        {
            get => _enableHttp2ThroughConnectTunnels;
            set
            {
                _enableHttp2ThroughConnectTunnels = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Most HTTP/2 connections kept per origin (per origin and proxy for CONNECT tunnels). Defaults
        /// to 1: one connection per origin, as RFC 9113 Section 9.1 recommends ("Clients SHOULD NOT
        /// open more than one HTTP/2 connection to a given host and port pair").
        /// Above 1, a request opens another connection only when every connection of the origin is
        /// saturated: the peer's SETTINGS_MAX_CONCURRENT_STREAMS is reached, so the request would wait
        /// for a stream slot (RFC 9113 Section 5.1.2). The count never exceeds this maximum; at the
        /// maximum, requests wait for a slot on the least-queued connection. Raise it only for servers
        /// that advertise a low concurrent-stream limit. Must be at least 1.
        /// </summary>
        public int MaxConnectionsPerOrigin
        {
            get => _maxConnectionsPerOrigin;
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(value), "Must be at least 1.");
                _maxConnectionsPerOrigin = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// PING probe before an idle connection is reused (RFC 9113 Section 6.7). When greater
        /// than zero, a request about to use a connection that has received no frame for at least this
        /// long first sends one PING and waits up to <see cref="PingTimeout"/> for the ACK (any other
        /// inbound frame in that time also proves the peer alive). Concurrent requests share one probe.
        /// Without an answer the connection is closed and the request is sent on a fresh connection
        /// instead of failing. Defaults to 15 seconds on iOS/Android players, where a network change or a
        /// carrier NAT drops idle connections without a sign, and to <see cref="TimeSpan.Zero"/>, which
        /// disables the probe, in the Editor and on desktop. A value set here, zero included, replaces the
        /// platform default. The probe costs the request one round trip, and frequent PINGs may be treated as
        /// abuse by the peer (RFC 9113 Section 10.5), so avoid very small values.
        /// </summary>
        public TimeSpan ReuseProbeIdleThreshold
        {
            get => _reuseProbeIdleThreshold;
            set
            {
                if (value < TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be between zero and int.MaxValue milliseconds.");
                _reuseProbeIdleThreshold = value;
                _explicitlySet = true;
            }
        }

        /// <summary>
        /// Returns a copy of these options, including whether any option was configured.
        /// </summary>
        public Http2Options Clone()
        {
            return new Http2Options
            {
                _enabled = _enabled,
                _enablePush = _enablePush,
                _maxConcurrentStreams = _maxConcurrentStreams,
                _maxResponseBodySize = _maxResponseBodySize,
                _initialWindowSize = _initialWindowSize,
                _maxFrameSize = _maxFrameSize,
                _maxHeaderListSize = _maxHeaderListSize,
                _maxDecodedHeaderBytes = _maxDecodedHeaderBytes,
                _pingInterval = _pingInterval,
                _pingTimeout = _pingTimeout,
                _enableHttp2ThroughConnectTunnels = _enableHttp2ThroughConnectTunnels,
                _maxConnectionsPerOrigin = _maxConnectionsPerOrigin,
                _reuseProbeIdleThreshold = _reuseProbeIdleThreshold,
                _explicitlySet = _explicitlySet
            };
        }

        /// <summary>
        /// True when no option was ever assigned. Assigning a value equal to its default still counts as
        /// configured (#521, the same rule as <see cref="ConnectionPoolOptions"/>, #184), so the client then
        /// builds a dedicated transport from these options.
        /// </summary>
        internal bool IsDefault()
        {
            return !_explicitlySet;
        }
    }
}
