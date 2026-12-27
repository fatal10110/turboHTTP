#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport
{
    /// <summary>
    /// Default <see cref="IHttpTransport"/> implementation using raw TCP sockets
    /// with custom HTTP/1.1 serialization and parsing.
    /// Wires together <see cref="TcpConnectionPool"/>, <see cref="Http11RequestSerializer"/>,
    /// and <see cref="Http11ResponseParser"/>.
    /// </summary>
    // The dispatch itself is in RawSocketTransport.Dispatch.cs.
    public sealed partial class RawSocketTransport : IHttpTransport
    {
        private readonly TcpConnectionPool _pool;
        // False: the caller disposes _pool, and Dispose ends only this transport's own work on it (#663).
        private readonly bool _ownsPool;

        /// <summary>The connection pool this transport dispatches through (test seam, #808).</summary>
        internal TcpConnectionPool Pool => _pool;

        private readonly Http2ConnectionManager _h2Manager;

        // Asked by the pool once a request that waited for the per-host permit got it: true when an
        // HTTP/2 connection the request can use was published meanwhile, so it skips its dial (#736).
        private readonly Func<string, int, bool> _h2UsableAfterPermitWait;
        // Http2Options.Enabled (#707), fixed at construction: false offers no h2 and looks for no h2 connection.
        private readonly bool _http2Enabled;
        private readonly StreamingOptions _streamingOptions;
        // The proxy hop: forward connection, CONNECT tunnel, Basic proxy auth, tunnel pool keys (#826).
        private readonly ProxyConnector _proxyConnector;
        // The one hand-off of a connection that negotiated h2, with its dial fallback (#826).
        private readonly Http2HandOff _h2HandOff;
        // One sender per protocol and the proxy routing over them (#182); none refers back to the transport.
        private readonly Http2Dispatcher _h2Dispatcher;
        private readonly Http11Dispatcher _http11Dispatcher;
        private readonly ProxyDispatcher _proxyDispatcher;
        private int _disposed; // 0 = not disposed, 1 = disposed (Interlocked for atomic CAS)

        // Linked into every dispatch's token and cancelled first by Dispose, so requests in flight fail
        // promptly (#858). Never disposed itself: a dispatch racing Dispose may still link to its token.
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();

        /// <summary>
        /// Creates a transport with default <see cref="Http2Options"/> and <see cref="StreamingOptions"/>.
        /// </summary>
        /// <param name="pool">Connection pool; null creates one capped at 16 connections per host in the
        /// Editor and on desktop, 8 on iOS/Android players (#808). The transport takes ownership of the pool,
        /// including one you pass, and disposes it in <see cref="Dispose"/>. To share a pool, use
        /// <see cref="RawSocketTransport(TcpConnectionPool, Http2Options, StreamingOptions, bool)"/>.</param>
        /// <param name="tlsBackend">TLS backend of the pool created when <paramref name="pool"/> is null.
        /// A pool you pass keeps the backend it was built with, for direct and CONNECT tunnel handshakes alike (#918).</param>
        public RawSocketTransport(TcpConnectionPool pool = null, TlsBackend tlsBackend = TlsBackend.Auto)
            : this(pool, tlsBackend, new Http2Options(), new StreamingOptions())
        {
        }

        /// <summary>
        /// Creates a transport with explicit HTTP/2 options and default <see cref="StreamingOptions"/>.
        /// </summary>
        /// <param name="pool">Connection pool; null creates one. The transport takes ownership of the pool,
        /// including one you pass, and disposes it in <see cref="Dispose"/>. To share a pool, use
        /// <see cref="RawSocketTransport(TcpConnectionPool, Http2Options, StreamingOptions, bool)"/>.</param>
        /// <param name="tlsBackend">TLS backend of the pool created when <paramref name="pool"/> is null.
        /// A pool you pass keeps the backend it was built with, for direct and CONNECT tunnel handshakes alike (#918).</param>
        /// <param name="http2Options">HTTP/2 settings; must not be null.</param>
        /// <exception cref="ArgumentNullException"><paramref name="http2Options"/> is null.</exception>
        public RawSocketTransport(
            TcpConnectionPool pool,
            TlsBackend tlsBackend,
            Http2Options http2Options)
            : this(pool, tlsBackend, http2Options, new StreamingOptions())
        {
        }

        /// <summary>
        /// Creates a transport with explicit HTTP/2 and streaming options. Both option objects are
        /// copied, so later changes to the instances you pass have no effect.
        /// </summary>
        /// <param name="pool">Connection pool; null creates one capped at 16 connections per host in the
        /// Editor and on desktop, 8 on iOS/Android players (#808). The transport takes ownership of the pool,
        /// including one you pass, and disposes it in <see cref="Dispose"/>. To share a pool, use
        /// <see cref="RawSocketTransport(TcpConnectionPool, Http2Options, StreamingOptions, bool)"/>.</param>
        /// <param name="tlsBackend">TLS backend of the pool created when <paramref name="pool"/> is null.
        /// A pool you pass keeps the backend it was built with, for direct and CONNECT tunnel handshakes alike (#918).</param>
        /// <param name="http2Options">HTTP/2 settings; must not be null.</param>
        /// <param name="streamingOptions">Buffer sizes and thresholds for streaming bodies; must not be null.</param>
        /// <exception cref="ArgumentNullException">An options argument is null.</exception>
        public RawSocketTransport(
            TcpConnectionPool pool,
            TlsBackend tlsBackend,
            Http2Options http2Options,
            StreamingOptions streamingOptions)
            : this(pool, tlsBackend, http2Options, streamingOptions, ownsPool: true)
        {
        }

        /// <summary>
        /// Creates a transport on an existing pool and says who disposes that pool. With
        /// <paramref name="ownsPool"/> false several transports can share one pool, for example to use
        /// different <see cref="Http2Options"/>. Both option objects are copied. TLS handshakes, direct and
        /// inside CONNECT tunnels, use the backend the pool was built with, so there is none to pass here.
        /// </summary>
        /// <remarks>
        /// Transports on one pool share its idle HTTP/1.1 connections and its per-host connection limit.
        /// HTTP/2 connections are never shared: each transport opens and closes its own.
        /// </remarks>
        /// <param name="pool">Connection pool; must not be null.</param>
        /// <param name="http2Options">HTTP/2 settings; must not be null.</param>
        /// <param name="streamingOptions">Buffer sizes and thresholds for streaming bodies; must not be null.</param>
        /// <param name="ownsPool">True (the default): <see cref="Dispose"/> disposes the pool. False: the pool
        /// stays usable, and you dispose it after the last transport that uses it. <see cref="Dispose"/> then
        /// closes only the connections this transport's requests and response bodies hold, and leaves idle
        /// connections in the pool.</param>
        /// <exception cref="ArgumentNullException"><paramref name="pool"/> or an options argument is null.</exception>
        public RawSocketTransport(
            TcpConnectionPool pool,
            Http2Options http2Options,
            StreamingOptions streamingOptions,
            bool ownsPool = true)
            : this(
                pool ?? throw new ArgumentNullException(nameof(pool)),
                TlsBackend.Auto, // not read: it configures only a pool created here
                http2Options,
                streamingOptions,
                ownsPool)
        {
        }

        private RawSocketTransport(
            TcpConnectionPool pool,
            TlsBackend createdPoolTlsBackend,
            Http2Options http2Options,
            StreamingOptions streamingOptions,
            bool ownsPool)
        {
            if (http2Options == null)
            {
                throw new ArgumentNullException(nameof(http2Options));
            }
            if (streamingOptions == null)
            {
                throw new ArgumentNullException(nameof(streamingOptions));
            }

            _pool = pool ?? new TcpConnectionPool(new ConnectionPoolOptions(), createdPoolTlsBackend);
            _ownsPool = ownsPool;
            _streamingOptions = streamingOptions.Clone();
            // #820: the transport's own copy, so a later change to the caller's instance neither reaches
            // connections being created (the manager hands its options to every new connection) nor
            // races their reads. Every HTTP/2 setting below is read from this copy.
            var h2Options = http2Options.Clone();
            _h2Manager = new Http2ConnectionManager(h2Options, _streamingOptions, _pool.ConnectionIdleTimeout);
            _http2Enabled = h2Options.Enabled;
            // Also true once the origin requires HTTP/1.1 (#707): the caller looks again and dials for it.
            _h2UsableAfterPermitWait = (h, p) =>
            {
                var origin = RouteKey.Direct(h, p);
                return _h2Manager.RequiresHttp11(origin) || _h2Manager.GetIfExists(origin) != null;
            };
            _h2HandOff = new Http2HandOff(_h2Manager);
            // EnableHttp2ThroughConnectTunnels (#103) is fixed here; read-only afterwards.
            // The pool owns the TLS backend for direct and tunnelled handshakes alike (#918).
            _proxyConnector = new ProxyConnector(
                _pool,
                h2Options.Enabled && h2Options.EnableHttp2ThroughConnectTunnels);
            _h2Dispatcher = new Http2Dispatcher(_h2Manager, _h2HandOff, _lifetimeCts.Token);
            _http11Dispatcher = new Http11Dispatcher(
                _pool, _ownsPool, _streamingOptions, _proxyConnector, _h2Dispatcher, _lifetimeCts.Token);
            _proxyDispatcher = new ProxyDispatcher(
                _proxyConnector, _h2Manager, _h2HandOff, _h2Dispatcher, _http11Dispatcher);
        }

        /// <summary>
        /// Explicitly register this transport with <see cref="HttpTransportFactory"/>.
        /// Not needed in normal usage: TurboHTTP's startup bootstrap (TurboHTTP.Complete) calls it
        /// at <c>RuntimeInitializeLoadType.SubsystemRegistration</c>. Call it at startup when that
        /// assembly is excluded from the build, or after <see cref="HttpTransportFactory.Reset"/>.
        /// Idempotent: while this transport is already the registered one, a further call keeps
        /// the current <see cref="HttpTransportFactory.Default"/> instance, so clients created
        /// earlier keep sharing it and no created default is dropped undisposed. It replaces any
        /// other registration (a custom factory or <see cref="HttpTransportFactory.SetForTesting"/>).
        /// The registered options factory (<see cref="HttpTransportFactory.CreateWithOptions(TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions)"/>)
        /// throws <see cref="ArgumentNullException"/> for a null <see cref="ConnectionPoolOptions"/>,
        /// <see cref="Http2Options"/> or <see cref="StreamingOptions"/>, before it creates a connection pool.
        /// Each call also starts a new TLS diagnostics session: the SslStream viability recorded so far
        /// (<see cref="Tls.TlsPlatformCapabilitySummary.IsSystemTlsKnownBroken"/>) is cleared, so with
        /// Enter Play Mode without a domain reload a session does not report the previous one's
        /// failures (#935). It never changes which TLS provider is used.
        /// </summary>
        public static void EnsureRegistered()
        {
            TlsProviderSelector.ResetProbeState();
            HttpTransportFactory.RegisterUnlessCurrent(
                Registration.Default,
                Registration.WithBackend,
                Registration.WithOptions,
                Registration.Capabilities);
        }

        // The factories live in static fields so every EnsureRegistered call passes the same
        // delegate instances and HttpTransportFactory can recognize its own registration (#275).
        internal static class Registration
        {
            internal static readonly Func<IHttpTransport> Default = () => new RawSocketTransport();

            internal static readonly Func<TlsBackend, IHttpTransport> WithBackend =
                tlsBackend => new RawSocketTransport(tlsBackend: tlsBackend);

            internal static readonly Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport>
                WithOptions = CreateWithOptions;

            // #820: every argument is checked before the pool exists, so a null fails with
            // ArgumentNullException (not a NullReferenceException) and leaves no undisposed pool behind.
            internal static IHttpTransport CreateWithOptions(
                TlsBackend tlsBackend,
                ConnectionPoolOptions poolOptions,
                Http2Options http2Options,
                StreamingOptions streamingOptions)
            {
                if (poolOptions == null)
                    throw new ArgumentNullException(nameof(poolOptions));
                if (http2Options == null)
                    throw new ArgumentNullException(nameof(http2Options));
                if (streamingOptions == null)
                    throw new ArgumentNullException(nameof(streamingOptions));

                return new RawSocketTransport(
                    pool: new TcpConnectionPool(poolOptions, tlsBackend),
                    tlsBackend: tlsBackend,
                    http2Options: http2Options,
                    streamingOptions: streamingOptions);
            }

            internal static readonly Func<TransportCapabilities> Capabilities = ProbeCapabilities;
        }

        // HTTP/2 needs ALPN: SslStream negotiates it on this runtime (never on Unity's runtimes), or
        // the BouncyCastle provider is present and usable (never on Linux, which has no certificate
        // verifier for it, #934). Read lazily (HttpTransportFactory.Capabilities), so registration at startup does
        // not initialize the TLS providers.
        private static TransportCapabilities ProbeCapabilities()
        {
            return CapabilitiesFor(
                SslStreamTlsProvider.Instance.IsAlpnSupported(),
                TlsProviderSelector.IsBouncyCastleAvailable());
        }

        internal static TransportCapabilities CapabilitiesFor(bool sslStreamAlpn, bool bouncyCastleAvailable)
        {
            return sslStreamAlpn || bouncyCastleAvailable ? TransportCapabilities.Http2 : TransportCapabilities.None;
        }

        // Forwarders to ProxyConnector for the existing tests that reach these members by name or by
        // reflection (#826 keeps those tests unchanged).
        internal string[] ConnectTunnelAlpnProtocols => _proxyConnector.ConnectTunnelAlpnProtocols;

        internal static void RebindConnectTunnelLease(
            ConnectionLease lease,
            string targetHost,
            int targetPort,
            string tunnelPoolKey,
            TlsResult tlsResult) =>
            ProxyConnector.RebindConnectTunnelLease(lease, targetHost, targetPort, tunnelPoolKey, tlsResult);

        internal Task<TlsResult> EstablishConnectTunnelAsync(
            Stream proxyStream,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            bool includeAuth,
            CancellationToken ct) =>
            _proxyConnector.EstablishConnectTunnelAsync(proxyStream, targetHost, targetPort, proxy, includeAuth, ct);

        internal static Task<bool> TryDrainProxyChallengeBodyAsync(ParsedResponseHead head, CancellationToken ct) =>
            ProxyConnector.TryDrainProxyChallengeBodyAsync(head, ct);

        // Forwarders to the types that own these rules, for the callers that name them here: the tests, and
        // the WebSocket transport for MapTlsFailure (#182). The transport itself calls the owners.
        internal const int MaxH2UnprocessedRetries = Http2ReplayPolicy.MaxH2UnprocessedRetries;

        internal static bool ShouldRetryH2Request(
            Http2RetryableRequestException failure,
            UHttpRequest request,
            int attempt,
            CancellationToken ct) =>
            Http2ReplayPolicy.ShouldRetryH2Request(failure, request, attempt, ct);

        internal static Http2RetryableRequestException FindH2Retryable(Exception failure) =>
            Http2ReplayPolicy.FindH2Retryable(failure);

        internal static Exception MapDispatchAttemptFailure(
            Exception ex,
            UHttpRequest request,
            RequestContext context,
            CancellationTokenSource timeoutCts,
            CancellationToken cancellationToken,
            bool transportDisposed = false) =>
            DispatchFailureMapper.MapDispatchAttemptFailure(
                ex, request, context, timeoutCts, cancellationToken, transportDisposed);

        internal static UHttpErrorType MapTlsFailure(TlsFailureCategory category) =>
            DispatchFailureMapper.MapTlsFailure(category);

        internal static void ValidateRequestBeforeConnect(UHttpRequest request, bool secure) =>
            RequestPreflight.ValidateRequestBeforeConnect(request, secure);

        internal static void RecordOmittedRequestTrailers(UHttpRequest request, RequestContext context) =>
            RequestPreflight.RecordOmittedRequestTrailers(request, context);

        internal static bool ShouldRetryWithoutExpectation(
            ParsedResponseHead head,
            UHttpRequest request,
            Http11RequestWriteState requestWriteState) =>
            Http11Dispatcher.ShouldRetryWithoutExpectation(head, request, requestWriteState);

        internal bool HasHttp2Connection(string host, int port)
        {
            return _h2Manager != null && _h2Manager.HasConnection(RouteKey.Direct(host, port));
        }

        internal bool HasHttp2Connection(
            string originHost,
            int originPort,
            string proxyHost,
            int proxyPort)
        {
            return _h2Manager != null &&
                _h2Manager.HasConnection(RouteKey.Tunnel(originHost, originPort, proxyHost, proxyPort));
        }

        /// <summary>
        /// Cancels every request in flight (they fail with <see cref="UHttpErrorType.NetworkError"/>), then
        /// closes the HTTP/2 connections and the connections of outstanding HTTP/1.1 exchanges, streamed
        /// response bodies included. Disposes the connection pool too, unless the transport was created with
        /// <c>ownsPool: false</c>: that pool stays usable and keeps its idle connections. Idempotent.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            // First, so the dispatches stop before their connections are torn down under them (#858).
            try
            {
                _lifetimeCts.Cancel();
            }
            catch { /* best effort: a linked callback threw */ }

            _h2Manager?.Dispose();
            if (_ownsPool)
                _pool.Dispose();
        }
    }
}
