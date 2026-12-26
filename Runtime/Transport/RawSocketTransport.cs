#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Text;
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
    public sealed class RawSocketTransport : IHttpTransport
    {
        private readonly TcpConnectionPool _pool;
        // False: the caller disposes _pool, and Dispose ends only this transport's own work on it (#663).
        private readonly bool _ownsPool;

        /// <summary>The connection pool this transport dispatches through (test seam, #808).</summary>
        internal TcpConnectionPool Pool => _pool;

        private readonly Http11StaleRetryPolicy _staleRetryPolicy;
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
            _staleRetryPolicy = new Http11StaleRetryPolicy(_pool.ReusedConnectionFirstByteTimeout);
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

        /// <summary>
        /// Sends <paramref name="request"/> over HTTP/1.1 or HTTP/2 (direct, or through the proxy
        /// <c>RequestProxyResolver.ResolveForDispatch</c> selects for the request: a request-level
        /// <see cref="RequestMetadataKeys.ProxySettings"/> override, else the client's proxy policy) and reports the response to
        /// <paramref name="handler"/>. Network and protocol failures reach the handler as
        /// <see cref="UHttpException"/>; HTTP error statuses are normal responses. Thread-safe: any number
        /// of dispatches may run concurrently. <paramref name="context"/>'s <see cref="RequestContext.Request"/>
        /// is <paramref name="request"/> for the whole dispatch: the transport's wire-level copies (an
        /// automatic <c>Expect: 100-continue</c>, its repeat without it after a 417) are never published
        /// through the context (#667); <see cref="IHttpHandler.OnRequestStart"/> receives the request as
        /// sent. A handler whose own <see cref="IHttpHandler.OnResponseError"/> throws gets no second
        /// error callback: its exception is rethrown from this method (#668).
        /// </summary>
        /// <param name="request">The request.</param>
        /// <param name="handler">Receives the response events; must not be null.</param>
        /// <param name="context">Per-request state; must not be null.</param>
        /// <param name="cancellationToken">Cancels the dispatch; timeouts are enforced through it.</param>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> or <paramref name="context"/> is null.</exception>
        public async Task DispatchAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            request = PrepareEffectiveRequest(request, context);

            context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);

            try
            {
                handler.OnRequestStart(request, context);
            }
            catch (Exception ex)
            {
                context.RecordEvent("RequestFailed");
                handler.OnResponseError(
                    ex as UHttpException
                    ?? new UHttpException(new UHttpError(
                        UHttpErrorType.Unknown,
                        ex.Message,
                        ex)),
                    context);
                return;
            }

            // The one async frame of the transport around a request that reuses an HTTP/2 connection (#1956): it owns
            // the deadline and awaits the first attempt; repeats and cold paths have their own methods. A local that
            // lives across the await costs every request its size.
            try
            {
                using var deadline = StartDeadline(request, context, cancellationToken);
                var dialHost = PrepareAttempts(request, context, out var proxy);
                Http2Connection reused = null;
                Exception failure;
                try
                {
                    await StartFirstAttempt(
                            request, handler, context, dialHost, proxy, deadline, cancellationToken, out reused)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    failure = reused == null
                        ? ex
                        : EndFailedReuse(ex, reused, request, context, deadline, cancellationToken);
                    if (!CanRepeat(failure, request, h2Attempt: 0, deadline))
                    {
                        if (reused == null)
                            throw;

                        ExceptionDispatchInfo.Capture(failure).Throw();
                    }
                }

                await RepeatAttemptsAsync(
                        failure, request, handler, context, dialHost, proxy, deadline, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HandlerCallbackException handlerFault)
            {
                // #668, #1465: the handler's own OnResponseError threw while the safety wrapper (HTTP/1.1) or
                // the HTTP/2 stream reported a failure, so it already had its terminal callback: surface its
                // exception, never report again (architecture.md, "Handler callbacks"). The only place that
                // records RequestFailed for it.
                context.RecordEvent("RequestFailed");
                ExceptionDispatchInfo.Capture(handlerFault.InnerException ?? handlerFault).Throw();
                throw;
            }
            catch (UHttpException ex)
            {
                context.RecordEvent("RequestFailed");
                handler.OnResponseError(ex, context);
            }
            catch (OperationCanceledException)
            {
                context.RecordEvent("RequestCancelled");
                throw;
            }
        }

        // Replays of one request after HTTP/2 failures that RFC 9113 Section 8.7 marks as unprocessed
        // (REFUSED_STREAM, above a GOAWAY last-stream-id). Bounded so a peer that refuses every stream
        // cannot loop a request forever.
        internal const int MaxH2UnprocessedRetries = 3;

        /// <summary>
        /// A not-processed failure is replayed for any method (RFC 9113 Section 8.7); a connection
        /// failure before the response started only for idempotent methods (RFC 9110 Section 9.2.2) and
        /// once. A failure with HTTP_1_1_REQUIRED (#707) follows the same method rule whatever
        /// <paramref name="attempt"/> is: its replay goes over HTTP/1.1, so it cannot fail that way again.
        /// All need a body that can be sent again, or one the refused attempt never opened (a request that met a
        /// connection closing after its idle timeout is never lost, #717).
        /// </summary>
        internal static bool ShouldRetryH2Request(
            Http2RetryableRequestException failure,
            UHttpRequest request,
            int attempt,
            CancellationToken ct)
        {
            if (failure == null ||
                ct.IsCancellationRequested ||
                (!failure.RequestBodyUnused &&
                 request.Content.Replayability == RequestBodyReplayability.NonReplayable))
            {
                return false;
            }

            if (failure.Http11Required)
                return failure.RequestNotProcessed || request.Method.IsIdempotent();

            return failure.RequestNotProcessed
                ? attempt < MaxH2UnprocessedRetries
                : attempt == 0 && request.Method.IsIdempotent();
        }

        // Wrappers are shallow; the bound only stops a pathological InnerException chain.
        private const int MaxRetryableUnwrapDepth = 8;

        /// <summary>
        /// The <see cref="Http2RetryableRequestException"/> that <paramref name="failure"/> is or wraps
        /// (through <see cref="UHttpException"/> or single-inner <see cref="AggregateException"/> wrappers),
        /// else null. A wrapped marker still means the request was not answered: the IL2CPP catch ladder
        /// once wrapped it as <see cref="UHttpErrorType.Unknown"/> and the replay was lost (#320). The HTTP/2
        /// layer never marks a request whose response started, so unwrapping cannot replay one.
        /// </summary>
        internal static Http2RetryableRequestException FindH2Retryable(Exception failure)
        {
            var current = failure;
            for (int depth = 0; current != null && depth < MaxRetryableUnwrapDepth; depth++)
            {
                if (current is Http2RetryableRequestException retryable)
                    return retryable;

                if (current is AggregateException aggregate)
                {
                    if (aggregate.InnerExceptions.Count != 1)
                        return null;

                    current = aggregate.InnerExceptions[0];
                }
                else if (current is UHttpException)
                {
                    current = current.InnerException;
                }
                else
                {
                    return null;
                }
            }

            return null;
        }

        /// <summary>
        /// Dispatches on an HTTP/2 connection. After a failure the connection is evicted (instance-exact)
        /// only when it no longer accepts streams; a stream-scoped failure leaves it and its other streams
        /// in place (RFC 9113 Section 5.4.2). <paramref name="inTunnel"/>: the connection runs through a CONNECT
        /// tunnel, so a caller <c>Proxy-Authorization</c> is not sent (#834).
        /// </summary>
        private async Task DispatchOnH2ConnectionAsync(
            Http2Connection connection,
            UHttpRequest request,
            bool inTunnel,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken)
        {
            try
            {
                await StartOnH2Connection(connection, request, inTunnel, handler, context, ct, callerToken)
                    .ConfigureAwait(false);
            }
            catch (Exception) when (!connection.AcceptsNewStreams)
            {
                _h2Manager.EvictIfUnusable(connection);
                throw;
            }
        }

        // The lifetime token lets a body cancelled by Dispose after the response started report a network error, not
        // the deadline (#1338).
        private Task StartOnH2Connection(
            Http2Connection connection,
            UHttpRequest request,
            bool inTunnel,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken) =>
            connection.DispatchAsync(
                request,
                handler,
                context,
                ct,
                callerToken,
                _lifetimeCts.Token,
                signalExpectationFailedRetry: true,
                omitProxyAuthorization: inTunnel);

        private UHttpRequest PrepareEffectiveRequest(UHttpRequest request, RequestContext context)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (!ReferenceEquals(context?.Request, request))
                context?.UpdateRequest(request);

            // #667: the Expect-injected copy is dispatch input only (DispatchAsync sends it), never
            // published through the context, so handlers, observers and the caller see the request they
            // built, without a header the application never set. The copy owns no content.
            return ShouldAutoInjectExpectContinue(request)
                ? request.CreateDerived().WithExpectContinue()
                : request;
        }

        private bool ShouldAutoInjectExpectContinue(UHttpRequest request)
        {
            if (request == null || ExpectContinueHelper.HasExpectContinueHeader(request.Headers))
                return false;

            var threshold = _streamingOptions.AutoExpectContinueThresholdBytes;
            if (!threshold.HasValue || threshold.Value < 0)
                return false;

            return ExpectContinueHelper.TryGetKnownRequestBodyLength(request.Content, out var length) &&
                   length > threshold.Value &&
                   length > 0;
        }

        /// <summary>
        /// Whether <paramref name="timeout"/> arms the request timer (#824). The public entry points
        /// accept only positive values up to <see cref="int.MaxValue"/> milliseconds or
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> (#570); a request that bypassed them
        /// (an interceptor or a caller setting it internally) is handled here: infinite and values above
        /// the timer range mean no timeout, a negative value fails as
        /// <see cref="UHttpErrorType.InvalidRequest"/> instead of an exception from CancelAfter.
        /// </summary>
        private static bool IsTimerTimeout(TimeSpan timeout)
        {
            if (timeout == System.Threading.Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds > int.MaxValue)
                return false;

            if (timeout < TimeSpan.Zero)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The request timeout must be positive or Timeout.InfiniteTimeSpan."));
            }

            return true;
        }

        /// <summary>
        /// The request checks that need no connection (#626), run by PrepareAttempts before the dispatch
        /// loop leases one. Every caller field passes the validator the HTTP/2 pre-check and the HTTP/1.1
        /// serializer share (<see cref="HttpFieldValidator"/>, RFC 9110 Sections 5.1 and 5.5; RFC 9113
        /// Section 8.2.1), so both protocols reject the same fields. An http:// request always goes out
        /// as HTTP/1.1 (no h2c), which carries request trailers only in chunked framing (RFC 9112
        /// Section 7.1.2), so trailers on a body of known length fail here; over https:// the protocol is
        /// known only after ALPN (HTTP/2 sends trailers with any body, RFC 9113 Section 8.1), so the
        /// HTTP/1.1 serializer keeps that check. Failures are <see cref="UHttpErrorType.InvalidRequest"/>,
        /// with the same inner exceptions the serializer path reports.
        /// </summary>
        internal static void ValidateRequestBeforeConnect(UHttpRequest request, bool secure)
        {
            try
            {
                HttpFieldValidator.ValidateFields(request.Headers);
            }
            catch (HttpFieldValidationException invalidField)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest, invalidField.Message, invalidField));
            }

            var content = request.Content;
            if (!secure &&
                content?.TrailerProvider != null &&
                RequestBodyFraming.Resolve(content).Kind != RequestBodyWriteKind.Chunked)
            {
                throw Http11Failure.TryMap(new Http11RequestException(
                    "Request trailers require chunked transfer encoding. " +
                    "Use an unknown-length body or remove the trailer provider."));
            }
        }

        /// <summary>
        /// Creates the deadline of a dispatch. The caller disposes it once the exchange has ended, repeats included.
        /// </summary>
        private RequestDeadline StartDeadline(
            UHttpRequest request, RequestContext context, CancellationToken cancellationToken)
        {
            // #824: a disposed transport and an unusable timeout fail through handler.OnResponseError as
            // UHttpException(InvalidRequest), never as a raw exception out of DispatchAsync.
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The transport has been disposed.",
                    new ObjectDisposedException(nameof(RawSocketTransport))));
            }

            var timeout = context.GetEffectiveTimeout(request);
            bool enforceTimeout = IsTimerTimeout(timeout);

            // The transport lifetime is linked in: Dispose cancels it (#858). One source and one timer for the
            // whole request, the first-byte bound included (#823).
            return new RequestDeadline(
                enforceTimeout ? timeout : Timeout.InfiniteTimeSpan, cancellationToken, _lifetimeCts.Token);
        }

        /// <summary>
        /// Everything checked once before the first attempt, without a socket: the URI, the cleartext policy and the
        /// request's own fields. Returns the host a connection is keyed by and dials; <paramref name="proxy"/> is the
        /// proxy of this dispatch, or null.
        /// </summary>
        private static string PrepareAttempts(
            UHttpRequest request, RequestContext context, out ProxySettings proxy)
        {
            if (!request.Uri.IsAbsoluteUri)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Request URI must be absolute (include scheme and host)."));
            }

            var scheme = request.Uri.Scheme;
            if (!string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    $"Unsupported URI scheme: {scheme}. Only http and https are supported."));
            }

            // #340: the wire host (Host, :authority, absolute-form, CONNECT) must be an RFC 3986
            // host; checked here so an empty or malformed one fails before any socket opens.
            string wireHost;
            try
            {
                wireHost = HttpAuthority.HostFromUri(request.Uri);
            }
            catch (HttpFieldValidationException invalidHost)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest, invalidHost.Message, invalidHost));
            }

            // #378: the cleartext policy, the connection pool / HTTP/2 keys, DNS and TLS use the lookup
            // host: the wire host (A-label for an IDN, RFC 5891 Section 5) with an IPv6 literal bare.
            // The TLS providers normalize it like Uri.Host before (TlsHostName.ToTargetHost), so the
            // server name and the certificate reference identity are unchanged. A direct connection
            // dials the connect host below instead (#825).
            var host = WireHost.LookupHost(request.Uri, wireHost);
            var secure = IsHttps(request);
            // #828/#832: decided per dispatch against the URI actually sent (a redirect hop re-resolves
            // the client policy; a request-level BypassList applies; a non-http:// proxy is rejected).
            proxy = RequestProxyResolver.ResolveForDispatch(request);

            // #85: raw sockets are not covered by iOS App Transport Security or the Android
            // cleartext policy, so the policy is applied here, before any socket. The leg to an
            // http:// proxy is cleartext even for an https:// target.
            var allowCleartext = ResolveAllowCleartext(request);
            // The messages never contain the host (#378, CLAUDE.md section 3).
            if (!secure && !CleartextTrafficPolicy.IsPermitted(host, allowCleartext))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Cleartext http:// request is not permitted. Use https://, or set " +
                    "UHttpClientOptions.AllowCleartext = true (the platform cleartext policy must also permit the host)."));
            }

            if (proxy?.Address != null && !CleartextTrafficPolicy.IsPermitted(WireHost.LookupHost(proxy.Address), allowCleartext))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Cleartext connection to the http:// proxy is not permitted. Set " +
                    "UHttpClientOptions.AllowCleartext = true (the platform cleartext policy must also permit the host)."));
            }

            // #626: the request's own fields and body shape, checked before any connection is leased, so
            // an invalid request neither dials nor takes (and then destroys) a pooled connection. The
            // serializer and the HTTP/2 send path keep their checks as a backstop.
            ValidateRequestBeforeConnect(request, secure);

            // #825: a direct connection keeps the zone id of a scoped IPv6 literal (RFC 6874 Section 2)
            // in the pool / HTTP/2 keys and DNS, so fe80::1%en0 and fe80::1%en1 are separate peers and
            // the address resolves with its scope id; the pool hands TLS the zone-free host. Through a
            // proxy the proxy dials the target, so the zone (local to this host) is dropped there.
            var dialHost = proxy == null ? WireHost.ConnectHost(request.Uri, host) : host;

            context.RecordEvent("TransportStart");
            RecordOmittedRequestTrailers(request, context);
            return dialHost;
        }

        private static bool IsHttps(UHttpRequest request) =>
            string.Equals(request.Uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Starts the first attempt. A request that can join an open HTTP/2 connection right away gets that
        /// connection's own task, with no async layer between: <paramref name="reused"/> is the connection, and the
        /// caller passes a failure through <see cref="EndFailedReuse"/>. Every other request, and one that has to wait
        /// or to dial, takes <see cref="DispatchAttemptAsync"/>, which maps its own failure.
        /// </summary>
        private Task StartFirstAttempt(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            string dialHost,
            ProxySettings proxy,
            RequestDeadline deadline,
            CancellationToken cancellationToken,
            out Http2Connection reused)
        {
            var secure = IsHttps(request);
            var allowHttp2 = secure && _http2Enabled;
            var route = RouteKey.Direct(dialHost, request.Uri.Port);
            reused = allowHttp2 && proxy == null ? FindReusableHttp2(route) : null;
            if (reused == null)
            {
                return DispatchAttemptAsync(
                    request, handler, context, route, secure, proxy, allowHttp2, deadline, cancellationToken);
            }

            // Direct: a caller Proxy-Authorization never goes out (#833).
            var directRequest = ProxyConnector.PrepareDirectRequest(request);
            context.RecordEvent("TransportH2Reuse");
            return StartOnH2Connection(
                reused, directRequest, inTunnel: false, handler, context, deadline.Token, cancellationToken);
        }

        /// <summary>
        /// The connection a request may use at once, or null when it has to dial, or to wait for a dial or for the
        /// peer's SETTINGS acknowledgment (<see cref="DispatchAttemptAsync"/> then decides again). Claims nothing.
        /// </summary>
        private Http2Connection FindReusableHttp2(RouteKey route)
        {
            if (_h2Manager.RequiresHttp11(route))
                return null;

            var connection = _h2Manager.GetIfExists(route);
            var acknowledged = connection?.SettingsAcknowledged;
#pragma warning disable RS0030 // Completed: Result never blocks.
            return acknowledged != null && acknowledged.IsCompleted && acknowledged.Result ? connection : null;
#pragma warning restore RS0030
        }

        /// <summary>
        /// After a failure on the connection <see cref="StartFirstAttempt"/> reused: evicts it when it takes no more
        /// streams, then maps the failure, both before the decision to repeat the request.
        /// </summary>
        private Exception EndFailedReuse(
            Exception failure,
            Http2Connection connection,
            UHttpRequest request,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken cancellationToken)
        {
            if (!connection.AcceptsNewStreams)
                _h2Manager.EvictIfUnusable(connection);

            return MapDispatchAttemptFailure(
                failure,
                request,
                context,
                deadline.Source,
                cancellationToken,
                transportDisposed: _lifetimeCts.IsCancellationRequested);
        }

        /// <summary>
        /// True when a failed attempt is repeated: an early 417 without <c>Expect</c>, or an HTTP/2 failure
        /// <see cref="ShouldRetryH2Request"/> allows, unless the transport was disposed.
        /// </summary>
        private bool CanRepeat(Exception failure, UHttpRequest request, int h2Attempt, RequestDeadline deadline) =>
            failure is ExpectationFailedRetrySignal ||
            (Volatile.Read(ref _disposed) == 0 &&
             ShouldRetryH2Request(FindH2Retryable(failure), request, h2Attempt, deadline.Token));

        /// <summary>
        /// Repeats a request whose first attempt ended with <paramref name="failure"/>, for which
        /// <see cref="CanRepeat"/> returned true.
        /// </summary>
        private async Task RepeatAttemptsAsync(
            Exception failure,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            string dialHost,
            ProxySettings proxy,
            RequestDeadline deadline,
            CancellationToken cancellationToken)
        {
            // An HTTP/2 failure marked retryable (stream refused or above a GOAWAY
            // last-stream-id, or the connection failed before the response started) is replayed on a
            // fresh attempt, bounded, within the same timeout; after HTTP_1_1_REQUIRED (RFC 9113 Section 7,
            // #707) that attempt and any later one use HTTP/1.1 only. An early 417 to a replayable request is
            // repeated once without Expect (RFC 9110 Section 10.1.1; HTTP/1.1 #214, HTTP/2 #391): the copy
            // has no Expect header, so it cannot raise the signal again. One filtered clause, not two:
            // IL2CPP nests the clauses of a filtered try (#320).
            var secure = IsHttps(request);
            bool allowHttp2 = secure && _http2Enabled;
            int h2Attempt = 0;
            while (true)
            {
                if (failure is ExpectationFailedRetrySignal)
                {
                    // Dispatch input only, like the injected copy (#667): context.Request stays the
                    // caller's request.
                    context.RecordEvent("TransportExpectationFailedRetry");
                    request = request.CreateDerived().WithExpectContinue(false);
                }
                else
                {
                    var h2Failure = FindH2Retryable(failure);
                    if (h2Failure.Http11Required)
                        allowHttp2 = false;
                    context.RecordEvent(h2Failure.Http11Required
                        ? "TransportH2Http11RequiredRetry"
                        : h2Failure.RequestNotProcessed
                            ? "TransportH2RetryUnprocessed"
                            : "TransportH2StaleRetry");
                    h2Attempt++;
                }

                try
                {
                    await DispatchAttemptAsync(
                            request,
                            handler,
                            context,
                            RouteKey.Direct(dialHost, request.Uri.Port),
                            secure,
                            proxy,
                            allowHttp2,
                            deadline,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (CanRepeat(ex, request, h2Attempt, deadline))
                {
                    failure = ex;
                }
            }
        }

        private async Task DispatchAttemptAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RouteKey route,
            bool secure,
            ProxySettings proxy,
            bool allowHttp2,
            RequestDeadline deadline,
            CancellationToken cancellationToken)
        {
            var ct = deadline.Token; // up to the HTTP/1.1 dispatch, whose stale retry may renew it
            try
            {
                if (proxy != null)
                {
                    await DispatchViaProxyAsync(
                        request,
                        handler,
                        context,
                        route,
                        secure,
                        proxy,
                        allowHttp2,
                        deadline,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                // Direct: no proxy hop, so a caller Proxy-Authorization never goes out, over HTTP/1.1
                // and HTTP/2 alike (RFC 9110 section 11.7.2, #833).
                request = ProxyConnector.PrepareDirectRequest(request);

                // extraDial: this request dials the one extra connection of a saturated origin
                // (MaxConnectionsPerOrigin > 1, #238). coldDial: this request dials the first connection of
                // a cold origin and the others await it (#736). Both are released as soon as the dial
                // ended, and by the finally below on every other path.
                Http2ConnectionManager.ExtraDialClaim extraDial = null;
                Http2ConnectionManager.ColdDialClaim coldDial = null;
                ConnectionLease lease = null;
                try
                {
                    bool dialOwn = false;
                    bool offerHttp2;
                    while (true)
                    {
                        // Decided again on every pass: the origin may have required HTTP/1.1 meanwhile (#707).
                        offerHttp2 = allowHttp2 && !_h2Manager.RequiresHttp11(route);

                        // 4a. HTTP/2 fast path (TLS only), checked again after awaiting another request's
                        // dial and after a permit wait that an HTTP/2 publish made unnecessary.
                        if (offerHttp2)
                        {
                            var h2Conn = _h2Manager.GetIfExists(route, out extraDial);
                            if (h2Conn != null)
                            {
                                if (!await Http2HandOff.WaitToJoinAsync(h2Conn, request, context, ct).ConfigureAwait(false))
                                {
                                    dialOwn = true; // as after a failed cold dial it had awaited
                                    continue;
                                }

                                context.RecordEvent("TransportH2Reuse");
                                await DispatchOnH2ConnectionAsync(h2Conn, request, inTunnel: false, handler, context, ct, cancellationToken)
                                    .ConfigureAwait(false);
                                return;
                            }

                            // Cold origin: one dial at a time (RFC 9113 Section 9.1). A request whose
                            // awaited dial did not yield HTTP/2 dials itself instead of awaiting again.
                            if (extraDial == null && !dialOwn)
                            {
                                var pendingDial = _h2Manager.ClaimOrJoinColdDial(route, out coldDial);
                                if (pendingDial != null)
                                {
                                    context.RecordEvent("TransportH2AwaitDial");
                                    dialOwn = !await Http2ConnectionManager.WaitForColdDialAsync(pendingDial, ct)
                                        .ConfigureAwait(false);
                                    continue;
                                }
                            }
                        }

                        // 4b. Get connection lease (semaphore permit owned by lease)
                        context.RecordEvent("TransportConnecting");
                        Http2Connection dialFallback = null;
                        try
                        {
                            lease = await _pool.GetConnectionOrSkipAsync(
                                    route.Host, route.Port, secure, offerHttp2 ? _h2UsableAfterPermitWait : null, ct, offerHttp2)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            dialFallback = _h2HandOff.FallBackAfterFailedDial(ref extraDial, ref coldDial, route, offerHttp2, context, ct);
                            dialFallback = await _h2HandOff.JoinFallbackAsync(dialFallback, route, request, context, ct)
                                .ConfigureAwait(false);
                            if (dialFallback == null)
                                throw;
                        }

                        if (dialFallback != null)
                        {
                            await DispatchOnH2ConnectionAsync(dialFallback, request, inTunnel: false, handler, context, ct, cancellationToken)
                                .ConfigureAwait(false);
                            return;
                        }

                        if (lease != null)
                            break;

                        // An HTTP/2 connection was published, or the origin required HTTP/1.1, while this request
                        // waited for the per-host permit: use that instead of dialing for HTTP/2.
                        _h2Manager.ReleaseExtraDial(ref extraDial);
                        _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.Http2);
                    }

                    // 4c. Protocol routing based on ALPN. h2 reported although it was not offered is not
                    // trusted, as in a tunnel (ProxyConnector.IsHttp2Tunnel).
                    if (offerHttp2 && lease.Connection.NegotiatedAlpnProtocol == AlpnProtocols.H2)
                    {
                        // The permit stays held until the connection is published or its preface failed:
                        // a request woken by an earlier release would find no connection yet and dial a
                        // redundant one (#736). The hand-off owns the lease and both claims from here.
                        await HandOffToHttp2Async(
                                Take(ref lease),
                                holdPermitUntilPublished: true,
                                route,
                                Take(ref extraDial),
                                Take(ref coldDial),
                                request,
                                handler,
                                context,
                                ct,
                                cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    _h2Manager.ReleaseExtraDial(ref extraDial);
                    _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.NotHttp2);

                    // 4d. HTTP/1.1 path
                    var h1Lease = lease;
                    lease = null; // the stale-retry routine owns it now
                    await DispatchHttp11WithStaleRetryAsync(
                            Http11RetryRoute.Direct(route.Host, route.Port, secure, offerHttp2),
                            h1Lease,
                            request,
                            handler,
                            context,
                            deadline,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    lease?.Dispose();
                    _h2Manager.ReleaseExtraDial(ref extraDial);
                    _h2Manager.CompleteColdDial(ref coldDial, Http2HandOff.FailedColdDialOutcome(deadline.Token));
                }
            }
            catch (Exception ex)
            {
                // One clause that maps, not a ladder of filtered clauses: IL2CPP (Unity 2021.3) emits the
                // clauses of a try that has an exception filter as nested C++ try blocks, so the exception
                // one clause threw was caught by a later one (a replayable HTTP/2 failure lost its type and
                // was not replayed, a cancellation became Unknown) (#320).
                ExceptionDispatchInfo.Capture(
                        MapDispatchAttemptFailure(
                            ex,
                            request,
                            context,
                            deadline.Source,
                            cancellationToken,
                            transportDisposed: _lifetimeCts.IsCancellationRequested))
                    .Throw();
                throw;
            }
        }

        /// <summary>
        /// Maps a failure of one dispatch attempt to the error model: the caller's cancellation is an
        /// <see cref="OperationCanceledException"/>, the request deadline (<paramref name="timeoutCts"/>
        /// without the caller's token) a <see cref="UHttpErrorType.Timeout"/>, anything else a
        /// <see cref="UHttpException"/>. An exception already mapped by the pool, TLS or HTTP/2 layer
        /// (including <see cref="Http2RetryableRequestException"/>) is returned as is, never re-wrapped;
        /// a handler fault keeps its <see cref="HandlerCallbackException"/> type, which DispatchAsync unwraps
        /// without reporting it to the handler again (#668). When <paramref name="transportDisposed"/>
        /// (the transport lifetime, linked into <paramref name="timeoutCts"/>, was cancelled by Dispose)
        /// and the caller did not cancel, a cancellation or I/O failure is a
        /// <see cref="UHttpErrorType.NetworkError"/>, never a timeout (#858).
        /// </summary>
        internal static Exception MapDispatchAttemptFailure(
            Exception ex,
            UHttpRequest request,
            RequestContext context,
            CancellationTokenSource timeoutCts,
            CancellationToken cancellationToken,
            bool transportDisposed = false)
        {
            bool callerCanceled = cancellationToken.IsCancellationRequested;
            bool disposed = transportDisposed && !callerCanceled;
            bool timedOut = timeoutCts.IsCancellationRequested && !callerCanceled && !disposed;
            // A timeout an inner layer derived from the cancelled dispatch token is the dispose too.
            if (disposed &&
                !(ex is HandlerCallbackException) &&
                (!(ex is UHttpException inner) || inner.HttpError?.Type == UHttpErrorType.Timeout))
            {
                return TransportFailure.TransportDisposed(ex);
            }

            switch (ex)
            {
                // UHttpException first: pool/TLS-thrown exceptions are already mapped (see the error
                // model in overview.md); only a network error caused by the deadline or the caller's
                // cancellation is reclassified.
                case UHttpException mapped:
                    if (mapped.HttpError != null && mapped.HttpError.Type == UHttpErrorType.NetworkError)
                    {
                        if (timedOut)
                            return RequestTimeoutError.Create(context.GetEffectiveTimeout(request), mapped);
                        if (callerCanceled)
                            return new OperationCanceledException("Request was cancelled", mapped, cancellationToken);
                    }

                    return mapped;
                case HandlerCallbackException handlerFault:
                    // Kept as is (#668): DispatchAsync rethrows the handler's own exception and records
                    // RequestFailed once, without a second OnResponseError. Not a retryable marker.
                    return handlerFault;
                case OperationCanceledException _ when !timedOut && !callerCanceled:
                    // Neither the caller nor the deadline cancelled: a library-internal cancellation (a
                    // connection or stream torn down) is a network failure, never an
                    // OperationCanceledException the caller did not ask for (#409).
                    return TransportFailure.NetworkError(ex);
                case OperationCanceledException _:
                case IOException _ when timedOut || callerCanceled:
                case SocketException _ when timedOut || callerCanceled:
                // A body stream that reports the caller's cancellation or the deadline as an I/O
                // fault is the cancellation or the timeout, not a caller fault (#669).
                case Http11RequestException _ when (timedOut || callerCanceled) &&
                    (ex.InnerException is IOException || ex.InnerException is SocketException):
                    return timedOut
                        ? RequestTimeoutError.Create(context.GetEffectiveTimeout(request))
                        : new OperationCanceledException("Request was cancelled", cancellationToken);
                case TlsHandshakeException tls:
                    // A classified handshake failure (#906): only a certificate verdict is a
                    // CertificateError; none is retryable, and the message carries the detail.
                    return new UHttpException(new UHttpError(MapTlsFailure(tls.Category), tls.Message, tls));
                case AuthenticationException authentication:
                    // An unclassified AuthenticationException (a third-party provider): the
                    // historical certificate verdict.
                    return new UHttpException(new UHttpError(
                        UHttpErrorType.CertificateError, authentication.Message, authentication));
                case HttpFieldValidationException invalidField:
                    // A header or trailer field the caller set cannot be sent (RFC 9110 Sections 5.1
                    // and 5.5): the same non-retryable InvalidRequest HTTP/2 reports (#243).
                    return new UHttpException(new UHttpError(
                        UHttpErrorType.InvalidRequest, invalidField.Message, invalidField));
                default:
                    // The shared HTTP/1.1 mapping (#669): request faults are InvalidRequest; response
                    // faults are NetworkError or LimitExceeded (by kind), I/O failures NetworkError.
                    return Http11Failure.TryMap(ex) ??
                        new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex.Message, ex));
            }
        }

        /// <summary>
        /// The error type of a classified TLS handshake failure (#906, #1351): a certificate verdict is
        /// <see cref="UHttpErrorType.CertificateError"/>, a negotiation or platform failure
        /// <see cref="UHttpErrorType.TlsError"/> (RFC 8446 section 6.2: negotiation alerts are not
        /// certificate alerts), a backend the build lacks <see cref="UHttpErrorType.InvalidRequest"/>
        /// (client configuration). None is retryable: the same handshake gets the same answer.
        /// </summary>
        internal static UHttpErrorType MapTlsFailure(TlsFailureCategory category)
        {
            switch (category)
            {
                case TlsFailureCategory.Certificate:
                    return UHttpErrorType.CertificateError;
                case TlsFailureCategory.Configuration:
                    return UHttpErrorType.InvalidRequest;
                case TlsFailureCategory.Negotiation:
                case TlsFailureCategory.PlatformCapability:
                default:
                    return UHttpErrorType.TlsError;
            }
        }

        /// <summary>
        /// Sends a request through an HTTP proxy (forward for HTTP, CONNECT tunnel for HTTPS).
        /// <paramref name="route"/> names the origin; the tunnel path adds the proxy to it.
        /// </summary>
        private async Task DispatchViaProxyAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RouteKey route,
            bool secure,
            ProxySettings proxy,
            bool allowHttp2,
            RequestDeadline deadline,
            CancellationToken callerToken)
        {
            var ct = deadline.Token; // up to the HTTP/1.1 dispatch, whose stale retry may renew it
            if (proxy?.Address == null)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Proxy address is required."));
            }

            // Same lookup host as the cleartext check (#378): pool key and DNS use the A-label.
            var proxyHost = WireHost.LookupHost(proxy.Address);
            // An http:// address (RequestProxyResolver): Port is 80 when the URI names none (#828).
            var proxyPort = proxy.Address.Port;

            if (!secure)
            {
                context.RecordEvent("TransportProxyConnecting");

                // Forwarded connections pool apart from direct connections to the proxy host and are
                // shared by every origin; each origin counts against its own per-host permit and all
                // count against the proxy endpoint cap shared with tunnels (#1504).
                var forwardPoolKey = _proxyConnector.GetForwardProxyPoolKey(proxyHost, proxyPort);

                // RFC 9110 section 11.7.1 / RFC 7617: the forwarded request goes out without
                // credentials; Basic answers a Basic 407 challenge once, and only when the body can
                // be sent again (#236). Once a challenge of this proxy was answered successfully with
                // this credential, later requests send it preemptively (RFC 7617 section 2.2, #829), so
                // they are not sent twice and a non-replayable body goes through; a 407 to such a
                // request drops the record. Proxy-Authorization stays on this hop (RFC 9110 section 11.7.2).
                var canSendBasic = proxy.Credentials != null && proxy.AllowPlaintextProxyAuth;
                var basicAuthKey = canSendBasic
                    ? ProxyConnector.BuildForwardProxyAuthKey(
                        _proxyConnector.GetTunnelProxyKeyHost(proxyHost, proxy), proxyPort)
                    : null;
                var preemptiveBasic = basicAuthKey != null && _proxyConnector.HasForwardBasicAuth(basicAuthKey);
                var answerBasicChallenge = canSendBasic &&
                    !preemptiveBasic &&
                    request.Content.Replayability != RequestBodyReplayability.NonReplayable;
                if (preemptiveBasic)
                    context.RecordEvent("TransportProxyAuthPreemptive");

                var outcome = await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        forwardPoolKey,
                        establishTunnel: false,
                        targetHost: route.Host,
                        targetPort: route.Port,
                        proxy,
                        preemptiveBasic ? ProxyConnector.BuildProxyAuthorization(proxy) : null,
                        request,
                        handler,
                        context,
                        deadline,
                        callerToken,
                        interceptBasicProxyChallenge: answerBasicChallenge)
                    .ConfigureAwait(false);
                if (preemptiveBasic)
                {
                    // The proxy rejected the remembered credential: later requests start without it.
                    if (outcome == LeaseDispatchResult.ProxyAuthenticationRequiredDelivered)
                        _proxyConnector.ForgetForwardBasicAuth(basicAuthKey);
                    return;
                }

                if (ReachedHandler(outcome))
                    return;

                context.RecordEvent("TransportProxyAuthRetry");
                var authenticatedOutcome = await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        forwardPoolKey,
                        establishTunnel: false,
                        targetHost: route.Host,
                        targetPort: route.Port,
                        proxy,
                        ProxyConnector.BuildProxyAuthorization(proxy),
                        request,
                        handler,
                        context,
                        deadline,
                        callerToken)
                    .ConfigureAwait(false);

                // A response other than 407 accepted the credential for this proxy (#829).
                if (authenticatedOutcome == LeaseDispatchResult.ResponseDelivered)
                    _proxyConnector.RememberForwardBasicAuth(basicAuthKey);
                return;
            }

            // Both tunnel keys (pool and HTTP/2) carry the credential discriminator, so a tunnel is
            // reused only with the proxy credentials it was authenticated with (#835). proxyHost stays
            // the dial target; route.ProxyKeyHost is only ever a key.
            route = RouteKey.Tunnel(
                route.Host, route.Port, _proxyConnector.GetTunnelProxyKeyHost(proxyHost, proxy), proxyPort);
            var tunnelPoolKey = _proxyConnector.GetConnectTunnelPoolKey(
                route.ProxyKeyHost, proxyPort, route.Host, route.Port);
            // extraDial: this request opens the one extra tunnel of a saturated tunneled origin (#238).
            // coldDial: this request establishes the first tunnel of a cold tunnel key and the others
            // await it (#1180, as #736 on the direct path). Both are released as soon as the tunnel
            // ended, and by the finally below on every other path.
            Http2ConnectionManager.ExtraDialClaim extraDial = null;
            Http2ConnectionManager.ColdDialClaim coldDial = null;
            ConnectionLease lease = null;
            try
            {
                bool dialOwn = false;
                bool offerHttp2;
                while (true)
                {
                    // Only when the tunnel can negotiate h2 at all (#103); decided again on every pass: the
                    // origin may have required HTTP/1.1 meanwhile (#707).
                    offerHttp2 = allowHttp2 &&
                        _proxyConnector.Http2ThroughConnectTunnels &&
                        !_h2Manager.RequiresHttp11(route);
                    if (!offerHttp2)
                        break;

                    // HTTP/2 fast path, checked again after awaiting another request's tunnel.
                    var existingH2 = _h2Manager.GetIfExists(route, out extraDial);
                    if (existingH2 != null)
                    {
                        if (!await Http2HandOff.WaitToJoinAsync(existingH2, request, context, ct).ConfigureAwait(false))
                        {
                            dialOwn = true; // as after a failed cold tunnel it had awaited
                            continue;
                        }

                        context.RecordEvent("TransportProxyH2Reuse");
                        await DispatchOnH2ConnectionAsync(
                                existingH2,
                                request,
                                inTunnel: true,
                                handler,
                                context,
                                ct,
                                callerToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    // Cold tunnel key: one CONNECT tunnel at a time (RFC 9113 Section 9.1); HTTP/1.1 tunnels
                    // open in parallel. A request whose awaited tunnel did not yield HTTP/2 opens its own
                    // instead of awaiting again.
                    if (extraDial != null || dialOwn)
                        break;

                    var pendingDial = _h2Manager.ClaimOrJoinColdDial(route, out coldDial);
                    if (pendingDial == null)
                        break;

                    context.RecordEvent("TransportProxyH2AwaitDial");
                    dialOwn = !await Http2ConnectionManager.WaitForColdDialAsync(pendingDial, ct)
                        .ConfigureAwait(false);
                }

                context.RecordEvent("TransportProxyConnecting");
                Http2Connection dialFallback = null;
                try
                {
                    lease = await _proxyConnector.AcquirePreparedLeaseAsync(
                            proxyHost,
                            proxyPort,
                            tunnelPoolKey,
                            establishTunnel: true,
                            route.Host,
                            route.Port,
                            proxy,
                            context,
                            ct,
                            offerHttp2: offerHttp2)
                        .ConfigureAwait(false);
                }
                catch
                {
                    dialFallback = _h2HandOff.FallBackAfterFailedDial(
                        ref extraDial, ref coldDial, route, secure: offerHttp2, context, ct);
                    dialFallback = await _h2HandOff.JoinFallbackAsync(dialFallback, route, request, context, ct)
                        .ConfigureAwait(false);
                    if (dialFallback == null)
                        throw;
                }

                if (dialFallback != null)
                {
                    await DispatchOnH2ConnectionAsync(dialFallback, request, inTunnel: true, handler, context, ct, callerToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (offerHttp2 && _proxyConnector.IsHttp2Tunnel(lease))
                {
                    // The tunnel's permit is released at once; the hand-off owns the lease and both
                    // claims from here.
                    await HandOffToHttp2Async(
                            Take(ref lease),
                            holdPermitUntilPublished: false,
                            route,
                            Take(ref extraDial),
                            Take(ref coldDial),
                            request,
                            handler,
                            context,
                            ct,
                            callerToken)
                        .ConfigureAwait(false);
                    return;
                }

                _h2Manager.ReleaseExtraDial(ref extraDial);
                _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.NotHttp2);
                context.RecordEvent("TransportProxyH1Dispatch");
                var preparedLease = lease;
                lease = null; // owned by the dispatch from here, on every path
                await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        tunnelPoolKey,
                        establishTunnel: true,
                        route.Host,
                        route.Port,
                        proxy,
                        proxyAuthorization: null,
                        request,
                        handler,
                        context,
                        deadline,
                        callerToken,
                        preparedLease,
                        offerHttp2: offerHttp2)
                    .ConfigureAwait(false);
            }
            finally
            {
                lease?.Dispose();
                _h2Manager.ReleaseExtraDial(ref extraDial);
                _h2Manager.CompleteColdDial(ref coldDial, Http2HandOff.FailedColdDialOutcome(deadline.Token));
            }
        }

        /// <summary>
        /// Sends <paramref name="request"/> on the HTTP/2 connection made from <paramref name="lease"/>,
        /// which negotiated h2: the one hand-off of a direct dial and a CONNECT tunnel, first attempt and
        /// stale retry alike (<see cref="Http2HandOff.PublishAsync"/>, #826). Owns
        /// <paramref name="lease"/> and both claims from the call on; the stale retry passes none.
        /// <para>
        /// The request goes out before the server has answered the preface (#714). A connection that fails
        /// before the server's SETTINGS (closed at once, not HTTP/2) is still a failed dial: the request moves
        /// to another published connection when it may be sent again, else it fails with the cause and is
        /// not replayed on a new dial.
        /// </para>
        /// </summary>
        private async Task HandOffToHttp2Async(
            ConnectionLease lease,
            bool holdPermitUntilPublished,
            RouteKey route,
            Http2ConnectionManager.ExtraDialClaim extraDial,
            Http2ConnectionManager.ColdDialClaim coldDial,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken)
        {
            bool hasFallback = extraDial != null;
            var dialedStream = lease.Connection.Stream;
            var connection = await _h2HandOff.PublishAsync(
                    lease,
                    holdPermitUntilPublished,
                    route,
                    extraDial,
                    coldDial,
                    request,
                    context,
                    ct)
                .ConfigureAwait(false);
            Http2RetryableRequestException failure = null;
            try
            {
                // The saturated connection can still take this request, so it is not risked on the new one. When
                // the new one failed, the dispatch below reports the request as not sent.
                if (hasFallback)
                    await Http2HandOff.WaitToJoinAsync(connection, request, context, ct).ConfigureAwait(false);

                await DispatchOnH2ConnectionAsync(connection, request, route.IsTunnel, handler, context, ct, callerToken)
                    .ConfigureAwait(false);
                return;
            }
            // Only for the connection this request dialed: on another request's connection a failure follows the
            // normal retry rules (DispatchAsync).
            catch (Exception ex) when (
                connection.HandshakeFailure != null &&
                connection.RunsOver(dialedStream) &&
                (failure = FindH2Retryable(ex)) != null)
            {
                // Handled below, outside the clause.
            }

            // Not processed means not sent here (the server's SETTINGS never arrived, so no stream was refused):
            // even a one-shot body was not opened.
            if (failure.RequestNotProcessed || ShouldRetryH2Request(failure, request, attempt: 0, ct))
            {
                var fallback = await _h2HandOff.JoinFallbackAsync(
                        _h2HandOff.GetAcceptingConnection(route),
                        route,
                        request,
                        context,
                        ct)
                    .ConfigureAwait(false);
                if (fallback != null)
                {
                    context.RecordEvent(hasFallback ? "TransportH2ExtraDialFallback" : "TransportH2DialFallback");
                    await DispatchOnH2ConnectionAsync(fallback, request, route.IsTunnel, handler, context, ct, callerToken)
                        .ConfigureAwait(false);
                    return;
                }
            }

            throw new UHttpException(connection.HandshakeFailure);
        }

        /// <summary>Moves an owned reference out of a local: the callee owns it from here.</summary>
        private static T Take<T>(ref T owned) where T : class
        {
            var value = owned;
            owned = null;
            return value;
        }

        /// <summary>
        /// Dispatches an HTTP/1.1 request through the proxy, retrying once on a new proxy connection
        /// when a reused one turns out stale (<see cref="DispatchHttp11WithStaleRetryAsync"/>). Returns
        /// how the response ended (<see cref="ReachedHandler"/>): a proxy-challenge result only when
        /// <paramref name="interceptBasicProxyChallenge"/> is set and the proxy answered with a
        /// Basic 407, which was consumed (connection pooled or closed) without reaching the handler.
        /// <paramref name="preparedLease"/>, when given, is owned by this call from its start.
        /// <paramref name="proxyAuthorization"/> goes out with a forwarded request only
        /// (<see cref="Http11RetryRoute.Hop"/>, #834). With <paramref name="offerHttp2"/> false (a forwarded
        /// request, or #707) a new tunnel offers only <c>http/1.1</c>.
        /// </summary>
        private Task<LeaseDispatchResult> DispatchProxyHttp11WithRetryAsync(
            string proxyHost,
            int proxyPort,
            string poolKeyOverride,
            bool establishTunnel,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            string proxyAuthorization,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            ConnectionLease preparedLease = null,
            bool interceptBasicProxyChallenge = false,
            bool offerHttp2 = false)
        {
            var route = Http11RetryRoute.ViaProxy(
                proxyHost,
                proxyPort,
                poolKeyOverride,
                establishTunnel,
                targetHost,
                targetPort,
                proxy,
                proxyAuthorization,
                offerHttp2);
            // Not awaited here: nothing follows the dispatch (#823).
            return preparedLease != null
                ? DispatchHttp11WithStaleRetryAsync(
                    route, preparedLease, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge)
                : AcquireThenDispatchProxyHttp11Async(
                    route, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge);
        }

        private async Task<LeaseDispatchResult> AcquireThenDispatchProxyHttp11Async(
            Http11RetryRoute route,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge)
        {
            var lease = await route.AcquirePreparedProxyLeaseAsync(
                    _proxyConnector,
                    skipIdle: false,
                    context,
                    deadline.Token)
                .ConfigureAwait(false);

            return await DispatchHttp11WithStaleRetryAsync(
                    route, lease, request, handler, context, deadline, callerToken, interceptBasicProxyChallenge)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The one HTTP/1.1 dispatch with the stale-connection retry, for direct and proxied requests
        /// (#830). The first attempt on <paramref name="lease"/> is armed with the first-byte watchdog
        /// when that connection is reused (<see cref="Http11StaleRetryPolicy.GetFirstByteTimeout"/>). When a
        /// reused connection fails or stays silent before any response byte and the request may be
        /// replayed (RFC 9112 section 9.3.1, RFC 9110 section 9.2.2), it is sent once more on a new
        /// connection from <paramref name="route"/>; that retry is not armed (#821) and is not retried
        /// again. Owns <paramref name="lease"/> and the retry lease: each is disposed, pooled or handed
        /// to the response body exactly once. Returns a delivered result once the response reached
        /// <paramref name="handler"/> (<see cref="ReachedHandler"/>); a proxy-challenge result only for a
        /// Basic 407 consumed under <paramref name="interceptBasicProxyChallenge"/>.
        /// </summary>
        private async Task<LeaseDispatchResult> DispatchHttp11WithStaleRetryAsync(
            Http11RetryRoute route,
            ConnectionLease lease,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            RequestDeadline deadline,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge = false)
        {
            var writeState = new Http11RequestWriteState();
            var failure = Http11AttemptFailure.Rethrow;
            try
            {
                var result = await DispatchOnLeaseAsync(
                        lease,
                        request,
                        route.Hop,
                        handler,
                        context,
                        writeState,
                        deadline,
                        callerToken,
                        interceptBasicProxyChallenge,
                        _staleRetryPolicy.GetFirstByteTimeout(lease.Connection.IsReused, request))
                    .ConfigureAwait(false);
                var completedLease = lease;
                lease = null;
                return CompleteLeaseDispatch(completedLease, result);
            }
            // One filtered clause per try, not two: IL2CPP (Unity 2021.3) emits the clauses of a try that
            // has an exception filter as nested C++ try blocks, so a later clause can catch what an
            // earlier one threw (#320). The policy classifies the failure once, here, and the retry runs
            // after the try statement, outside every clause.
            catch (Exception ex) when (
                (failure = _staleRetryPolicy.ClassifyAttemptFailure(
                    ex,
                    lease != null && lease.Connection.IsReused,
                    request,
                    writeState,
                    deadline.Token)) != Http11AttemptFailure.Rethrow)
            {
                if (failure == Http11AttemptFailure.CommittedNonReplayableBody)
                    throw Http11StaleRetryPolicy.CreateCommittedNonReplayableBodyFailure(ex);

                lease.Dispose();
                lease = null;
            }
            finally
            {
                lease?.Dispose();
            }

            // The first-byte bound cancelled the request's token to end the silent read: the retry gets a new
            // one under the same deadline (#823).
            if (deadline.FirstByteExpired)
                deadline.RenewAfterFirstByteExpiry();
            var ct = deadline.Token;

            context.RecordEvent("TransportRetryStale");
            context.RecordEvent(route.ViaProxyConnection ? "TransportProxyConnecting" : "TransportConnecting");

            ConnectionLease freshLease = null;
            try
            {
                freshLease = await route.AcquireFreshLeaseAsync(_pool, _proxyConnector, context, ct)
                    .ConfigureAwait(false);

                if (route.NegotiatedHttp2(freshLease, _proxyConnector))
                {
                    // The same hand-off as the first attempt; no claims, since this dial was never
                    // claimed (the first attempt's were released when it went HTTP/1.1).
                    await HandOffToHttp2Async(
                            Take(ref freshLease),
                            holdPermitUntilPublished: !route.ViaProxyConnection,
                            route.BuildHttp2RouteKey(_proxyConnector),
                            extraDial: null,
                            coldDial: null,
                            request,
                            handler,
                            context,
                            ct,
                            callerToken)
                        .ConfigureAwait(false);
                    return LeaseDispatchResult.ResponseDelivered;
                }

                // Not armed (#821) and not retried again. The request is replayable (the filter above
                // retries nothing else), so no committed non-replayable body can fail here.
                var retryResult = await DispatchOnLeaseAsync(
                        freshLease,
                        request,
                        route.Hop,
                        handler,
                        context,
                        new Http11RequestWriteState(),
                        deadline,
                        callerToken,
                        interceptBasicProxyChallenge)
                    .ConfigureAwait(false);
                var completedFreshLease = freshLease;
                freshLease = null;
                return CompleteLeaseDispatch(completedFreshLease, retryResult);
            }
            finally
            {
                freshLease?.Dispose();
            }
        }

        private static bool ResolveAllowCleartext(UHttpRequest request)
        {
            if (request?.Metadata != null &&
                request.Metadata.TryGetValue(RequestMetadataKeys.AllowCleartext, out var value) &&
                value is bool allow)
            {
                return allow;
            }

            return CleartextTrafficPolicy.DefaultAllowCleartext;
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

        /// <summary>
        /// RFC 9110 Section 10.1.1: a 417 to a request with a 100-continue expectation SHOULD be
        /// repeated without it. Only when the 417 arrived before any body byte was sent (an early
        /// final response; after a 100 or the wait timeout the body went out and the 417 is the
        /// server's answer to the whole request), 100-continue was the only expectation, and the
        /// body can be sent again. The repeat carries no <c>Expect</c>, so a second 417 is returned.
        /// An empty chunked body commits no body byte but its terminator was sent: the message is
        /// complete and the 417 answers it, so it is not repeated either (#665).
        /// </summary>
        internal static bool ShouldRetryWithoutExpectation(
            ParsedResponseHead head,
            UHttpRequest request,
            Http11RequestWriteState requestWriteState)
        {
            return head != null &&
                head.StatusCode == 417 &&
                requestWriteState != null &&
                !requestWriteState.HasCommittedBodyBytes &&
                !requestWriteState.HasWrittenCompleteMessage &&
                ExpectContinueHelper.CanRepeatWithoutExpectation(request);
        }

        /// <summary>How <see cref="DispatchOnLeaseAsync"/> left its lease.</summary>
        private enum LeaseDispatchResult
        {
            /// <summary>The response reached the handler; its body source owns the lease.</summary>
            ResponseDelivered,

            /// <summary>
            /// A 407 response reached the handler (its body source owns the lease): the proxy did not
            /// accept the credentials the request carried, if any (#829).
            /// </summary>
            ProxyAuthenticationRequiredDelivered,

            /// <summary>A Basic 407 was consumed and its body drained; the lease can be pooled.</summary>
            ProxyChallengeDrained,

            /// <summary>A Basic 407 was consumed but the connection cannot carry another request.</summary>
            ProxyChallengeConnectionUnusable
        }

        /// <summary>
        /// Settles the lease after <see cref="DispatchOnLeaseAsync"/> returned and returns
        /// <paramref name="result"/>: a delivered response leaves the lease to its body source; a
        /// consumed proxy challenge pools or destroys it.
        /// </summary>
        private static LeaseDispatchResult CompleteLeaseDispatch(ConnectionLease lease, LeaseDispatchResult result)
        {
            switch (result)
            {
                case LeaseDispatchResult.ResponseDelivered:
                case LeaseDispatchResult.ProxyAuthenticationRequiredDelivered:
                    break;
                case LeaseDispatchResult.ProxyChallengeDrained:
                    lease.ReturnToPool();
                    break;
                default:
                    lease.Dispose();
                    break;
            }

            return result;
        }

        /// <summary>True when the response reached the handler (its body source owns the lease).</summary>
        private static bool ReachedHandler(LeaseDispatchResult result) =>
            result == LeaseDispatchResult.ResponseDelivered ||
            result == LeaseDispatchResult.ProxyAuthenticationRequiredDelivered;

        private async Task<LeaseDispatchResult> DispatchOnLeaseAsync(
            ConnectionLease lease,
            UHttpRequest request,
            ProxyHop hop,
            IHttpHandler handler,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            RequestDeadline deadline,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge = false,
            TimeSpan firstByteTimeout = default)
        {
            var ct = deadline.Token;
            ParsedResponseHead parsedHead;
            using (ConnectionCancellation.RegisterDisposeOnCancel(lease.Connection, ct))
            {
                try
                {
                    parsedHead = await SendOnLeaseAsync(lease, request, hop, context, requestWriteState, deadline, firstByteTimeout)
                        .ConfigureAwait(false);
                }
                // An expired first-byte bound cancels ct too, but it is a silent connection, not a cancellation.
                catch (Exception ex) when (
                    ConnectionCancellation.IsFailureFromCancellation(ex, ct) && !deadline.FirstByteExpired)
                {
                    throw new OperationCanceledException("HTTP/1.1 response header read was cancelled.", ex, ct);
                }
            }

            // Disposing the registration waits for a running callback; if the token fired after
            // the head was parsed, the connection may already be gone, so it must not reach the
            // body source or the pool.
            if (ct.IsCancellationRequested)
            {
                parsedHead.Dispose();
                ct.ThrowIfCancellationRequested();
            }

            using var head = parsedHead;

            // RFC 9112 Section 9.6: a client that sent "close" sends no further request on this
            // connection, whatever the response says, so it never reaches the pool (#672).
            if (RequestAsksToCloseConnection(request))
                head.KeepAlive = false;

            // RFC 9112 Section 6.1: a client sends Transfer-Encoding only to a server it knows handles
            // HTTP/1.1. An HTTP/1.0 peer's keep-alive is optional to honor (RFC 9112 Section 9.3) and is
            // declined, so its connection never carries a later chunked request (#627).
            if (head.IsHttp10)
                head.KeepAlive = false;

            if (ShouldRetryWithoutExpectation(head, request, requestWriteState))
            {
                // RFC 9110 Section 10.1.1 (#214): the 417 never reaches the handler. The head and its
                // unread body go with this lease, which the caller destroys (KeepAlive is false, the
                // body was never sent); DispatchAsync repeats the request without Expect.
                throw new ExpectationFailedRetrySignal();
            }

            if (interceptBasicProxyChallenge && ProxyConnector.IsBasicProxyChallenge(head))
            {
                // The 407 never reaches the handler: the caller retries once with Basic (#236).
                // The drain stays under dispose-on-cancel like the head read (#162).
                bool drained;
                using (ConnectionCancellation.RegisterDisposeOnCancel(lease.Connection, ct))
                {
                    drained = await ProxyConnector.TryDrainProxyChallengeBodyAsync(head, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                context.RecordEvent("TransportProxyAuthChallenge");
                return drained
                    ? LeaseDispatchResult.ProxyChallengeDrained
                    : LeaseDispatchResult.ProxyChallengeConnectionUnusable;
            }

            // A streamed body outlives the request timeout; its reads are bounded only by the consumer's
            // token and, when set, the idle-read timeout (#1227).
            bool streamingResponse = context.GetState(
                TransportBehaviorFlags.StreamingResponseRequested,
                false);
            var transportBodyReadToken = streamingResponse ? CancellationToken.None : ct;
            // ct is linked to the caller's token, so reads with that token need no source of their own (#642).
            // Only for a buffered collector (BufferedDispatchBridge sets the flag to false), which awaits its
            // reads inside the callback: without the flag a handler may leave a read pending past the dispatch,
            // whose end disposes the source of ct.
            var linkedCallerToken = context.GetState(TransportBehaviorFlags.StreamingResponseRequested, true)
                ? CancellationToken.None
                : callerToken;
            var proxyAuthenticationRequired = head.StatusCode == 407;

            // From here the body source holds the lease, possibly past this dispatch. An owned pool closes
            // it in Dispose; on a shared pool this transport's Dispose has to (#663).
            if (!_ownsPool)
                lease.CloseWhenCancelled(_lifetimeCts.Token);

            await EmitParsedResponseHeadAsync(
                    head,
                    lease,
                    handler,
                    context,
                    transportBodyReadToken,
                    context.GetEffectiveTimeout(request),
                    _streamingOptions,
                    _lifetimeCts.Token,
                    streamingResponse ? _streamingOptions.StreamingResponseIdleTimeoutMs : 0,
                    linkedCallerToken)
                .ConfigureAwait(false);

            context.RecordEvent("TransportComplete");
            return proxyAuthenticationRequired
                ? LeaseDispatchResult.ProxyAuthenticationRequiredDelivered
                : LeaseDispatchResult.ResponseDelivered;
        }

        private static async Task EmitParsedResponseHeadAsync(
            ParsedResponseHead head,
            ConnectionLease lease,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken transportBodyReadToken,
            TimeSpan requestTimeout,
            StreamingOptions streamingOptions,
            CancellationToken transportLifetimeToken,
            int idleReadTimeoutMs,
            CancellationToken linkedCallerToken)
        {
            if (head == null)
                throw new ArgumentNullException(nameof(head));
            if (lease == null)
                throw new ArgumentNullException(nameof(lease));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            var safeHandler = HandlerCallbackSafetyWrapper.Wrap(handler, context);
            Http11ResponseBodySource bodySource = null;
            try
            {
                bodySource = new Http11ResponseBodySource(
                    head,
                    lease,
                    transportBodyReadToken,
                    requestTimeout,
                    streamingOptions,
                    transportLifetimeToken,
                    idleReadTimeoutMs,
                    linkedCallerToken);

                await safeHandler.OnResponseStartAsync(
                        head.StatusCode,
                        head.Headers,
                        bodySource,
                        context)
                    .ConfigureAwait(false);

                // The handler may keep the body; this dispatch and its linked token source end now.
                bodySource.EndRequestScope();
            }
            catch
            {
                bodySource?.Abort();
                throw;
            }
        }

        /// <summary>
        /// Both protocols leave prohibited names out of the Trailer header field, as they never send
        /// such a trailer (RFC 9110 Section 6.5.1, #635); the omission is recorded, with the names.
        /// </summary>
        internal static void RecordOmittedRequestTrailers(UHttpRequest request, RequestContext context)
        {
            var content = request.Content;
            if (content == null || content.TrailerProvider == null)
                return;

            var omitted = TrailerFieldValidator.GetProhibitedRequestTrailers(content.DeclaredTrailerNames);
            if (omitted == null)
                return;

            context.RecordEvent(
                "TransportRequestTrailerOmitted",
                new Dictionary<string, object> { ["names"] = omitted });
        }

        /// <summary>
        /// One HTTP/1.1 exchange on <paramref name="lease"/> (<see cref="Http11Exchange"/>): a per-response
        /// reader over the connection, the transport's streaming options, the first-byte watchdog of a
        /// reused connection, and <see cref="AbortLeaseConnection"/> to end a read the exchange abandons.
        /// </summary>
        private Task<ParsedResponseHead> SendOnLeaseAsync(
            ConnectionLease lease,
            UHttpRequest request,
            ProxyHop hop,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            RequestDeadline deadline,
            TimeSpan firstByteTimeout = default)
        {
            var stream = lease.Connection.Stream;
            // The body writer checks the socket for an early final response (#1164): a peek on plaintext,
            // one head read through the reader on TLS (#1470), where the socket holds ciphertext.
            return Http11Exchange.SendAsync(
                stream,
                new BufferedStreamReader(stream),
                request,
                new Http11ExchangeOptions(
                    _streamingOptions,
                    firstByteTimeout,
                    AbortLeaseConnection,
                    lease,
                    lease.Connection.Socket,
                    earlyResponseOverTls: lease.Connection.IsSecure,
                    hop,
                    deadline),
                context,
                requestWriteState,
                deadline.Token);
        }

        /// <summary>
        /// Ends a read the exchange gave up on (the first-byte watchdog, a cancelled expect-continue
        /// wait): shuts the socket down, as <see cref="ConnectionCancellation.RegisterDisposeOnCancel"/> does, because Mono and
        /// IL2CPP ignore a read token once the read is pending, and disposes the lease, which closes the
        /// connection and gives the per-host permit back. Idempotent.
        /// </summary>
        private static readonly Action<object> AbortLeaseConnection = static state =>
        {
            var lease = (ConnectionLease)state;
            try { lease.Connection?.Socket?.Shutdown(SocketShutdown.Both); } catch { /* not connected or already closed */ }
            try { lease.Dispose(); } catch { /* best effort */ }
        };

        private static bool RequestAsksToCloseConnection(UHttpRequest request)
        {
            var values = request.Headers.GetFieldValues("Connection");
            for (int i = 0; i < values.Count; i++)
            {
                if (ExpectContinueHelper.HeaderValueContainsToken(values[i], "close"))
                    return true;
            }

            return false;
        }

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
