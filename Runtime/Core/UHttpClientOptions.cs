using System;
using System.Collections.Generic;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Configuration options for <see cref="UHttpClient"/>.
    /// </summary>
    public class UHttpClientOptions
    {
        /// <summary>
        /// Default maximum decoded HTTP/2 header bytes per header block.
        /// </summary>
        public const int DefaultHttp2MaxDecodedHeaderBytes = 256 * 1024;

        /// <summary>
        /// Configuration for the TCP connection pool used by the default transport.
        /// </summary>
        public ConnectionPoolOptions ConnectionPool { get; set; } = new ConnectionPoolOptions();

        /// <summary>
        /// HTTP/2 specific client settings.
        /// </summary>
        public Http2Options Http2 { get; set; } = new Http2Options();

        /// <summary>
        /// Thresholds and buffer sizes used by buffered and streaming request/response paths.
        /// </summary>
        public StreamingOptions Streaming { get; set; } = new StreamingOptions();

        /// <summary>
        /// Base URL for resolving relative request URLs. When set, it must be an absolute
        /// <c>http://</c> or <c>https://</c> URI with a host; the <see cref="UHttpClient"/> constructor
        /// throws <see cref="ArgumentException"/> otherwise.
        /// </summary>
        public string BaseUrl { get; set; }

        /// <summary>
        /// Default timeout for requests. Defaults to 30 seconds in the Editor and on desktop, and 45 seconds on
        /// iOS and Android players.
        /// Can be overridden per-request via <see cref="UHttpRequest.WithTimeout(TimeSpan)"/>.
        /// For streaming responses the timeout ends when the response headers arrive or, over HTTP/2, when the
        /// upload of the request body ends, if that is later: a timeout that expires during such an upload stops
        /// it and fails a response body that is not complete yet with <see cref="UHttpErrorType.Timeout"/>.
        /// Later body reads are not bounded by it, so pass a
        /// <see cref="System.Threading.CancellationToken"/> to bound them, or set
        /// <see cref="StreamingOptions.StreamingResponseIdleTimeoutMs"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is zero, negative (other than
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>) or above <see cref="int.MaxValue"/>
        /// milliseconds.</exception>
        public TimeSpan DefaultTimeout
        {
            get => _defaultTimeout;
            set => _defaultTimeout = UHttpRequest.ValidateTimeout(value, nameof(value));
        }

        private TimeSpan _defaultTimeout = PlatformConfig.RecommendedTimeout;

        /// <summary>
        /// Default headers applied to every request.
        /// Request-level headers take precedence over defaults.
        /// </summary>
        public HttpHeaders DefaultHeaders { get; set; } = new HttpHeaders();

        /// <summary>
        /// Transport implementation to use. When null, the client picks one of two transports.
        /// </summary>
        /// <remarks>
        /// When <see cref="TlsBackend"/>, <see cref="ConnectionPool"/>, <see cref="Http2"/> or
        /// <see cref="Streaming"/> has been set to a non-default value, the client creates its own
        /// transport from those options through <see cref="HttpTransportFactory"/> and disposes it
        /// with the client. Otherwise it uses the process-wide shared
        /// <see cref="HttpTransportFactory.Default"/>, resolved on every dispatch, which the client
        /// never disposes.
        /// Supported values in 1.0 are TurboHTTP's own transports: a <c>RawSocketTransport</c>
        /// (TurboHTTP.Transport) and the TurboHTTP.Testing transports (<c>MockTransport</c>,
        /// <c>MockHttpServer.CreateTransport()</c>, <c>RecordReplayTransport</c>). Third-party
        /// <see cref="IHttpTransport"/> implementations are not supported in 1.0 (see
        /// <see cref="IHttpTransport"/>).
        /// </remarks>
        public IHttpTransport Transport { get; set; }

        /// <summary>
        /// Interceptor pipeline components, outermost first: index 0 sees the request first and the
        /// response last. The client adds nothing in front of this list on its own: only plugin
        /// interceptors registered with <see cref="InterceptorPlacement.Outermost"/> run before it and
        /// <see cref="InterceptorPlacement.Innermost"/> ones after it, and the Editor appends its
        /// request monitor while Play Mode is active (when TurboHTTP.Observability is present).
        /// The client rejects orders known to be unsafe with <see cref="System.ArgumentException"/>:
        /// a cache interceptor outside an auth interceptor, or a concurrency interceptor outside a
        /// retry interceptor (canonical order: Documentation~/Modules/Interceptors.md).
        /// </summary>
        public List<IHttpInterceptor> Interceptors { get; set; } = new List<IHttpInterceptor>();

        /// <summary>
        /// Max time to wait for plugin shutdown callbacks.
        /// Used by both <see cref="UHttpClient.UnregisterPluginAsync(string, System.Threading.CancellationToken)"/>
        /// and both dispose paths: <see cref="UHttpClient.DisposeAsync"/> waits at most this long per
        /// plugin before disposing interceptors and the transport, while the non-blocking
        /// <see cref="UHttpClient.Dispose()"/> starts the shutdowns with this timeout without waiting.
        /// Must be positive and at most <see cref="int.MaxValue"/> milliseconds, or
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>; the <see cref="UHttpClient"/>
        /// constructor throws <see cref="ArgumentOutOfRangeException"/> otherwise.
        /// </summary>
        public TimeSpan PluginShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Optional proxy settings (or environment resolution).
        /// </summary>
        public ProxySettings Proxy { get; set; }

        /// <summary>
        /// Whether this client may send cleartext traffic: <c>http://</c> requests and requests
        /// through an <c>http://</c> proxy. Defaults to
        /// <see cref="CleartextTrafficPolicy.DefaultAllowCleartext"/> (<see langword="false"/> on
        /// iOS and Android players, <see langword="true"/> in the Editor and on desktop). When it is
        /// <see langword="false"/>, or the installed <see cref="CleartextTrafficPolicy.PlatformPolicy"/>
        /// refuses the host, the transport throws <see cref="UHttpException"/>
        /// (<see cref="UHttpErrorType.InvalidRequest"/>) before it opens any socket. Raw sockets
        /// are not covered by iOS App Transport Security, so this option is the opt-in for
        /// cleartext on iOS. Proxy Basic credentials additionally require
        /// <see cref="ProxySettings.AllowPlaintextProxyAuth"/>.
        /// </summary>
        public bool AllowCleartext { get; set; } = CleartextTrafficPolicy.DefaultAllowCleartext;

        /// <summary>
        /// Whether to follow HTTP redirects automatically (default <c>true</c>). Applied only by
        /// <c>TurboHTTP.Middleware.RedirectInterceptor</c>, which must be in <see cref="Interceptors"/>:
        /// without it nothing follows redirects and a 3xx response is returned to the caller, whatever
        /// this option says.
        /// <para>
        /// Only a value that was assigned reaches the requests: while it is left unset, the client
        /// writes no redirect policy and the interceptor's own constructor default applies (#806).
        /// </para>
        /// <para>
        /// A client that sets this option to <c>true</c> explicitly but has no redirect interceptor writes a
        /// one-time diagnostic warning, because the setting has no effect. A default client (option left
        /// unset, no interceptor) logs nothing and returns 3xx responses as they are (#567).
        /// </para>
        /// </summary>
        public bool FollowRedirects
        {
            get => _followRedirects ?? DefaultFollowRedirects;
            set => _followRedirects = value;
        }

        /// <summary>
        /// Maximum number of redirects to follow (default 10). Applied by
        /// <c>TurboHTTP.Middleware.RedirectInterceptor</c> only; without it this option has no effect and
        /// a 3xx response is returned to the caller (see <see cref="FollowRedirects"/>). While it is left
        /// unset, the interceptor's own <c>defaultMaxRedirects</c> applies. Setting it never logs a warning.
        /// </summary>
        public int MaxRedirects
        {
            get => _maxRedirects ?? DefaultMaxRedirects;
            set => _maxRedirects = value;
        }

        private const bool DefaultFollowRedirects = true;
        private const int DefaultMaxRedirects = 10;

        // Null until assigned: the client writes request metadata only for an explicit value, so an
        // unset option leaves the redirect interceptor's constructor defaults in force (#806).
        private bool? _followRedirects;
        private int? _maxRedirects;

        /// <summary>The explicitly assigned <see cref="FollowRedirects"/>, or null when it was left unset.</summary>
        internal bool? ExplicitFollowRedirects => _followRedirects;

        /// <summary>The explicitly assigned <see cref="MaxRedirects"/>, or null when it was left unset.</summary>
        internal int? ExplicitMaxRedirects => _maxRedirects;

        /// <summary>
        /// Default for <see cref="MaxBufferedResponseBodySize"/>: 100 MB.
        /// </summary>
        public const long DefaultMaxBufferedResponseBodySize = 100L * 1024 * 1024;

        private long _maxBufferedResponseBodySize = DefaultMaxBufferedResponseBodySize;

        /// <summary>
        /// Maximum size, in bytes, of a response body that is collected into memory
        /// (<see cref="UHttpClient.SendBufferedAsync"/> and the other buffered APIs). A larger body fails the
        /// request with a non-retryable <see cref="UHttpErrorType.LimitExceeded"/> and the transfer is aborted.
        /// Defaults to 100 MB; 0 means unlimited. Streaming responses
        /// (<see cref="UHttpClient.SendStreamingAsync"/>) are not capped by this option, because their
        /// bytes do not accumulate in memory; <see cref="Http2Options.MaxResponseBodySize"/> is an
        /// optional transport cap for every HTTP/2 response.
        /// <para>
        /// A decoding interceptor applies its own size cap, independent of this option and to streaming
        /// responses too: <c>TurboHTTP.Middleware.DecompressionInterceptor</c> fails a gzip or deflate body
        /// whose decoded size (or known compressed length) passes its <c>maxDecompressedBodySizeBytes</c>
        /// constructor argument, 32 MB by default, with a non-retryable
        /// <see cref="UHttpErrorType.LimitExceeded"/> naming that limit. A streamed body fails mid-read, after
        /// the bytes below the cap were delivered. Raising this option does not raise that cap: pass a larger
        /// value to the interceptor's constructor (#773).
        /// </para>
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public long MaxBufferedResponseBodySize
        {
            get => _maxBufferedResponseBodySize;
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), "Must be non-negative.");
                _maxBufferedResponseBodySize = value;
            }
        }

        /// <summary>
        /// When true and <see cref="Transport"/> is set, the client will dispose
        /// the transport on <see cref="UHttpClient.Dispose()"/>. Has no effect
        /// when using the factory-provided default transport (singleton, never
        /// disposed by clients).
        /// Ownership transfers when the <see cref="UHttpClient"/> constructor is entered: if the
        /// constructor throws (a rejected configuration included), it disposes the transport before the
        /// exception propagates, so do not reuse that transport after a failed construction. When false,
        /// the transport is never disposed by the client, whether construction succeeds or fails.
        /// </summary>
        public bool DisposeTransport { get; set; }

        /// <summary>
        /// When true, the client disposes every <see cref="IDisposable"/> interceptor in
        /// <see cref="Interceptors"/> on <see cref="UHttpClient.Dispose()"/>, last to first, before
        /// an owned transport. Default false: the code that created the interceptors owns them.
        /// <see cref="Clone"/> shares interceptor instances, so several clients may use one cache,
        /// cookie or concurrency interceptor; set this only when the client is their sole user.
        /// Interceptors contributed by plugins belong to the plugin and are never disposed through
        /// this option.
        /// Ownership transfers when the <see cref="UHttpClient"/> constructor is entered: if the
        /// constructor throws (a rejected configuration included), it disposes these interceptors, last
        /// to first, before the exception propagates. When false they are never disposed by the client,
        /// whether construction succeeds or fails.
        /// </summary>
        public bool DisposeInterceptors { get; set; }

        /// <summary>
        /// TLS backend selection strategy.
        /// Default is Auto, which selects the best provider for the current platform.
        /// </summary>
        /// <remarks>
        /// - Auto: Uses SslStream. Auto never selects BouncyCastle and never switches providers
        ///   after a handshake failure; the error is reported to the caller.
        /// - SslStream: Force use of System.Net.Security.SslStream. Unity's SslStream has no ALPN,
        ///   so its connections use HTTP/1.1.
        /// - BouncyCastle: Force use of BouncyCastle TLS (negotiates ALPN everywhere; needed for
        ///   HTTP/2 on Unity).
        ///   Requires the <c>TURBOHTTP_BOUNCYCASTLE</c> scripting define symbol; without it every
        ///   TLS connection fails with a <see cref="UHttpException"/> whose inner exception is an
        ///   <see cref="System.InvalidOperationException"/> naming the define.
        /// 
        /// Neither backend can be used to accept a certificate the platform would reject; certificate
        /// pinning and custom validation callbacks are not part of this option.
        /// </remarks>
        public TlsBackend TlsBackend { get; set; } = TlsBackend.Auto;

        /// <summary>
        /// Creates a deep copy of these options. Headers and pipeline component lists are
        /// cloned; Transport is a shared reference (NOT snapshotted). Interceptor
        /// instances are shared references. Stateful interceptors are therefore
        /// shared across option clones by design; see <see cref="DisposeInterceptors"/> for who
        /// disposes them.
        /// </summary>
        public UHttpClientOptions Clone()
        {
            return new UHttpClientOptions
            {
                BaseUrl = BaseUrl,
                DefaultTimeout = DefaultTimeout,
                DefaultHeaders = DefaultHeaders?.Clone() ?? new HttpHeaders(),
                Transport = Transport,
                Interceptors = Interceptors != null ? new List<IHttpInterceptor>(Interceptors) : new List<IHttpInterceptor>(),
                PluginShutdownTimeout = PluginShutdownTimeout,
                Proxy = Proxy?.Clone(),
                AllowCleartext = AllowCleartext,
                // The backing fields, so an unset value stays unset in the clone (#806).
                _followRedirects = _followRedirects,
                _maxRedirects = _maxRedirects,
                DisposeTransport = DisposeTransport,
                DisposeInterceptors = DisposeInterceptors,
                TlsBackend = TlsBackend,
                MaxBufferedResponseBodySize = MaxBufferedResponseBodySize,
                ConnectionPool = ConnectionPool?.Clone() ?? new ConnectionPoolOptions(),
                Http2 = Http2?.Clone() ?? new Http2Options(),
                Streaming = Streaming?.Clone() ?? new StreamingOptions()
            };
        }
    }
}
