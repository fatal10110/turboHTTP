using System;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Configuration options for the HTTP/2 connection manager and client settings.
    /// </summary>
    public sealed class Http2Options
    {
        private bool _enablePush; // RFC 9113 Section 8.4: push is refused, so it is not advertised (#520)
        private int _maxConcurrentStreams = 100;
        private long _maxResponseBodySize = DefaultMaxResponseBodySize;
        private int _initialWindowSize = 65535; // Http2Constants.DefaultInitialWindowSize
        private int _maxFrameSize = 16384; // Http2Constants.DefaultMaxFrameSize
        private int _maxHeaderListSize = 64 * 1024; // 64 KB default
        private int _maxDecodedHeaderBytes = UHttpClientOptions.DefaultHttp2MaxDecodedHeaderBytes;
        private TimeSpan _pingInterval = DefaultPingInterval;
        private TimeSpan _pingTimeout = DefaultPingTimeout;
        private bool _enableHttp2ThroughConnectTunnels;
        private int _maxConnectionsPerOrigin = 1;
        private TimeSpan _reuseProbeIdleThreshold = TimeSpan.Zero;
        // 0 = no transport cap (#147). IsDefault compares against the same constant (#275).
        internal const long DefaultMaxResponseBodySize = 0;
        // Smallest accepted InitialWindowSize: a zero receive window never opens (#680).
        internal const int MinInitialWindowSize = 1;
        internal static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan DefaultPingTimeout = TimeSpan.FromSeconds(10);
        internal int TestPerStreamReceiveBufferBytesOverride { get; set; }
        internal int TestMaxConnectionBufferedBytesOverride { get; set; }
        internal int TestStallTimeoutMillisecondsOverride { get; set; }
        internal int TestMaintenanceIntervalMillisecondsOverride { get; set; }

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
            set => _enablePush = value;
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
            }
        }

        /// <summary>
        /// Advertised as SETTINGS_INITIAL_WINDOW_SIZE in the initial SETTINGS frame (RFC 9113
        /// Section 6.5.2): the receive window each response stream starts with. Must be at least 1: the
        /// client only sends a stream WINDOW_UPDATE for body bytes it has consumed (RFC 9113 Section
        /// 6.9.1), so a zero window would stall every response body. Defaults to 65535 (64 KB - 1).
        /// </summary>
        public int InitialWindowSize
        {
            get => _initialWindowSize;
            set
            {
                if (value < MinInitialWindowSize)
                    throw new ArgumentOutOfRangeException(nameof(value),
                        "Must be between 1 and 2147483647: a zero receive window never opens, so every response body would stall.");
                _initialWindowSize = value;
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
                if (value < 16384 || value > 16777215)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be between 16384 and 16777215.");
                _maxFrameSize = value;
            }
        }

        /// <summary>
        /// Advertised as SETTINGS_MAX_HEADER_LIST_SIZE in the initial SETTINGS frame (RFC 9113
        /// Section 6.5.2): the largest response field section, counted as name + value + 32 bytes per
        /// field, the client accepts. A larger list that still fits the hard limit
        /// (<see cref="MaxDecodedHeaderBytes"/>, raised to this value when lower) fails only its own
        /// request (stream error); the connection stays usable. Values above 4 MiB are advertised and
        /// enforced as 4 MiB, the transport's absolute header block ceiling. Defaults to 65536 (64 KB).
        /// </summary>
        public int MaxHeaderListSize
        {
            get => _maxHeaderListSize;
            set
            {
                if (value <= 0) throw new ArgumentOutOfRangeException(nameof(value), "Must be greater than 0.");
                _maxHeaderListSize = value;
            }
        }

        /// <summary>
        /// Hard limit, in bytes, on one HTTP/2 header block: the decoded field bytes (name + value) and
        /// the buffered encoded block. Used as decompression-bomb protection for HPACK decoding; a block
        /// above it is a connection error, because the HPACK state cannot be kept in sync without
        /// decoding the block (RFC 9113 Section 4.3). The connection uses the larger of this value and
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
            }
        }

        /// <summary>
        /// How long a connection with open streams waits between liveness PINGs (RFC 9113 Section 6.7).
        /// A connection with no open streams sends no PINGs. <see cref="TimeSpan.Zero"/> disables liveness
        /// PINGs. Defaults to 30 seconds.
        /// </summary>
        public TimeSpan PingInterval
        {
            get => _pingInterval;
            set
            {
                if (value < TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be between zero and int.MaxValue milliseconds.");
                _pingInterval = value;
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
            }
        }

        /// <summary>
        /// Offers HTTP/2 inside HTTPS CONNECT proxy tunnels. Defaults to false: the TLS handshake
        /// inside a tunnel offers only ALPN <c>http/1.1</c>, so requests through a proxy use HTTP/1.1.
        /// When true, the tunnel offers <c>h2</c> then <c>http/1.1</c> (RFC 7301 Section 3.1), like a
        /// direct connection, and an origin that selects <c>h2</c> gets one shared HTTP/2 connection
        /// per origin and proxy. HTTP/2 through CONNECT is validated in the Editor only, not yet on
        /// iOS or Android devices. Direct connections always offer <c>h2</c>; this option does not
        /// affect them.
        /// </summary>
        public bool EnableHttp2ThroughConnectTunnels
        {
            get => _enableHttp2ThroughConnectTunnels;
            set => _enableHttp2ThroughConnectTunnels = value;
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
            }
        }

        /// <summary>
        /// Optional PING probe before an idle connection is reused (RFC 9113 Section 6.7). When greater
        /// than zero, a request about to use a connection that has received no frame for at least this
        /// long first sends one PING and waits up to <see cref="PingTimeout"/> for the ACK (any other
        /// inbound frame in that time also proves the peer alive). Concurrent requests share one probe.
        /// Without an answer the connection is closed and the request is sent on a fresh connection
        /// instead of failing (a request body that cannot be replayed fails with a network error).
        /// Defaults to <see cref="TimeSpan.Zero"/>, which disables the probe: PINGs on idle connections
        /// cost battery, and frequent PINGs may be treated as abuse by the peer (RFC 9113 Section 10.5).
        /// </summary>
        public TimeSpan ReuseProbeIdleThreshold
        {
            get => _reuseProbeIdleThreshold;
            set
            {
                if (value < TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be between zero and int.MaxValue milliseconds.");
                _reuseProbeIdleThreshold = value;
            }
        }

        /// <summary>
        /// Returns a copy of these options.
        /// </summary>
        public Http2Options Clone()
        {
            return new Http2Options
            {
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
                TestPerStreamReceiveBufferBytesOverride = TestPerStreamReceiveBufferBytesOverride,
                TestMaxConnectionBufferedBytesOverride = TestMaxConnectionBufferedBytesOverride,
                TestStallTimeoutMillisecondsOverride = TestStallTimeoutMillisecondsOverride,
                TestMaintenanceIntervalMillisecondsOverride = TestMaintenanceIntervalMillisecondsOverride
            };
        }

        internal bool IsDefault()
        {
            return !_enablePush &&
                   _maxConcurrentStreams == 100 &&
                   _maxResponseBodySize == DefaultMaxResponseBodySize &&
                   _initialWindowSize == 65535 &&
                   _maxFrameSize == 16384 &&
                   _maxHeaderListSize == 64 * 1024 &&
                   _maxDecodedHeaderBytes == UHttpClientOptions.DefaultHttp2MaxDecodedHeaderBytes &&
                   _pingInterval == DefaultPingInterval &&
                   _pingTimeout == DefaultPingTimeout &&
                   !_enableHttp2ThroughConnectTunnels &&
                   _maxConnectionsPerOrigin == 1 &&
                   _reuseProbeIdleThreshold == TimeSpan.Zero &&
                   TestPerStreamReceiveBufferBytesOverride == 0 &&
                   TestMaxConnectionBufferedBytesOverride == 0 &&
                   TestStallTimeoutMillisecondsOverride == 0 &&
                   TestMaintenanceIntervalMillisecondsOverride == 0;
        }
    }
}
