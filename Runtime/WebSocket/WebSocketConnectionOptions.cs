using System;
using System.Collections.Generic;
using System.Threading;
using TurboHTTP.Core;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Configuration for a WebSocket connection lifecycle.
    /// </summary>
    public sealed class WebSocketConnectionOptions
    {
        /// <summary>
        /// Maximum payload size of a single received frame. Default is 4 MB. A larger frame fails the
        /// connection with close code 1009. The limit applied is the smaller of this value and
        /// <see cref="MaxMessageSize"/> (a frame cannot exceed its message), so lowering
        /// <see cref="MaxMessageSize"/> alone also lowers the frame limit. It bounds received frames only;
        /// <see cref="FragmentationThreshold"/> sizes the frames this client sends.
        /// </summary>
        public int MaxFrameSize { get; set; } = WebSocketConstants.DefaultMaxFrameSize;

        /// <summary>
        /// The received-frame limit the connection applies: <see cref="MaxFrameSize"/> clamped to
        /// <see cref="MaxMessageSize"/> (#1143).
        /// </summary>
        internal int EffectiveMaxFrameSize => Math.Min(MaxFrameSize, MaxMessageSize);

        /// <summary>
        /// Maximum total size of a received message, single-frame or reassembled, and of its decompressed
        /// payload. Default is 4 MB. A larger message fails the connection with close code 1009 before its
        /// payload is buffered.
        /// </summary>
        public int MaxMessageSize { get; set; } = WebSocketConstants.DefaultMaxMessageSize;

        /// <summary>
        /// Maximum number of frames (fragments) one received message may arrive in. Default 4096. The
        /// message bytes are bounded by <see cref="MaxMessageSize"/>; this bounds a message that never ends
        /// in empty or tiny fragments (RFC 6455 section 5.4 sets no fragment limit). The fragment after the
        /// limit fails the connection with close code 1009. Raise it with <see cref="MaxMessageSize"/> for
        /// peers that send large messages in small frames.
        /// </summary>
        public int MaxFragmentCount { get; set; } = WebSocketConstants.DefaultMaxFragmentCount;

        /// <summary>
        /// Largest frame payload this client sends, default 64 KB: an outbound message (after compression)
        /// larger than this is sent as fragments of at most this size (RFC 6455 section 5.4 leaves the
        /// fragment size to the sender). It is independent of <see cref="MaxFrameSize"/>, which bounds
        /// received frames only.
        /// </summary>
        public int FragmentationThreshold { get; set; } = WebSocketConstants.DefaultFragmentationThreshold;

        /// <summary>
        /// Maximum number of incoming messages to buffer if not consumed fast enough. Like
        /// <see cref="ReceiveQueueMaxBytes"/>, it bounds the one receive delivery queue of a client.
        /// </summary>
        public int ReceiveQueueCapacity { get; set; } = WebSocketConstants.DefaultReceiveQueueCapacity;

        /// <summary>
        /// Maximum total payload bytes held by the receive delivery queue. Default is 8 MB.
        /// <see cref="WebSocketClient"/> and <see cref="ResilientWebSocketClient"/> hold one delivery queue each,
        /// across reconnects too; their connection hands messages to it through a one-message slot, so besides this
        /// budget at most three messages are in hand-off (the one being delivered to the queue, the one in the slot
        /// and the one the paused reader has assembled). A <see cref="WebSocketConnection"/> used
        /// directly applies the budget to its own queue. When the budget is reached the connection stops reading
        /// the socket until the application consumes messages (pull consumers); with <c>OnMessage</c> subscribers
        /// the oldest queued messages are dropped instead. An empty queue always admits one message, so a message
        /// up to <see cref="MaxMessageSize"/> is delivered even when it exceeds this budget.
        /// With <see cref="DeliverPooledMessages"/>, messages received while <c>OnMessage</c> has a subscriber do not
        /// enter the queue before the first receive call; those received before the first subscription do.
        /// </summary>
        public int ReceiveQueueMaxBytes { get; set; } = WebSocketConstants.DefaultReceiveQueueMaxBytes;

        /// <summary>
        /// Raises <c>OnMessage</c> with the received message itself instead of a copy of it. Default false: a handler
        /// gets a detached copy and may keep it. For event-only consumers that read each message inside the handler.
        /// </summary>
        /// <remarks>
        /// <para>
        /// When true, <see cref="WebSocketMessage.Data"/> is valid only until the <c>OnMessage</c> handlers return
        /// (an <c>async void</c> handler returns at its first incomplete await). The message is then disposed, also
        /// when a handler throws, and its buffer is reused for other data: a handler that keeps the payload must copy
        /// it (<see cref="WebSocketMessage.CreateDetachedCopy"/>). <see cref="WebSocketMessage.Text"/> is a string of
        /// its own and may be kept. All handlers get the same message, so one that disposes it empties it for the
        /// handlers after it. The Unity bridge keeps the buffer until its main-thread handler returned.
        /// </para>
        /// <para>
        /// While a handler is subscribed, the pull queue gets nothing until the first <c>ReceiveAsync</c> or
        /// <c>ReceiveAllAsync</c> read of the connection (of the session, for a
        /// <see cref="ResilientWebSocketClient"/>): messages before it are raised through <c>OnMessage</c> only. From
        /// then on the queue gets a copy of each message, with the limits and drop-oldest of the default mode.
        /// Messages received while no handler is subscribed are queued as in the default mode. They stay queued, with
        /// their pooled buffers, until a receive call takes them or the connection (or session) ends, so an event-only
        /// consumer subscribes before <c>ConnectAsync</c>.
        /// </para>
        /// <para>
        /// The Unity bridge (<c>UnityWebSocketBridge</c>) always counts as a subscribed handler, also while nobody
        /// subscribed to the bridge's own <c>OnMessage</c>: a pull consumer behind it does not get the messages
        /// received before its first receive call, and should leave this setting off.
        /// </para>
        /// </remarks>
        public bool DeliverPooledMessages { get; set; }

        /// <summary>
        /// Bound on each wait of the closing handshake (RFC 6455 section 7.1.1), default 5 s: sending the Close
        /// frame and receiving the peer's (a local close), sending the reply (a peer-initiated close), and then
        /// waiting for the server to close the TCP connection. When a bound expires the client closes the
        /// connection without waiting further. <see cref="TimeSpan.Zero"/> means no limit on every one
        /// of these paths: only the caller's cancellation token, <c>Abort</c> or disposal ends them.
        /// <c>DisposeAsync</c> bounds its whole close by this value, or by the 5 s default when it is zero, so
        /// disposal never waits on a silent peer indefinitely. At most <see cref="int.MaxValue"/> milliseconds
        /// (about 24.8 days); <see cref="Validate"/> rejects a larger value.
        /// </summary>
        public TimeSpan CloseHandshakeTimeout { get; set; } = WebSocketConstants.DefaultCloseHandshakeTimeout;

        /// <summary>
        /// Timeout for the initial HTTP upgrade handshake: greater than zero and at most <see cref="int.MaxValue"/>
        /// milliseconds (about 24.8 days).
        /// </summary>
        public TimeSpan HandshakeTimeout { get; set; } = WebSocketConstants.DefaultHandshakeTimeout;

        /// <summary>
        /// Largest HTTP upgrade response head accepted, in bytes: the status line, every header line and
        /// the blank line that ends them, line terminators included. Each line is also limited to 8192
        /// bytes, as in HTTP requests. A larger head fails the handshake with
        /// <see cref="WebSocketError.HandshakeFailed"/>. Raise it for servers or gateways that send large
        /// headers (for example several big Set-Cookie fields). Default 8192; valid range 1024 to 1048576.
        /// </summary>
        public int MaxHandshakeHeaderBytes { get; set; } = WebSocketHandshakeValidator.DefaultMaxResponseHeaderBytes;

        /// <summary>
        /// Interval for sending automated keep-alive pings (zero disables them). At most <see cref="int.MaxValue"/>
        /// milliseconds (about 24.8 days).
        /// </summary>
        public TimeSpan PingInterval { get; set; } = WebSocketConstants.DefaultPingInterval;

        /// <summary>
        /// Keep-alive deadline (default 10 s; zero disables pong checking). It bounds two waits:
        /// writing the keep-alive Ping (a Ping that cannot reach the wire within it, because a data write stalled
        /// on TCP backpressure holds the frame lock or the Ping write itself stalls, means the peer is not reading:
        /// the connection is aborted with <see cref="WebSocketError.PongTimeout"/> and the stalled send fails),
        /// and the reply after it is sent. Any bytes received from the peer during a window extend the wait by
        /// another window, since a Pong cannot overtake a frame in transit; a silent window gets a short grace
        /// re-check (at most one second, never longer than this timeout) before the peer is declared dead.
        /// At most <see cref="int.MaxValue"/> milliseconds (about 24.8 days).
        /// </summary>
        public TimeSpan PongTimeout { get; set; } = WebSocketConstants.DefaultPongTimeout;

        /// <summary>
        /// Collects connection metrics (default true). When false the connection creates no collector and counts
        /// nothing: <c>Metrics</c> returns <c>default(WebSocketMetrics)</c> (every counter and duration zero),
        /// <c>OnMetricsUpdated</c> is never raised, and <see cref="MetricsUpdateMessageInterval"/> and
        /// <see cref="MetricsUpdateInterval"/> have no effect. <see cref="EnableHealthMonitoring"/> still measures
        /// round trips and quality, but its throughput, derived from the metrics, stays zero.
        /// </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public bool EnableMetrics { get; set; } = true;

        /// <summary>
        /// Fire metrics update events every N message send/receive operations (0 = disable message-based trigger).
        /// </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public int MetricsUpdateMessageInterval { get; set; } = 100;

        /// <summary>
        /// Fire metrics update events at least this often (TimeSpan.Zero = disable time-based trigger).
        /// </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public TimeSpan MetricsUpdateInterval { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Enables connection health diagnostics (RTT windowing, throughput estimate, quality bands).
        /// </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public bool EnableHealthMonitoring
        {
            get => _healthMonitorFactory != null;

            // The only reference to the monitor's implementation (#1136): in a build that never calls this setter a
            // linker can drop WebSocketHealthMonitor. Clone copies the field, so it does not call the setter.
            set => _healthMonitorFactory = value ? bands => new WebSocketHealthMonitor(bands) : null;
        }

        private Func<ConnectionQualityBands, IWebSocketHealthMonitor> _healthMonitorFactory;

        /// <summary>A new health monitor, or null when <see cref="EnableHealthMonitoring"/> is off.</summary>
        internal IWebSocketHealthMonitor CreateHealthMonitor() => _healthMonitorFactory?.Invoke(QualityBands);

        /// <summary>
        /// Round-trip time and jitter limits that rate <see cref="ConnectionQuality"/> when
        /// <see cref="EnableHealthMonitoring"/> is on. Default <see cref="ConnectionQualityBands.Default"/>; must not
        /// be null.
        /// </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public ConnectionQualityBands QualityBands { get; set; } = ConnectionQualityBands.Default;

        /// <summary>
        /// Maximum time without an application message sent or received before the connection is closed as idle
        /// (default <see cref="TimeSpan.Zero"/>: disabled). It runs on its own timer, independent of
        /// <see cref="PingInterval"/>: on expiry the client sends a Close frame with 1001 (Going Away) and the
        /// connection ends with <see cref="WebSocketError.ConnectionClosed"/>; a Close that cannot be written within
        /// <see cref="CloseHandshakeTimeout"/> aborts the connection. Control frames (Ping, Pong) do not count as
        /// activity; messages waiting for the application to read them do.
        /// </summary>
        public TimeSpan IdleTimeout { get; set; } = TimeSpan.Zero;

        /// <summary>
        /// DNS timeout used by transports that resolve hostnames manually.
        /// </summary>
        public int DnsTimeoutMs { get; set; } = 10000;

        /// <summary>
        /// Optional socket connect timeout. Use <see cref="Timeout.InfiniteTimeSpan"/> to disable; any other value
        /// is at most <see cref="int.MaxValue"/> milliseconds (about 24.8 days).
        /// </summary>
        public TimeSpan ConnectTimeout { get; set; } = Timeout.InfiniteTimeSpan;

        /// <summary>Subprotocols offered in <c>Sec-WebSocket-Protocol</c>, in preference order; the server's choice is <see cref="IWebSocketClient.SubProtocol"/>.</summary>
        public IReadOnlyList<string> SubProtocols { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Not supported: must stay empty. Raw extension offers have no implementation behind them, so a
        /// server accepting one could not be honoured (RFC 6455 section 9.1). <see cref="Validate"/> rejects
        /// any non-blank entry; use <see cref="WithExtension"/> or <see cref="WithCompression()"/> instead.
        /// </summary>
        public IReadOnlyList<string> Extensions { get; set; } = Array.Empty<string>();

        /// <summary>Factories for the structured extensions to offer; each connection creates fresh instances. Prefer <see cref="WithExtension"/> and <see cref="WithCompression()"/>.</summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public IReadOnlyList<Func<IWebSocketExtension>> ExtensionFactories { get; set; } =
            Array.Empty<Func<IWebSocketExtension>>();

        /// <summary>
        /// When true, at least one configured structured extension must be successfully negotiated.
        /// If negotiation fails or none are negotiated, the client fails with close code 1010.
        /// </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public bool RequireNegotiatedExtensions { get; set; }

        /// <summary>Extra headers sent with the upgrade request.</summary>
        public HttpHeaders CustomHeaders { get; set; } = new HttpHeaders();

        /// <summary>
        /// Optional TLS provider override. Expected runtime type in transport assembly:
        /// TurboHTTP.Transport.Tls.ITlsProvider.
        /// </summary>
        /// <remarks>
        /// <para><b>Security (#919).</b> When set, this provider replaces the built-in TLS providers for
        /// <c>wss://</c> connections made with these options, and the connection trusts whatever stream
        /// it returns: no other layer checks the server again. The provider alone is responsible for
        /// certificate path validation against trusted anchors, host-name validation of the leaf
        /// (subjectAltName only, RFC 9525 section 6), a TLS 1.2 minimum, and a bounded handshake that
        /// stops when the token passed to it fires (<see cref="HandshakeTimeout"/>); the full contract is
        /// in the <c>ITlsProvider</c> remarks. A provider that accepts every certificate (for example
        /// one written for local testing) makes these connections unauthenticated.</para>
        /// <para>Leave it <see langword="null"/> unless you need a TLS implementation of your own: the
        /// built-in providers are chosen with <see cref="TlsBackend"/>, and they can only be selected,
        /// not relaxed. This property is not a supported way to add trust exceptions or certificate
        /// pinning (#117).</para>
        /// </remarks>
        public object TlsProvider { get; set; }

        /// <summary>
        /// TLS backend for <c>wss://</c> connections. A value other than <see cref="TlsBackend.Auto"/>
        /// (the default) wins over the backend the transport was created with; <see cref="TlsBackend.Auto"/>
        /// leaves that choice to the transport (for <c>RawSocketWebSocketTransport</c>, its constructor
        /// argument, #1091). <see cref="TlsProvider"/>, when set, overrides both.
        /// </summary>
        public TlsBackend TlsBackend { get; set; } = TlsBackend.Auto;

        /// <summary>
        /// Socket I/O implementation of this connection, for <c>ws://</c> and <c>wss://</c>, direct or through a
        /// proxy. Defaults to <see cref="SocketIoMode.NetworkStream"/> for maximum compatibility. Independent of
        /// <see cref="ConnectionPoolOptions.SocketIoMode"/>, which covers HTTP only. Honoured by
        /// <c>RawSocketWebSocketTransport</c>; a custom <see cref="IWebSocketTransport"/> may ignore it.
        /// </summary>
        /// <remarks>
        /// <para><see cref="SocketIoMode.PollSelect"/> runs one dedicated thread per connection for as long as the
        /// connection is open. An open WebSocket always has a receive pending, so that thread wakes about 50 times per
        /// second even when no message arrives: use it for a few connections, not for many. Code that continues after
        /// an awaited call without a synchronization context can run on that thread; the connection receives nothing
        /// while such code blocks.</para>
        /// <para><see cref="SocketIoMode.Saea"/> is the mode for fewer allocations; #1812 has the measured bytes per
        /// read.</para>
        /// <para><see cref="SocketIoMode.Saea"/> and <see cref="SocketIoMode.PollSelect"/> are not yet validated for
        /// WebSocket connections on an IL2CPP player (#2012).</para>
        /// </remarks>
        public SocketIoMode SocketIoMode { get; set; } = SocketIoMode.NetworkStream;

        /// <summary>
        /// HTTP CONNECT proxy for the connection; <see cref="WebSocketProxySettings.None"/> connects directly. To use
        /// the <see cref="TurboHTTP.Core.ProxySettings"/> of an HTTP client, assign
        /// <see cref="WebSocketProxySettings.FromProxySettings"/>.
        /// </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public WebSocketProxySettings ProxySettings { get; set; } = WebSocketProxySettings.None;

        /// <summary>
        /// Whether this connection may use cleartext: a <c>ws://</c> URI, or the leg to an
        /// <c>http://</c> proxy (which also carries proxy Basic credentials in the clear).
        /// Defaults to <see cref="CleartextTrafficPolicy.DefaultAllowCleartext"/>
        /// (<see langword="false"/> on iOS and Android players, <see langword="true"/> in the
        /// Editor and on desktop). When it is <see langword="false"/>, or the installed
        /// <see cref="CleartextTrafficPolicy.PlatformPolicy"/> refuses the host, the connect throws
        /// <see cref="WebSocketException"/> with <see cref="WebSocketError.CleartextNotPermitted"/>
        /// (not retryable) before the <see cref="IWebSocketTransport"/> is called, whichever transport the
        /// client uses. <c>RawSocketWebSocketTransport</c> also applies the policy itself, before any DNS
        /// lookup or socket, when it is called directly; another transport called outside a client must
        /// apply it itself (<see cref="CleartextTrafficPolicy.IsPermitted(string, bool)"/>).
        /// </summary>
        public bool AllowCleartext { get; set; } = CleartextTrafficPolicy.DefaultAllowCleartext;

        /// <summary>Automatic reconnect policy, honoured only by <see cref="ResilientWebSocketClient"/>: <see cref="WebSocketClient"/> rejects an enabled policy, and <see cref="WebSocketClient.Create"/> returns a resilient client for one.</summary>
        public WebSocketReconnectPolicy ReconnectPolicy { get; set; } = WebSocketReconnectPolicy.None;

        /// <summary>Sets <see cref="ReconnectPolicy"/> (null means <see cref="WebSocketReconnectPolicy.None"/>) and returns this instance.</summary>
        public WebSocketConnectionOptions WithReconnection(WebSocketReconnectPolicy policy)
        {
            ReconnectPolicy = policy ?? WebSocketReconnectPolicy.None;
            return this;
        }

        /// <summary>Appends <paramref name="factory"/> to <see cref="ExtensionFactories"/> and returns this instance.</summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public WebSocketConnectionOptions WithExtension(Func<IWebSocketExtension> factory)
        {
            if (factory == null)
                throw new ArgumentNullException(nameof(factory));

            var factories = ExtensionFactories != null
                ? new List<Func<IWebSocketExtension>>(ExtensionFactories)
                : new List<Func<IWebSocketExtension>>();
            factories.Add(factory);
            ExtensionFactories = factories;
            return this;
        }

        /// <summary>Offers permessage-deflate (RFC 7692, experimental) with default options and returns this instance. Inbound messages are decompressed up to the <see cref="MaxMessageSize"/> in effect when the connection is opened, whether it was set before or after this call.</summary>
        public WebSocketConnectionOptions WithCompression()
        {
            return WithCompression(PerMessageDeflateOptions.Default);
        }

        /// <summary>Like <see cref="WithCompression()"/>, and sets <see cref="RequireNegotiatedExtensions"/> so the connection fails with close code 1010 if the server declines compression.</summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        public WebSocketConnectionOptions WithRequiredCompression()
        {
            RequireNegotiatedExtensions = true;
            return WithCompression(PerMessageDeflateOptions.Default);
        }

        /// <summary>Offers permessage-deflate (RFC 7692, experimental) with <paramref name="options"/> (null means defaults) and returns this instance. Inbound messages are decompressed up to the <see cref="MaxMessageSize"/> in effect when the connection is opened, whether it was set before or after this call.</summary>
        public WebSocketConnectionOptions WithCompression(PerMessageDeflateOptions options)
        {
            var effectiveOptions = options ?? PerMessageDeflateOptions.Default;

            // The limit is not captured here: the connection applies its own MaxMessageSize when it creates the
            // extension (#1141).
            return WithExtension(() => PerMessageDeflateExtension.CreateWithConnectionLimit(effectiveOptions));
        }

        /// <summary>Returns a copy. Lists and <see cref="CustomHeaders"/> are copied; <see cref="TlsProvider"/>, <see cref="ProxySettings"/>, <see cref="ReconnectPolicy"/> and <see cref="QualityBands"/> are shared (the settings, policy and bands are immutable).</summary>
        public WebSocketConnectionOptions Clone()
        {
            return new WebSocketConnectionOptions
            {
                MaxFrameSize = MaxFrameSize,
                MaxMessageSize = MaxMessageSize,
                MaxFragmentCount = MaxFragmentCount,
                FragmentationThreshold = FragmentationThreshold,
                ReceiveQueueCapacity = ReceiveQueueCapacity,
                ReceiveQueueMaxBytes = ReceiveQueueMaxBytes,
                DeliverPooledMessages = DeliverPooledMessages,
                CloseHandshakeTimeout = CloseHandshakeTimeout,
                HandshakeTimeout = HandshakeTimeout,
                MaxHandshakeHeaderBytes = MaxHandshakeHeaderBytes,
                PingInterval = PingInterval,
                PongTimeout = PongTimeout,
                EnableMetrics = EnableMetrics,
                MetricsUpdateMessageInterval = MetricsUpdateMessageInterval,
                MetricsUpdateInterval = MetricsUpdateInterval,
                _healthMonitorFactory = _healthMonitorFactory,
                QualityBands = QualityBands,
                IdleTimeout = IdleTimeout,
                DnsTimeoutMs = DnsTimeoutMs,
                ConnectTimeout = ConnectTimeout,
                SubProtocols = SubProtocols != null ? new List<string>(SubProtocols) : Array.Empty<string>(),
                Extensions = Extensions != null ? new List<string>(Extensions) : Array.Empty<string>(),
                ExtensionFactories = ExtensionFactories != null
                    ? new List<Func<IWebSocketExtension>>(ExtensionFactories)
                    : Array.Empty<Func<IWebSocketExtension>>(),
                RequireNegotiatedExtensions = RequireNegotiatedExtensions,
                CustomHeaders = CustomHeaders?.Clone() ?? new HttpHeaders(),
                TlsProvider = TlsProvider,
                TlsBackend = TlsBackend,
                SocketIoMode = SocketIoMode,
                ProxySettings = ProxySettings ?? WebSocketProxySettings.None,
                AllowCleartext = AllowCleartext,
                ReconnectPolicy = ReconnectPolicy
            };
        }

        /// <summary>
        /// Largest delay a timer accepts (#1142): <c>CancellationTokenSource.CancelAfter</c>, its constructor and
        /// <c>Task.Delay</c> throw <see cref="ArgumentOutOfRangeException"/> above <see cref="int.MaxValue"/>
        /// milliseconds (about 24.8 days) on Mono and IL2CPP.
        /// </summary>
        internal static readonly TimeSpan MaxTimerDelay = TimeSpan.FromTicks(int.MaxValue * TimeSpan.TicksPerMillisecond);

        private static void ThrowIfAboveTimerLimit(TimeSpan value, string name, string hint)
        {
            if (value > MaxTimerDelay)
            {
                throw new ArgumentOutOfRangeException(
                    name,
                    "Must be <= int.MaxValue milliseconds (about 24.8 days)." + hint);
            }
        }

        /// <summary>Throws <see cref="ArgumentException"/> (or <see cref="ArgumentOutOfRangeException"/>) when a setting is out of range or unsupported.</summary>
        public void Validate()
        {
            if (MaxFrameSize < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxFrameSize), "Must be > 0.");
            if (MaxMessageSize < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxMessageSize), "Must be > 0.");
            if (MaxFragmentCount < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxFragmentCount), "Must be > 0.");
            if (FragmentationThreshold < 1)
                throw new ArgumentOutOfRangeException(nameof(FragmentationThreshold), "Must be > 0.");
            if (ReceiveQueueCapacity < 1)
                throw new ArgumentOutOfRangeException(nameof(ReceiveQueueCapacity), "Must be > 0.");
            if (ReceiveQueueMaxBytes < 1)
                throw new ArgumentOutOfRangeException(nameof(ReceiveQueueMaxBytes), "Must be > 0.");
            if (DnsTimeoutMs < 1)
                throw new ArgumentOutOfRangeException(nameof(DnsTimeoutMs), "Must be > 0.");
            if (CloseHandshakeTimeout < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(CloseHandshakeTimeout), "Must be >= 0.");
            ThrowIfAboveTimerLimit(CloseHandshakeTimeout, nameof(CloseHandshakeTimeout), " Use TimeSpan.Zero for no limit.");
            if (HandshakeTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(HandshakeTimeout), "Must be > 0.");
            ThrowIfAboveTimerLimit(HandshakeTimeout, nameof(HandshakeTimeout), string.Empty);
            if (MaxHandshakeHeaderBytes < WebSocketHandshakeValidator.MinResponseHeaderBytes
                || MaxHandshakeHeaderBytes > WebSocketHandshakeValidator.MaxResponseHeaderBytesLimit)
                throw new ArgumentOutOfRangeException(nameof(MaxHandshakeHeaderBytes), "Must be between 1024 and 1048576.");
            if (PingInterval < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(PingInterval), "Must be >= 0.");
            ThrowIfAboveTimerLimit(PingInterval, nameof(PingInterval), " Use TimeSpan.Zero to disable keep-alive pings.");
            if (PongTimeout < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(PongTimeout), "Must be >= 0.");
            ThrowIfAboveTimerLimit(PongTimeout, nameof(PongTimeout), " Use TimeSpan.Zero to disable pong checking.");
            if (MetricsUpdateMessageInterval < 0)
                throw new ArgumentOutOfRangeException(nameof(MetricsUpdateMessageInterval), "Must be >= 0.");
            if (MetricsUpdateInterval < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(MetricsUpdateInterval), "Must be >= 0.");
            if (IdleTimeout < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(IdleTimeout), "Must be >= 0.");

            if (ConnectTimeout != Timeout.InfiniteTimeSpan && ConnectTimeout < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ConnectTimeout), "Must be >= 0 or Timeout.InfiniteTimeSpan.");
            ThrowIfAboveTimerLimit(ConnectTimeout, nameof(ConnectTimeout), " Use Timeout.InfiniteTimeSpan for no limit.");
            if (SocketIoMode != SocketIoMode.NetworkStream && SocketIoMode != SocketIoMode.Saea && SocketIoMode != SocketIoMode.PollSelect)
                throw new ArgumentOutOfRangeException(nameof(SocketIoMode), "Unknown SocketIoMode value.");

            // FragmentationThreshold sizes outbound frames and MaxFrameSize bounds inbound ones, so they are not
            // compared; a MaxFrameSize above MaxMessageSize is clamped, not rejected (#1143).
            long maxMessageByFragments = (long)EffectiveMaxFrameSize * MaxFragmentCount;
            if (MaxMessageSize > maxMessageByFragments)
                throw new ArgumentException("MaxMessageSize must be <= MaxFrameSize * MaxFragmentCount.");

            if (ReconnectPolicy == null)
                throw new ArgumentNullException(nameof(ReconnectPolicy), "Reconnect policy cannot be null.");

            if (QualityBands == null)
                throw new ArgumentNullException(nameof(QualityBands), "QualityBands cannot be null.");

            if (ProxySettings == null)
                throw new ArgumentNullException(nameof(ProxySettings), "ProxySettings cannot be null.");

            if (SubProtocols != null)
            {
                for (int i = 0; i < SubProtocols.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(SubProtocols[i]))
                        continue;

                    string token = SubProtocols[i].Trim();
                    if (!WebSocketExtensionOffer.IsValidToken(token))
                    {
                        throw new ArgumentException(
                            "Sub-protocol entry is not a valid HTTP token: " + token,
                            nameof(SubProtocols));
                    }
                }
            }

            if (Extensions != null)
            {
                for (int i = 0; i < Extensions.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(Extensions[i]))
                    {
                        throw new ArgumentException(
                            "Raw extension offers are not supported; configure extensions with WithExtension " +
                            "or WithCompression.",
                            nameof(Extensions));
                    }
                }
            }

            if (ExtensionFactories != null)
            {
                for (int i = 0; i < ExtensionFactories.Count; i++)
                {
                    if (ExtensionFactories[i] == null)
                    {
                        throw new ArgumentException(
                            "ExtensionFactories must not contain null entries.",
                            nameof(ExtensionFactories));
                    }
                }
            }

            if (RequireNegotiatedExtensions &&
                (ExtensionFactories == null || ExtensionFactories.Count == 0))
            {
                throw new ArgumentException(
                    "RequireNegotiatedExtensions requires at least one ExtensionFactories entry.");
            }
        }
    }
}
