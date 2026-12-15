#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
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
        private readonly Http11StaleRetryPolicy _staleRetryPolicy;
        private readonly Http2ConnectionManager _h2Manager;

        // Asked by the pool once a request that waited for the per-host permit got it: true when an
        // HTTP/2 connection the request can use was published meanwhile, so it skips its dial (#736).
        private readonly Func<string, int, bool> _h2UsableAfterPermitWait;
        private readonly TlsBackend _tlsBackend;
        private readonly StreamingOptions _streamingOptions;
        // Fixed at construction from Http2Options.EnableHttp2ThroughConnectTunnels (#103); read-only
        // afterwards, so connection threads read it without synchronization.
        private readonly bool _http2ThroughConnectTunnels;
        private int _disposed; // 0 = not disposed, 1 = disposed (Interlocked for atomic CAS)

        // Linked into every dispatch's token and cancelled first by Dispose, so requests in flight fail
        // promptly (#858). Never disposed itself: a dispatch racing Dispose may still link to its token.
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();

        /// <summary>
        /// Backward-compatible constructor signature retained for binary compatibility.
        /// </summary>
        public RawSocketTransport(TcpConnectionPool pool = null, TlsBackend tlsBackend = TlsBackend.Auto)
            : this(pool, tlsBackend, new Http2Options(), new StreamingOptions())
        {
        }

        /// <summary>
        /// Creates a transport with explicit HTTP/2 options and default <see cref="StreamingOptions"/>.
        /// </summary>
        /// <param name="pool">Connection pool; null creates one. The transport takes ownership of the
        /// pool, including one you pass, and disposes it in <c>Dispose</c>; do not share it with another owner.</param>
        /// <param name="tlsBackend">TLS backend selection.</param>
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
        /// <param name="pool">Connection pool; null creates one. The transport disposes the pool it uses.</param>
        /// <param name="tlsBackend">TLS backend selection.</param>
        /// <param name="http2Options">HTTP/2 settings; must not be null.</param>
        /// <param name="streamingOptions">Buffer sizes and thresholds for streaming bodies; must not be null.</param>
        /// <exception cref="ArgumentNullException">An options argument is null.</exception>
        public RawSocketTransport(
            TcpConnectionPool pool,
            TlsBackend tlsBackend,
            Http2Options http2Options,
            StreamingOptions streamingOptions)
        {
            if (http2Options == null)
            {
                throw new ArgumentNullException(nameof(http2Options));
            }
            if (streamingOptions == null)
            {
                throw new ArgumentNullException(nameof(streamingOptions));
            }

            _pool = pool ?? new TcpConnectionPool(
                maxConnectionsPerHost: PlatformConfig.RecommendedMaxConcurrency,
                tlsBackend: tlsBackend);
            _staleRetryPolicy = new Http11StaleRetryPolicy(_pool.ReusedConnectionFirstByteTimeout);
            _streamingOptions = streamingOptions.Clone();
            _h2Manager = new Http2ConnectionManager(http2Options, _streamingOptions);
            _h2UsableAfterPermitWait = (h, p) => _h2Manager.GetIfExists(h, p) != null;
            _tlsBackend = tlsBackend;
            _http2ThroughConnectTunnels = http2Options.EnableHttp2ThroughConnectTunnels;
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
        /// </summary>
        public static void EnsureRegistered()
        {
            HttpTransportFactory.RegisterUnlessCurrent(
                Registration.Default,
                Registration.WithBackend,
                Registration.WithOptions,
                Registration.Capabilities);
        }

        // The factories live in static fields so every EnsureRegistered call passes the same
        // delegate instances and HttpTransportFactory can recognize its own registration (#275).
        private static class Registration
        {
            internal static readonly Func<IHttpTransport> Default = () => new RawSocketTransport();

            internal static readonly Func<TlsBackend, IHttpTransport> WithBackend =
                tlsBackend => new RawSocketTransport(tlsBackend: tlsBackend);

            internal static readonly Func<TlsBackend, ConnectionPoolOptions, Http2Options, StreamingOptions, IHttpTransport>
                WithOptions = (tlsBackend, poolOptions, http2Options, streamingOptions) =>
                    new RawSocketTransport(
                        pool: new TcpConnectionPool(
                            maxConnectionsPerHost: poolOptions.MaxConnectionsPerHost,
                            connectionIdleTimeout: poolOptions.ConnectionIdleTimeout,
                            tlsBackend: tlsBackend,
                            dnsTimeout: TimeSpan.FromMilliseconds(poolOptions.DnsTimeoutMs),
                            happyEyeballsOptions: poolOptions.HappyEyeballs,
                            socketIoMode: poolOptions.SocketIoMode,
                            connectTimeout: poolOptions.ConnectTimeout,
                            reusedConnectionFirstByteTimeout: poolOptions.ReusedConnectionFirstByteTimeout),
                        tlsBackend: tlsBackend,
                        http2Options: http2Options,
                        streamingOptions: streamingOptions);

            internal static readonly Func<TransportCapabilities> Capabilities = ProbeCapabilities;
        }

        // HTTP/2 needs ALPN: SslStream negotiates it on this runtime (never on Unity's runtimes), or
        // the BouncyCastle provider is present. Read lazily (HttpTransportFactory.Capabilities), so registration at startup does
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
        /// Sends <paramref name="request"/> over HTTP/1.1 or HTTP/2 (direct, or through the proxy in
        /// <see cref="RequestMetadataKeys.ProxySettings"/>) and reports the response to
        /// <paramref name="handler"/>. Network and protocol failures reach the handler as
        /// <see cref="UHttpException"/>; HTTP error statuses are normal responses. Thread-safe: any number
        /// of dispatches may run concurrently.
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

            var effectiveRequest = PrepareEffectiveRequest(request, context);

            context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);

            try
            {
                handler.OnRequestStart(effectiveRequest, context);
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

            try
            {
                await DispatchCoreAsync(effectiveRequest, handler, context, cancellationToken)
                    .ConfigureAwait(false);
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

        private static UHttpException MapException(Exception ex) =>
            ex as UHttpException ??
            new UHttpException(new UHttpError(UHttpErrorType.NetworkError, ex.Message, ex));

        // Replays of one request after HTTP/2 failures that RFC 9113 Section 8.7 marks as unprocessed
        // (REFUSED_STREAM, above a GOAWAY last-stream-id). Bounded so a peer that refuses every stream
        // cannot loop a request forever.
        internal const int MaxH2UnprocessedRetries = 3;

        /// <summary>
        /// A not-processed failure is replayed for any method (RFC 9113 Section 8.7); a connection
        /// failure before the response started only for idempotent methods (RFC 9110 Section 9.2.2) and
        /// once. Both need a body that can be sent again.
        /// </summary>
        internal static bool ShouldRetryH2Request(
            Http2RetryableRequestException failure,
            UHttpRequest request,
            int attempt,
            CancellationToken ct)
        {
            if (failure == null ||
                ct.IsCancellationRequested ||
                request.Content.Replayability == RequestBodyReplayability.NonReplayable)
            {
                return false;
            }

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
        /// in place (RFC 9113 Section 5.4.2).
        /// </summary>
        private async Task DispatchOnH2ConnectionAsync(
            Http2Connection connection,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken)
        {
            try
            {
                await connection.DispatchAsync(request, handler, context, ct, callerToken).ConfigureAwait(false);
            }
            catch (Exception) when (!connection.AcceptsNewStreams)
            {
                _h2Manager.EvictIfUnusable(connection);
                throw;
            }
        }

        /// <summary>
        /// Shuts the socket down and disposes the connection when <paramref name="ct"/> fires. Mono and
        /// IL2CPP <see cref="NetworkStream"/> ignore the token once a read is pending, so a peer that
        /// accepts and never writes would otherwise hold the request, the lease and the per-host and
        /// global permits past the request timeout (#162). The shutdown ends the pending read and
        /// tells the peer at once; the socket handle itself belongs to the base stream, which releases
        /// it only after that read ended (#384), so this never disposes the socket directly. The
        /// caller disposes the registration before the connection is pooled or handed to a response
        /// body source.
        /// </summary>
        private static CancellationTokenRegistration RegisterDisposeOnCancel(
            PooledConnection connection,
            CancellationToken ct)
        {
            if (!ct.CanBeCanceled)
                return default;

            return ct.Register(static state =>
            {
                var pooled = (PooledConnection)state;
                try { pooled.Socket?.Shutdown(SocketShutdown.Both); } catch { /* not connected or already closed */ }
                try { pooled.Dispose(); } catch { /* best effort */ }
            }, connection);
        }

        /// <summary>
        /// A read or write that fails after <see cref="RegisterDisposeOnCancel"/> tore the connection
        /// down surfaces as ObjectDisposedException, IOException or a platform-specific error; it is
        /// a cancellation, which the dispatch catch ladder maps to Timeout or OperationCanceled.
        /// </summary>
        private static bool IsFailureFromCancellation(Exception ex, CancellationToken ct)
        {
            return ct.IsCancellationRequested && !(ex is OperationCanceledException);
        }

        private UHttpRequest PrepareEffectiveRequest(UHttpRequest request, RequestContext context)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (!ShouldAutoInjectExpectContinue(request))
            {
                if (!ReferenceEquals(context?.Request, request))
                    context?.UpdateRequest(request);

                return request;
            }

            var effectiveRequest = request.CopyWithSharedContent().WithExpectContinue();
            context?.UpdateRequest(effectiveRequest);
            return effectiveRequest;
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

        private async Task DispatchCoreAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(RawSocketTransport));

            // 1. Create timeout enforcement (the transport lifetime is linked in: Dispose cancels it, #858)
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
            timeoutCts.CancelAfter(request.Timeout);
            var ct = timeoutCts.Token;

            // 2. Validate URI and extract connection params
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
            // server name and the certificate reference identity are unchanged.
            var host = WireHost.LookupHost(request.Uri, wireHost);
            var port = request.Uri.Port;
            var secure = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase);
            // #828/#832: decided per dispatch against the URI actually sent (a redirect hop re-resolves
            // the client policy; a request-level BypassList applies; a non-http:// proxy is rejected).
            var proxy = RequestProxyResolver.ResolveForDispatch(request);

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

            // 3. Record transport start
            context.RecordEvent("TransportStart");

            // 4. Dispatch. An HTTP/2 failure marked retryable (stream refused or above a GOAWAY
            // last-stream-id, or the connection failed before the response started) is replayed on a
            // fresh attempt, bounded, within the same timeout. An HTTP/1.1 early 417 to a replayable
            // request is repeated once without Expect (RFC 9110 Section 10.1.1, #214): the copy has
            // no Expect header, so it cannot raise the signal again. One filtered clause, not two:
            // IL2CPP nests the clauses of a filtered try (#320).
            var dispatchRequest = request;
            int h2Attempt = 0;
            while (true)
            {
                try
                {
                    await DispatchAttemptAsync(
                            dispatchRequest,
                            handler,
                            context,
                            host,
                            port,
                            secure,
                            proxy,
                            timeoutCts,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (
                    ex is ExpectationFailedRetrySignal ||
                    (Volatile.Read(ref _disposed) == 0 &&
                     ShouldRetryH2Request(FindH2Retryable(ex), dispatchRequest, h2Attempt, ct)))
                {
                    if (ex is ExpectationFailedRetrySignal)
                    {
                        dispatchRequest = dispatchRequest.CopyWithSharedContent().WithExpectContinue(false);
                        context.UpdateRequest(dispatchRequest);
                        continue;
                    }

                    context.RecordEvent(FindH2Retryable(ex).RequestNotProcessed
                        ? "TransportH2RetryUnprocessed"
                        : "TransportH2StaleRetry");
                    h2Attempt++;
                }
            }
        }

        private async Task DispatchAttemptAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            string host,
            int port,
            bool secure,
            ProxySettings proxy,
            CancellationTokenSource timeoutCts,
            CancellationToken cancellationToken)
        {
            var ct = timeoutCts.Token;
            try
            {
                if (proxy != null)
                {
                    await DispatchViaProxyAsync(
                        request,
                        handler,
                        context,
                        host,
                        port,
                        secure,
                        proxy,
                        ct,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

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
                    while (true)
                    {
                        // 4a. HTTP/2 fast path (TLS only), checked again after awaiting another request's
                        // dial and after a permit wait that an HTTP/2 publish made unnecessary.
                        if (secure)
                        {
                            var h2Conn = _h2Manager.GetIfExists(host, port, out extraDial);
                            if (h2Conn != null)
                            {
                                context.RecordEvent("TransportH2Reuse");
                                await DispatchOnH2ConnectionAsync(h2Conn, request, handler, context, ct, cancellationToken)
                                    .ConfigureAwait(false);
                                return;
                            }

                            // Cold origin: one dial at a time (RFC 9113 Section 9.1). A request whose
                            // awaited dial did not yield HTTP/2 dials itself instead of awaiting again.
                            if (extraDial == null && !dialOwn)
                            {
                                var pendingDial = _h2Manager.ClaimOrJoinColdDial(host, port, out coldDial);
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
                                    host, port, secure, secure ? _h2UsableAfterPermitWait : null, ct)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            dialFallback = FallBackAfterFailedDial(ref extraDial, ref coldDial, host, port, secure, context, ct);
                            if (dialFallback == null)
                                throw;
                        }

                        if (dialFallback != null)
                        {
                            await DispatchOnH2ConnectionAsync(dialFallback, request, handler, context, ct, cancellationToken)
                                .ConfigureAwait(false);
                            return;
                        }

                        if (lease != null)
                            break;

                        // An HTTP/2 connection was published while this request waited for the per-host
                        // permit: use it instead of dialing.
                        _h2Manager.ReleaseExtraDial(ref extraDial);
                        _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.Http2);
                    }

                    // 4c. Protocol routing based on ALPN
                    if (lease.Connection.NegotiatedAlpnProtocol == "h2")
                    {
                        context.RecordEvent("TransportH2Init");
                        // The permit stays held until the connection is published or its preface failed:
                        // a request woken by an earlier release would find no connection yet and dial a
                        // redundant one (#736).
                        lease.DetachConnection();
                        Http2Connection h2Conn;
                        try
                        {
                            try
                            {
                                h2Conn = await _h2Manager.GetOrCreateAsync(
                                    host, port, lease.Connection.Stream, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                lease.Dispose();
                            }
                        }
                        catch
                        {
                            h2Conn = FallBackAfterFailedDial(ref extraDial, ref coldDial, host, port, secure, context, ct);
                            if (h2Conn == null)
                                throw;
                        }

                        lease = null;
                        _h2Manager.ReleaseExtraDial(ref extraDial);
                        _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.Http2);
                        await DispatchOnH2ConnectionAsync(h2Conn, request, handler, context, ct, cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    _h2Manager.ReleaseExtraDial(ref extraDial);
                    _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.NotHttp2);

                    // 4d. HTTP/1.1 path
                    var h1Lease = lease;
                    lease = null; // the stale-retry routine owns it now
                    await DispatchHttp11WithStaleRetryAsync(
                            Http11RetryRoute.Direct(host, port, secure),
                            h1Lease,
                            request,
                            request,
                            handler,
                            context,
                            ct,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    lease?.Dispose();
                    _h2Manager.ReleaseExtraDial(ref extraDial);
                    _h2Manager.CompleteColdDial(ref coldDial, FailedColdDialOutcome(ct));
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
                            timeoutCts,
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
        /// a handler fault returns the handler's own exception. When <paramref name="transportDisposed"/>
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
                return new UHttpException(new UHttpError(
                    UHttpErrorType.NetworkError,
                    "The transport was disposed while the request was in flight.",
                    ex));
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
                            return CreateRequestTimeout(request, mapped);
                        if (callerCanceled)
                            return new OperationCanceledException("Request was cancelled", mapped, cancellationToken);
                    }

                    return mapped;
                case HandlerCallbackException handlerFault:
                    context.RecordEvent("RequestFailed");
                    return handlerFault.InnerException ?? handlerFault;
                case OperationCanceledException _ when !timedOut && !callerCanceled:
                    // Neither the caller nor the deadline cancelled: a library-internal cancellation (a
                    // connection or stream torn down) is a network failure, never an
                    // OperationCanceledException the caller did not ask for (#409).
                    return new UHttpException(new UHttpError(UHttpErrorType.NetworkError, ex.Message, ex));
                case OperationCanceledException _:
                case IOException _ when timedOut || callerCanceled:
                case SocketException _ when timedOut || callerCanceled:
                // A body stream that reports the caller's cancellation or the deadline as an I/O
                // fault is the cancellation or the timeout, not a caller fault (#669).
                case Http11RequestException _ when (timedOut || callerCanceled) &&
                    (ex.InnerException is IOException || ex.InnerException is SocketException):
                    return timedOut
                        ? CreateRequestTimeout(request, null)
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
                    // faults (by kind) and I/O failures are NetworkError.
                    return Http11Failure.TryMap(ex) ??
                        new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex.Message, ex));
            }
        }

        /// <summary>
        /// The error type of a classified TLS handshake failure (#906). UHttpErrorType has no TLS
        /// value: a negotiation or platform failure is <see cref="UHttpErrorType.Unknown"/> (not
        /// retryable; the same handshake gets the same answer), a backend the build lacks is
        /// <see cref="UHttpErrorType.InvalidRequest"/> (client configuration).
        /// </summary>
        internal static UHttpErrorType MapTlsFailure(TlsFailureCategory category)
        {
            switch (category)
            {
                case TlsFailureCategory.Certificate:
                    return UHttpErrorType.CertificateError;
                case TlsFailureCategory.Configuration:
                    return UHttpErrorType.InvalidRequest;
                default:
                    return UHttpErrorType.Unknown;
            }
        }

        private static UHttpException CreateRequestTimeout(UHttpRequest request, Exception inner) =>
            new UHttpException(new UHttpError(
                UHttpErrorType.Timeout,
                $"Request timed out after {request.Timeout.TotalSeconds}s",
                inner));

        /// <summary>
        /// Sends a request through an HTTP proxy (forward for HTTP, CONNECT tunnel for HTTPS).
        /// </summary>
        private async Task DispatchViaProxyAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            string host,
            int port,
            bool secure,
            ProxySettings proxy,
            CancellationToken ct,
            CancellationToken callerToken)
        {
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

                // RFC 9110 section 11.7.1 / RFC 7617: the forwarded request goes out without
                // credentials; Basic answers a Basic 407 challenge once, and only when the body can
                // be sent again (#236).
                var answerBasicChallenge = proxy.Credentials != null &&
                    proxy.AllowPlaintextProxyAuth &&
                    request.Content.Replayability != RequestBodyReplayability.NonReplayable;
                var forwardedRequest = PrepareHttpProxyForwardRequest(request, proxy, includeCredentials: false);
                var delivered = await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        poolKeyOverride: null,
                        establishTunnel: false,
                        targetHost: null,
                        targetPort: 0,
                        proxy,
                        forwardedRequest,
                        request,
                        handler,
                        context,
                        ct,
                        callerToken,
                        interceptBasicProxyChallenge: answerBasicChallenge)
                    .ConfigureAwait(false);
                if (delivered)
                    return;

                context.RecordEvent("TransportProxyAuthRetry");
                var authenticatedRequest = PrepareHttpProxyForwardRequest(request, proxy, includeCredentials: true);
                await DispatchProxyHttp11WithRetryAsync(
                        proxyHost,
                        proxyPort,
                        poolKeyOverride: null,
                        establishTunnel: false,
                        targetHost: null,
                        targetPort: 0,
                        proxy,
                        authenticatedRequest,
                        request,
                        handler,
                        context,
                        ct,
                        callerToken)
                    .ConfigureAwait(false);
                return;
            }

            var tunnelPoolKey = BuildConnectTunnelPoolKey(proxyHost, proxyPort, host, port);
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
                while (true)
                {
                    // HTTP/2 fast path, checked again after awaiting another request's tunnel.
                    var existingH2 = _h2Manager.GetIfExists(host, port, proxyHost, proxyPort, out extraDial);
                    if (existingH2 != null)
                    {
                        context.RecordEvent("TransportProxyH2Reuse");
                        await DispatchOnH2ConnectionAsync(
                                existingH2,
                                PrepareHttpsProxyTunnelRequest(request),
                                handler,
                                context,
                                ct,
                                callerToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    // Cold tunnel key: one CONNECT tunnel at a time (RFC 9113 Section 9.1). Only when the
                    // tunnel can negotiate h2 at all; HTTP/1.1 tunnels open in parallel. A request whose
                    // awaited tunnel did not yield HTTP/2 opens its own instead of awaiting again.
                    if (!_http2ThroughConnectTunnels || extraDial != null || dialOwn)
                        break;

                    var pendingDial = _h2Manager.ClaimOrJoinColdDial(host, port, proxyHost, proxyPort, out coldDial);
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
                    lease = await AcquirePreparedProxyLeaseAsync(
                            proxyHost,
                            proxyPort,
                            tunnelPoolKey,
                            establishTunnel: true,
                            host,
                            port,
                            proxy,
                            context,
                            ct)
                        .ConfigureAwait(false);
                }
                catch
                {
                    dialFallback = FallBackAfterFailedDial(
                        ref extraDial, ref coldDial, host, port, secure: true, context, ct, proxyHost, proxyPort);
                    if (dialFallback == null)
                        throw;
                }

                var tunneledRequest = PrepareHttpsProxyTunnelRequest(request);
                if (dialFallback != null)
                {
                    await DispatchOnH2ConnectionAsync(dialFallback, tunneledRequest, handler, context, ct, callerToken)
                        .ConfigureAwait(false);
                    return;
                }

                if (IsHttp2Tunnel(lease))
                {
                    context.RecordEvent("TransportProxyH2Init");
                    lease.TransferOwnership();
                    Http2Connection h2Conn;
                    try
                    {
                        h2Conn = await _h2Manager.GetOrCreateAsync(
                                host,
                                port,
                                proxyHost,
                                proxyPort,
                                lease.Connection.Stream,
                                ct)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        h2Conn = FallBackAfterFailedDial(
                            ref extraDial, ref coldDial, host, port, secure: true, context, ct, proxyHost, proxyPort);
                        if (h2Conn == null)
                            throw;
                    }

                    lease = null;
                    _h2Manager.ReleaseExtraDial(ref extraDial);
                    _h2Manager.CompleteColdDial(ref coldDial, Http2ConnectionManager.ColdDialOutcome.Http2);
                    await DispatchOnH2ConnectionAsync(h2Conn, tunneledRequest, handler, context, ct, callerToken)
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
                        host,
                        port,
                        proxy,
                        tunneledRequest,
                        request,
                        handler,
                        context,
                        ct,
                        callerToken,
                        preparedLease)
                    .ConfigureAwait(false);
            }
            finally
            {
                lease?.Dispose();
                _h2Manager.ReleaseExtraDial(ref extraDial);
                _h2Manager.CompleteColdDial(ref coldDial, FailedColdDialOutcome(ct));
            }
        }

        /// <summary>
        /// A direct dial, or with <paramref name="proxyHost"/> a CONNECT tunnel through that proxy
        /// (#1180), or the HTTP/2 preface on it failed. Completes the cold-dial claim, so the requests
        /// awaiting it dial themselves (or claim again after a cancellation), then, unless this request
        /// was cancelled or timed out, falls back to an HTTP/2 connection for the same key (origin, or
        /// origin through that proxy) another request published meanwhile (#736, #1180), or for an extra
        /// dial to the connection it would have queued on (#238). The fallback is a connection the
        /// platform already validated, never this failed one. Null when there is none: the caller
        /// rethrows the dial failure.
        /// </summary>
        private Http2Connection FallBackAfterFailedDial(
            ref Http2ConnectionManager.ExtraDialClaim extraDial,
            ref Http2ConnectionManager.ColdDialClaim coldDial,
            string host,
            int port,
            bool secure,
            RequestContext context,
            CancellationToken ct,
            string proxyHost = null,
            int proxyPort = 0)
        {
            _h2Manager.CompleteColdDial(ref coldDial, FailedColdDialOutcome(ct));
            if (extraDial != null)
                return FallBackAfterFailedExtraDial(ref extraDial, context, ct);

            if (!secure || ct.IsCancellationRequested)
                return null;

            var fallback = proxyHost == null
                ? _h2Manager.GetAcceptingConnection(host, port)
                : _h2Manager.GetAcceptingConnection(host, port, proxyHost, proxyPort);
            if (fallback != null)
                context.RecordEvent("TransportH2DialFallback");

            return fallback;
        }

        private static Http2ConnectionManager.ColdDialOutcome FailedColdDialOutcome(CancellationToken ct)
        {
            return ct.IsCancellationRequested
                ? Http2ConnectionManager.ColdDialOutcome.Abandoned
                : Http2ConnectionManager.ColdDialOutcome.Failed;
        }

        /// <summary>
        /// The dial of the extra connection <paramref name="extraDial"/> claimed failed (#238): unless the
        /// request was cancelled or timed out, it falls back to the connection it would have queued on
        /// with one connection per origin (a refused extra connection, e.g. by a per-client connection
        /// cap, must not fail a request the saturated connection can still serve). Releases the claim.
        /// Null when there was no claim, on cancellation, or when no connection accepts streams any more:
        /// the caller rethrows the dial failure.
        /// </summary>
        private Http2Connection FallBackAfterFailedExtraDial(
            ref Http2ConnectionManager.ExtraDialClaim extraDial,
            RequestContext context,
            CancellationToken ct)
        {
            if (extraDial == null || ct.IsCancellationRequested)
            {
                _h2Manager.ReleaseExtraDial(ref extraDial);
                return null;
            }

            var fallback = _h2Manager.ReleaseExtraDialAndFallBack(ref extraDial);
            if (fallback != null)
                context.RecordEvent("TransportH2ExtraDialFallback");

            return fallback;
        }

        /// <summary>
        /// Dispatches an HTTP/1.1 request through the proxy, retrying once on a new proxy connection
        /// when a reused one turns out stale (<see cref="DispatchHttp11WithStaleRetryAsync"/>). Returns
        /// <c>true</c> once the response reached <paramref name="handler"/>; returns <c>false</c> only
        /// when <paramref name="interceptBasicProxyChallenge"/> is set and the proxy answered with a
        /// Basic 407, which was consumed (connection pooled or closed) without reaching the handler.
        /// <paramref name="preparedLease"/>, when given, is owned by this call from its start.
        /// </summary>
        private async Task<bool> DispatchProxyHttp11WithRetryAsync(
            string proxyHost,
            int proxyPort,
            string poolKeyOverride,
            bool establishTunnel,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            UHttpRequest dispatchRequest,
            UHttpRequest originalRequest,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken,
            ConnectionLease preparedLease = null,
            bool interceptBasicProxyChallenge = false)
        {
            var route = Http11RetryRoute.ViaProxy(
                proxyHost,
                proxyPort,
                poolKeyOverride,
                establishTunnel,
                targetHost,
                targetPort,
                proxy);
            var lease = preparedLease ?? await AcquirePreparedProxyLeaseAsync(
                    route,
                    skipIdle: false,
                    context,
                    ct)
                .ConfigureAwait(false);

            return await DispatchHttp11WithStaleRetryAsync(
                    route,
                    lease,
                    dispatchRequest,
                    originalRequest,
                    handler,
                    context,
                    ct,
                    callerToken,
                    interceptBasicProxyChallenge)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Where the one stale-connection retry of an HTTP/1.1 request gets its new connection (#830):
        /// a newly connected socket to the origin, or a new proxy connection (with a new CONNECT tunnel
        /// when <see cref="EstablishTunnel"/>), never the next idle one. A value, not a delegate, so the
        /// request path allocates nothing for a retry it rarely takes.
        /// </summary>
        private readonly struct Http11RetryRoute
        {
            private Http11RetryRoute(
                bool viaProxy,
                string host,
                int port,
                bool secure,
                string proxyHost,
                int proxyPort,
                string poolKeyOverride,
                bool establishTunnel,
                ProxySettings proxy)
            {
                ViaProxyConnection = viaProxy;
                Host = host;
                Port = port;
                Secure = secure;
                ProxyHost = proxyHost;
                ProxyPort = proxyPort;
                PoolKeyOverride = poolKeyOverride;
                EstablishTunnel = establishTunnel;
                Proxy = proxy;
            }

            /// <summary>True through a forward proxy or CONNECT tunnel; false for a direct connection.</summary>
            public bool ViaProxyConnection { get; }

            /// <summary>The origin (direct) or the tunnel target (null for a forward proxy).</summary>
            public string Host { get; }
            public int Port { get; }
            public bool Secure { get; }
            public string ProxyHost { get; }
            public int ProxyPort { get; }
            public string PoolKeyOverride { get; }
            public bool EstablishTunnel { get; }
            public ProxySettings Proxy { get; }

            public static Http11RetryRoute Direct(string host, int port, bool secure) =>
                new Http11RetryRoute(false, host, port, secure, null, 0, null, false, null);

            public static Http11RetryRoute ViaProxy(
                string proxyHost,
                int proxyPort,
                string poolKeyOverride,
                bool establishTunnel,
                string targetHost,
                int targetPort,
                ProxySettings proxy) =>
                new Http11RetryRoute(
                    true,
                    targetHost,
                    targetPort,
                    secure: false,
                    proxyHost,
                    proxyPort,
                    poolKeyOverride,
                    establishTunnel,
                    proxy);
        }

        /// <summary>
        /// The one HTTP/1.1 dispatch with the stale-connection retry, for direct and proxied requests
        /// (#830). The first attempt on <paramref name="lease"/> is armed with the first-byte watchdog
        /// when that connection is reused (<see cref="Http11StaleRetryPolicy.GetFirstByteTimeout"/>). When a
        /// reused connection fails or stays silent before any response byte and the request may be
        /// replayed (RFC 9112 section 9.3.1, RFC 9110 section 9.2.2), it is sent once more on a new
        /// connection from <paramref name="route"/>; that retry is not armed (#821) and is not retried
        /// again. Owns <paramref name="lease"/> and the retry lease: each is disposed, pooled or handed
        /// to the response body exactly once. Returns <c>true</c> once the response reached
        /// <paramref name="handler"/>; <c>false</c> only for a Basic 407 consumed under
        /// <paramref name="interceptBasicProxyChallenge"/>.
        /// </summary>
        private async Task<bool> DispatchHttp11WithStaleRetryAsync(
            Http11RetryRoute route,
            ConnectionLease lease,
            UHttpRequest dispatchRequest,
            UHttpRequest originalRequest,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken,
            bool interceptBasicProxyChallenge = false)
        {
            try
            {
                var writeState = new Http11RequestWriteState();
                try
                {
                    var result = await DispatchOnLeaseAsync(
                            lease,
                            dispatchRequest,
                            handler,
                            context,
                            writeState,
                            ct,
                            interceptBasicProxyChallenge,
                            _staleRetryPolicy.GetFirstByteTimeout(lease.Connection.IsReused, originalRequest))
                        .ConfigureAwait(false);
                    var completedLease = lease;
                    lease = null;
                    return CompleteLeaseDispatch(completedLease, result);
                }
                catch (Exception ex) when (
                    lease != null &&
                    _staleRetryPolicy.ShouldRetryOnNewConnection(
                        ex,
                        lease.Connection.IsReused,
                        originalRequest,
                        writeState))
                {
                    lease.Dispose();
                    lease = null;

                    context.RecordEvent("TransportRetryStale");
                    context.RecordEvent(route.ViaProxyConnection ? "TransportProxyConnecting" : "TransportConnecting");

                    ConnectionLease freshLease = null;
                    try
                    {
                        // A newly connected socket, not the next idle one: a NAT drop kills every
                        // idle connection to the host or proxy at once (#47, #831).
                        freshLease = route.ViaProxyConnection
                            ? await AcquirePreparedProxyLeaseAsync(route, skipIdle: true, context, ct)
                                .ConfigureAwait(false)
                            : await _pool.GetNewConnectionAsync(route.Host, route.Port, route.Secure, ct)
                                .ConfigureAwait(false);

                        if (!route.ViaProxyConnection && freshLease.Connection.NegotiatedAlpnProtocol == "h2")
                        {
                            context.RecordEvent("TransportH2Init");
                            freshLease.DetachConnection(); // permit held until publish (#736)
                            Http2Connection h2Conn;
                            try
                            {
                                h2Conn = await _h2Manager.GetOrCreateAsync(
                                    route.Host, route.Port, freshLease.Connection.Stream, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                freshLease.Dispose();
                            }

                            freshLease = null;
                            await DispatchOnH2ConnectionAsync(h2Conn, dispatchRequest, handler, context, ct, callerToken)
                                .ConfigureAwait(false);
                            return true;
                        }

                        if (route.ViaProxyConnection && route.EstablishTunnel && IsHttp2Tunnel(freshLease))
                        {
                            context.RecordEvent("TransportProxyH2Init");
                            freshLease.TransferOwnership();
                            var h2Conn = await _h2Manager.GetOrCreateAsync(
                                    route.Host,
                                    route.Port,
                                    route.ProxyHost,
                                    route.ProxyPort,
                                    freshLease.Connection.Stream,
                                    ct)
                                .ConfigureAwait(false);
                            freshLease = null;

                            await DispatchOnH2ConnectionAsync(h2Conn, dispatchRequest, handler, context, ct, callerToken)
                                .ConfigureAwait(false);
                            return true;
                        }

                        var retryWriteState = new Http11RequestWriteState();
                        try
                        {
                            var retryResult = await DispatchOnLeaseAsync(
                                    freshLease,
                                    dispatchRequest,
                                    handler,
                                    context,
                                    retryWriteState,
                                    ct,
                                    interceptBasicProxyChallenge)
                                .ConfigureAwait(false);
                            var completedLease = freshLease;
                            freshLease = null;
                            return CompleteLeaseDispatch(completedLease, retryResult);
                        }
                        catch (Exception retryEx) when (
                            Http11StaleRetryPolicy.ShouldSurfaceCommittedNonReplayableBodyFailure(
                                originalRequest,
                                retryWriteState,
                                ct,
                                retryEx))
                        {
                            throw Http11StaleRetryPolicy.CreateCommittedNonReplayableBodyFailure(retryEx);
                        }
                    }
                    finally
                    {
                        freshLease?.Dispose();
                    }
                }
                catch (Exception ex) when (
                    Http11StaleRetryPolicy.ShouldSurfaceCommittedNonReplayableBodyFailure(
                        originalRequest,
                        writeState,
                        ct,
                        ex))
                {
                    throw Http11StaleRetryPolicy.CreateCommittedNonReplayableBodyFailure(ex);
                }
            }
            finally
            {
                lease?.Dispose();
            }
        }

        private Task<ConnectionLease> AcquirePreparedProxyLeaseAsync(
            Http11RetryRoute route,
            bool skipIdle,
            RequestContext context,
            CancellationToken ct)
        {
            return AcquirePreparedProxyLeaseAsync(
                route.ProxyHost,
                route.ProxyPort,
                route.PoolKeyOverride,
                route.EstablishTunnel,
                route.Host,
                route.Port,
                route.Proxy,
                context,
                ct,
                skipIdle);
        }

        /// <summary>
        /// A proxy connection ready for an HTTP/1.1 request: the forward-proxy connection, or a
        /// connection with an established CONNECT tunnel to the target. <paramref name="skipIdle"/>
        /// (the stale retry, #831) opens new proxy connections only, for the first connection and for
        /// the authenticated reconnect after a Basic 407 alike.
        /// </summary>
        private async Task<ConnectionLease> AcquirePreparedProxyLeaseAsync(
            string proxyHost,
            int proxyPort,
            string poolKeyOverride,
            bool establishTunnel,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            RequestContext context,
            CancellationToken ct,
            bool skipIdle = false)
        {
            ConnectionLease lease = null;
            try
            {
                // A CONNECT answered with a Basic 407 that cannot be reused (#229) is retried once,
                // with credentials, on a fresh proxy connection.
                var includeAuth = false;
                while (true)
                {
                    lease = skipIdle
                        ? await _pool.GetNewConnectionAsync(
                                proxyHost,
                                proxyPort,
                                secure: false,
                                poolKeyOverride,
                                ct)
                            .ConfigureAwait(false)
                        : await _pool.GetConnectionAsync(
                                proxyHost,
                                proxyPort,
                                secure: false,
                                poolKeyOverride,
                                ct)
                            .ConfigureAwait(false);

                    if (!establishTunnel)
                        return lease;

                    // Idle validation for TLS-wrapped tunnels is best-effort because the pool can
                    // only observe the outer proxy TCP socket. The stale-retry path remains the
                    // correctness backstop if the origin-side tunnel state has already gone bad.
                    if (lease.Connection.IsSecure)
                    {
                        if (string.Equals(
                                lease.Connection.PoolKey,
                                poolKeyOverride,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return lease;
                        }

                        throw new UHttpException(new UHttpError(
                            UHttpErrorType.NetworkError,
                            "Reused proxy tunnel connection was bound to an unexpected target."));
                    }

                    context.RecordEvent("TransportProxyConnect");
                    TlsResult tlsResult;
                    using (RegisterDisposeOnCancel(lease.Connection, ct))
                    {
                        try
                        {
                            tlsResult = await EstablishConnectTunnelAsync(
                                    lease.Connection.Stream,
                                    targetHost,
                                    targetPort,
                                    proxy,
                                    includeAuth,
                                    ct)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (IsFailureFromCancellation(ex, ct))
                        {
                            throw new OperationCanceledException("Proxy CONNECT tunnel setup was cancelled.", ex, ct);
                        }
                    }

                    if (tlsResult == null)
                    {
                        // The proxy closes, or the 407 body cannot be delimited: drop this
                        // connection (releasing its pool permit) and authenticate on a new one.
                        lease.Dispose();
                        lease = null;
                        ct.ThrowIfCancellationRequested();
                        includeAuth = true;
                        context.RecordEvent("TransportProxyConnectAuthReconnect");
                        continue;
                    }

                    context.RecordEvent("TransportProxyConnectTunnelEstablished");
                    if (ct.IsCancellationRequested)
                    {
                        // The token fired after the handshake; the proxy socket may already be disposed.
                        try { tlsResult.SecureStream?.Dispose(); } catch { /* best effort */ }
                        ct.ThrowIfCancellationRequested();
                    }
                    RebindConnectTunnelLease(lease, targetHost, targetPort, poolKeyOverride, tlsResult);
                    return lease;
                }
            }
            catch
            {
                lease?.Dispose();
                throw;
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

        /// <summary>
        /// Clones <paramref name="request"/> for absolute-form forwarding. A caller-supplied
        /// Proxy-Authorization never goes out; with <paramref name="includeCredentials"/> the clone
        /// carries Basic credentials from <paramref name="proxy"/> (the answer to a Basic 407, #236)
        /// when they are configured and <see cref="ProxySettings.AllowPlaintextProxyAuth"/> is set.
        /// The user's request is never modified.
        /// </summary>
        private static UHttpRequest PrepareHttpProxyForwardRequest(
            UHttpRequest request,
            ProxySettings proxy,
            bool includeCredentials)
        {
            var metadata = CloneMetadataWith(request.Metadata, RequestMetadataKeys.ProxyAbsoluteForm, true);
            var headers = request.Headers.Clone();
            headers.Remove("Proxy-Authorization");
            if (includeCredentials && proxy != null && proxy.AllowPlaintextProxyAuth)
            {
                var proxyAuthValue = BuildProxyAuthorizationHeaderValue(proxy);
                if (!string.IsNullOrEmpty(proxyAuthValue))
                    headers.Set("Proxy-Authorization", proxyAuthValue);
            }

            return request
                .CopyWithSharedContent()
                .WithHeaders(headers)
                .WithMetadata(metadata);
        }

        private static UHttpRequest PrepareHttpsProxyTunnelRequest(UHttpRequest request)
        {
            var metadata = CloneMetadataWith(request.Metadata, RequestMetadataKeys.ProxyAbsoluteForm, false);
            var headers = request.Headers.Clone();
            headers.Remove("Proxy-Authorization");

            return request
                .CopyWithSharedContent()
                .WithHeaders(headers)
                .WithMetadata(metadata);
        }

        private static string BuildConnectTunnelPoolKey(
            string proxyHost,
            int proxyPort,
            string targetHost,
            int targetPort)
        {
            return "tunnel|" +
                TcpConnectionPool.BuildConnectionKey(proxyHost, proxyPort, false) +
                "|" +
                TcpConnectionPool.BuildConnectionKey(targetHost, targetPort, true);
        }

        private static void RebindConnectTunnelLease(
            ConnectionLease lease,
            string targetHost,
            int targetPort,
            string tunnelPoolKey,
            TlsResult tlsResult)
        {
            if (lease == null)
                throw new ArgumentNullException(nameof(lease));
            if (string.IsNullOrEmpty(targetHost))
                throw new ArgumentNullException(nameof(targetHost));
            if (tlsResult == null)
                throw new ArgumentNullException(nameof(tlsResult));

            // Preserve IsReused through the rebind. It tracks whether the underlying proxy TCP
            // socket came from the pool, not whether the CONNECT tunnel/TLS session is fresh.
            lease.Connection.UpdateTransportBinding(
                tlsResult.SecureStream,
                targetHost,
                targetPort,
                isSecure: true,
                tunnelPoolKey,
                tlsResult.TlsVersion,
                tlsResult.ProviderName,
                tlsResult.NegotiatedAlpn);
        }

        /// <summary>
        /// The ALPN list offered by the TLS handshake inside a CONNECT tunnel: one of the shared
        /// <see cref="AlpnProtocols"/> arrays, never a per-handshake allocation (#175).
        /// </summary>
        internal string[] ConnectTunnelAlpnProtocols =>
            _http2ThroughConnectTunnels ? AlpnProtocols.H2AndHttp11 : AlpnProtocols.Http11Only;

        /// <summary>
        /// True when a tunnel lease negotiated <c>h2</c> and HTTP/2 through tunnels is enabled. With
        /// the option off, h2 is never offered, so a provider reporting it anyway is not trusted
        /// with an HTTP/2 connection: the lease stays on HTTP/1.1 (#103).
        /// </summary>
        private bool IsHttp2Tunnel(ConnectionLease lease) =>
            _http2ThroughConnectTunnels && lease.Connection.NegotiatedAlpnProtocol == "h2";

        /// <summary>
        /// Sends CONNECT on <paramref name="proxyStream"/> and wraps the tunnel in TLS. A Basic 407
        /// is answered once with credentials on the same stream when the reply is safely framed
        /// (<see cref="ConnectReply.CanRetryOnSameConnection"/>); otherwise the method returns
        /// <c>null</c> and the caller retries with <paramref name="includeAuth"/> on a fresh
        /// connection (#229).
        /// </summary>
        private async Task<TlsResult> EstablishConnectTunnelAsync(
            Stream proxyStream,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            bool includeAuth,
            CancellationToken ct)
        {
            var authority = BuildAuthority(targetHost, targetPort);
            var attemptedAuth = includeAuth;

            while (true)
            {
                var connectRequest = BuildConnectRequest(authority, proxy, attemptedAuth);
                var buffer = Encoding.ASCII.GetBytes(connectRequest);
                await proxyStream.WriteAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                await proxyStream.FlushAsync(ct).ConfigureAwait(false);

                // The reader stops at the end of the header block, so the tunnel's first bytes
                // stay on the stream for the TLS handshake.
                var response = await ConnectReplyReader.ReadAsync(proxyStream, ct).ConfigureAwait(false);

                // RFC 9110 section 9.3.6: any 2xx switches to tunnel mode right after the header
                // block; Content-Length / Transfer-Encoding in a 2xx reply are ignored (#44).
                if (response.IsTunnelEstablished)
                {
                    var tlsProvider = TlsProviderSelector.ResolveProvider(_tlsBackend);
                    // HTTP/2 is offered inside the tunnel only when enabled (#103); RFC 9113
                    // section 3.2 selects h2 over TLS only through ALPN.
                    var tlsResult = await tlsProvider.WrapAsync(
                        proxyStream,
                        targetHost,
                        ConnectTunnelAlpnProtocols,
                        ct).ConfigureAwait(false);

                    MarkSslStreamViableIfAuto(_tlsBackend, tlsProvider);
                    return tlsResult;
                }

                // RFC 9110 section 11.7.1 / RFC 7617: Basic credentials answer only a Basic
                // challenge (#85). The proxy leg itself already passed the cleartext policy.
                var offersBasic = response.StatusCode == 407 &&
                    AuthChallengeParser.OffersScheme(response.Headers.GetValues("Proxy-Authenticate"), "Basic");

                if (response.StatusCode == 407 &&
                    !attemptedAuth &&
                    offersBasic &&
                    proxy?.Credentials != null &&
                    proxy.AllowPlaintextProxyAuth)
                {
                    // RFC 9112 sections 6.3 and 9.6: a 407 that closes the connection, has no
                    // framing, or carries both Transfer-Encoding and Content-Length cannot be
                    // followed by another CONNECT on this connection.
                    if (!response.CanRetryOnSameConnection)
                        return null;

                    // Consume the 407 body so the retried CONNECT reads its own reply.
                    await ConnectReplyReader.DrainBodyAsync(proxyStream, response, ct).ConfigureAwait(false);
                    attemptedAuth = true;
                    continue;
                }

                if (response.StatusCode == 407)
                {
                    // Distinguish the two failure modes so operators can diagnose correctly:
                    //   - Credentials supplied but AllowPlaintextProxyAuth is disabled → retry was
                    //     never attempted; tell the caller how to enable it.
                    //   - Credentials were submitted (attemptedAuth = true) but rejected by the proxy.
                    //   - No credentials were configured at all.
                    //   - The proxy does not offer the Basic scheme, so credentials were not sent.
                    string reason;
                    if (proxy?.Credentials != null && !attemptedAuth && !offersBasic)
                        reason = "the proxy does not offer the Basic scheme, so credentials were not sent";
                    else if (proxy?.Credentials != null && !proxy.AllowPlaintextProxyAuth)
                        reason = "credentials were supplied but AllowPlaintextProxyAuth is disabled";
                    else
                        reason = "credentials were not provided or were rejected";

                    throw new UHttpException(new UHttpError(
                        UHttpErrorType.InvalidRequest,
                        $"Proxy authentication required (407); {reason}."));
                }

                throw new UHttpException(new UHttpError(
                    UHttpErrorType.NetworkError,
                    $"CONNECT tunnel failed with status {response.StatusCode}."));
            }
        }

        private static void MarkSslStreamViableIfAuto(TlsBackend tlsBackend, ITlsProvider tlsProvider)
        {
            // Identity by property, never by ProviderName (#933).
            if (tlsBackend == TlsBackend.Auto && TlsProviderSelector.IsSslStreamProvider(tlsProvider))
                TlsProviderSelector.MarkSslStreamViable();
        }

        private static string BuildConnectRequest(
            string authority,
            ProxySettings proxy,
            bool includeAuth)
        {
            var sb = new StringBuilder(256);
            sb.Append("CONNECT ");
            sb.Append(authority);
            sb.Append(" HTTP/1.1\r\n");
            sb.Append("Host: ");
            sb.Append(authority);
            sb.Append("\r\n");
            sb.Append("Connection: keep-alive\r\n");

            if (includeAuth)
            {
                var auth = BuildProxyAuthorizationHeaderValue(proxy);
                if (!string.IsNullOrEmpty(auth))
                {
                    sb.Append("Proxy-Authorization: ");
                    sb.Append(auth);
                    sb.Append("\r\n");
                }
            }

            sb.Append("\r\n");
            return sb.ToString();
        }

        // RFC 9110 Section 9.3.6 authority-form: the same ASCII host as Host / :authority (#46).
        private static string BuildAuthority(string host, int port)
        {
            return HttpAuthority.FormatHost(host) + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string BuildProxyAuthorizationHeaderValue(ProxySettings proxy)
        {
            if (proxy?.Credentials == null)
                return null;

            var user = proxy.Credentials.UserName ?? string.Empty;
            var pass = proxy.Credentials.Password ?? string.Empty;
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
            return "Basic " + token;
        }

        private static IReadOnlyDictionary<string, object> CloneMetadataWith(
            IReadOnlyDictionary<string, object> source,
            string key,
            object value)
        {
            var clone = source != null
                ? new Dictionary<string, object>(source)
                : new Dictionary<string, object>();

            clone[key] = value;
            return clone;
        }

        /// <summary>
        /// Execute a single send attempt on the given lease. Returns the parsed response.
        /// Caller is responsible for lease disposal.
        /// </summary>
        private static async Task<bool> EmitParsedResponseAsync(
            ParsedResponse parsed,
            IHttpHandler handler,
            RequestContext context)
        {
            if (parsed == null)
                throw new ArgumentNullException(nameof(parsed));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            var keepAlive = parsed.KeepAlive;
            var statusCode = (int)parsed.StatusCode;
            var headers = parsed.Headers;

            var safeHandler = HandlerCallbackSafetyWrapper.Wrap(handler, context);
            BufferedResponseBodySource bodySource;
            if (parsed.SegmentedBody != null)
            {
                var trailers = parsed.Trailers ?? HttpHeaders.Empty;
                var copied = parsed.SegmentedBody.AsSequence().ToArray();
                parsed.ReleaseBodyBuffers();
                ParsedResponsePool.Return(parsed);
                bodySource = new BufferedResponseBodySource(copied, trailers);
            }
            else
            {
                bodySource = new BufferedResponseBodySource(
                    parsed.Body,
                    parsed.Trailers ?? HttpHeaders.Empty,
                    () =>
                    {
                        parsed.ReleaseBodyBuffers();
                        ParsedResponsePool.Return(parsed);
                    });
            }

            await safeHandler.OnResponseStartAsync(
                    statusCode,
                    headers,
                    bodySource,
                    context)
                .ConfigureAwait(false);
            return keepAlive;
        }

        /// <summary>
        /// Raised by <see cref="DispatchOnLeaseAsync"/> for a 417 that <see cref="DispatchCoreAsync"/>
        /// repeats without <c>Expect</c> (#214). A <see cref="UHttpException"/> that is not a network
        /// error, so <see cref="MapDispatchAttemptFailure"/> passes it through unchanged and it still
        /// fits the error model if it ever escaped.
        /// </summary>
        private sealed class ExpectationFailedRetrySignal : UHttpException
        {
            internal ExpectationFailedRetrySignal()
                : base(new UHttpError(
                    UHttpErrorType.Unknown,
                    "The server rejected Expect: 100-continue (417); the request is repeated without it."))
            {
            }
        }

        /// <summary>
        /// RFC 9110 Section 10.1.1: a 417 to a request with a 100-continue expectation SHOULD be
        /// repeated without it. Only when the 417 arrived before any body byte was sent (an early
        /// final response; after a 100 or the wait timeout the body went out and the 417 is the
        /// server's answer to the whole request), 100-continue was the only expectation, and the
        /// body can be sent again. The repeat carries no <c>Expect</c>, so a second 417 is returned.
        /// </summary>
        internal static bool ShouldRetryWithoutExpectation(
            ParsedResponseHead head,
            UHttpRequest request,
            Http11RequestWriteState requestWriteState)
        {
            return head != null &&
                (int)head.StatusCode == 417 &&
                requestWriteState != null &&
                !requestWriteState.HasCommittedBodyBytes &&
                ExpectContinueHelper.ShouldAwaitExpectContinue(request) &&
                ExpectContinueHelper.HasOnlyExpectContinueExpectation(request.Headers) &&
                request.Content.Replayability != RequestBodyReplayability.NonReplayable;
        }

        /// <summary>How <see cref="DispatchOnLeaseAsync"/> left its lease.</summary>
        private enum LeaseDispatchResult
        {
            /// <summary>The response reached the handler; its body source owns the lease.</summary>
            ResponseDelivered,

            /// <summary>A Basic 407 was consumed and its body drained; the lease can be pooled.</summary>
            ProxyChallengeDrained,

            /// <summary>A Basic 407 was consumed but the connection cannot carry another request.</summary>
            ProxyChallengeConnectionUnusable
        }

        /// <summary>
        /// Largest 407 body drained so the forward-proxy retry can reuse the connection (#236);
        /// a larger, chunked or close-delimited body closes the connection instead.
        /// </summary>
        private const int MaxProxyChallengeDrainBytes = 64 * 1024;

        /// <summary>
        /// Settles the lease after <see cref="DispatchOnLeaseAsync"/> returned. Returns <c>true</c>
        /// when the response was delivered (the body source owns the lease); otherwise pools or
        /// destroys the lease and returns <c>false</c>.
        /// </summary>
        private static bool CompleteLeaseDispatch(ConnectionLease lease, LeaseDispatchResult result)
        {
            switch (result)
            {
                case LeaseDispatchResult.ResponseDelivered:
                    return true;
                case LeaseDispatchResult.ProxyChallengeDrained:
                    lease.ReturnToPool();
                    return false;
                default:
                    lease.Dispose();
                    return false;
            }
        }

        private static bool IsBasicProxyChallenge(ParsedResponseHead head)
        {
            return (int)head.StatusCode == 407 &&
                AuthChallengeParser.OffersScheme(head.Headers.GetValues("Proxy-Authenticate"), "Basic");
        }

        /// <summary>
        /// Consumes a forward-proxy 407 body so the connection can carry the authenticated retry.
        /// Returns <c>false</c> when the connection must be closed instead: not keep-alive, a body
        /// that is chunked, runs to close or exceeds <see cref="MaxProxyChallengeDrainBytes"/>, or
        /// a read failure (cancellation included; the caller checks the token), or bytes left in the
        /// reader after the body (RFC 9112 Section 9.3, #643). A pending read
        /// ends as soon as <paramref name="ct"/> fires even when the platform never ends it (#345):
        /// the reader races it into reader-owned memory, so <c>buffer</c> is never a read target
        /// that outlives this call.
        /// </summary>
        internal static async Task<bool> TryDrainProxyChallengeBodyAsync(ParsedResponseHead head, CancellationToken ct)
        {
            if (!head.KeepAlive)
                return false;
            if (head.BodyKind == Http11ResponseBodyKind.Empty)
                return !head.Reader.HasBufferedData;
            if (head.BodyKind != Http11ResponseBodyKind.ContentLength)
                return false;

            var remaining = head.ContentLength.GetValueOrDefault();
            if (remaining == 0)
                return !head.Reader.HasBufferedData;
            if (remaining < 0 || remaining > MaxProxyChallengeDrainBytes)
                return false;

            var buffer = ByteArrayPool.Rent((int)Math.Min(remaining, 16 * 1024));
            try
            {
                while (remaining > 0)
                {
                    var read = await head.Reader
                        .ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                        .ConfigureAwait(false);
                    if (read <= 0)
                        return false;
                    remaining -= read;
                }

                // Bytes past the 407 body: the connection state is unknown, so it is not reused.
                return !head.Reader.HasBufferedData;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }
        }

        private async Task<LeaseDispatchResult> DispatchOnLeaseAsync(
            ConnectionLease lease,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct,
            bool interceptBasicProxyChallenge = false,
            TimeSpan firstByteTimeout = default)
        {
            ParsedResponseHead parsedHead;
            using (RegisterDisposeOnCancel(lease.Connection, ct))
            {
                try
                {
                    parsedHead = await SendOnLeaseAsync(lease, request, context, requestWriteState, ct, firstByteTimeout)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFailureFromCancellation(ex, ct))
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

            if (ShouldRetryWithoutExpectation(head, request, requestWriteState))
            {
                // RFC 9110 Section 10.1.1 (#214): the 417 never reaches the handler. The head and its
                // unread body go with this lease, which the caller destroys (KeepAlive is false, the
                // body was never sent); DispatchCoreAsync repeats the request without Expect.
                context.RecordEvent("TransportExpectationFailedRetry");
                throw new ExpectationFailedRetrySignal();
            }

            if (interceptBasicProxyChallenge && IsBasicProxyChallenge(head))
            {
                // The 407 never reaches the handler: the caller retries once with Basic (#236).
                // The drain stays under dispose-on-cancel like the head read (#162).
                bool drained;
                using (RegisterDisposeOnCancel(lease.Connection, ct))
                {
                    drained = await TryDrainProxyChallengeBodyAsync(head, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                context.RecordEvent("TransportProxyAuthChallenge");
                return drained
                    ? LeaseDispatchResult.ProxyChallengeDrained
                    : LeaseDispatchResult.ProxyChallengeConnectionUnusable;
            }

            var transportBodyReadToken = context.GetState(
                TransportBehaviorFlags.StreamingResponseRequested,
                false)
                ? CancellationToken.None
                : ct;

            await EmitParsedResponseHeadAsync(
                    head,
                    lease,
                    handler,
                    context,
                    transportBodyReadToken,
                    request.Timeout,
                    _streamingOptions,
                    _lifetimeCts.Token)
                .ConfigureAwait(false);

            context.RecordEvent("TransportComplete");
            return LeaseDispatchResult.ResponseDelivered;
        }

        private static async Task<bool> DispatchOnStreamAsync(
            Stream stream,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct,
            StreamingOptions streamingOptions)
        {
            var parsed = await SendOnStreamAsync(stream, request, context, requestWriteState, ct, streamingOptions)
                .ConfigureAwait(false);
            return await EmitParsedResponseAsync(parsed, handler, context).ConfigureAwait(false);
        }

        private static async Task EmitParsedResponseHeadAsync(
            ParsedResponseHead head,
            ConnectionLease lease,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken transportBodyReadToken,
            TimeSpan requestTimeout,
            StreamingOptions streamingOptions,
            CancellationToken transportLifetimeToken)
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
                    transportLifetimeToken);

                await safeHandler.OnResponseStartAsync(
                        (int)head.StatusCode,
                        head.Headers,
                        bodySource,
                        context)
                    .ConfigureAwait(false);
            }
            catch
            {
                bodySource?.Abort();
                throw;
            }
        }

        /// <summary>
        /// One HTTP/1.1 exchange on <paramref name="lease"/> (<see cref="Http11Exchange"/>): a per-response
        /// reader over the connection, the transport's streaming options, the first-byte watchdog of a
        /// reused connection, and <see cref="AbortLeaseConnection"/> to end a read the exchange abandons.
        /// </summary>
        private Task<ParsedResponseHead> SendOnLeaseAsync(
            ConnectionLease lease,
            UHttpRequest request,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct,
            TimeSpan firstByteTimeout = default)
        {
            var stream = lease.Connection.Stream;
            return Http11Exchange.SendAsync(
                stream,
                new Http11ResponseParser.BufferedStreamReader(stream),
                request,
                new Http11ExchangeOptions(_streamingOptions, firstByteTimeout, AbortLeaseConnection, lease),
                context,
                requestWriteState,
                ct);
        }

        /// <summary>
        /// Ends a read the exchange gave up on (the first-byte watchdog, a cancelled expect-continue
        /// wait): shuts the socket down, as <see cref="RegisterDisposeOnCancel"/> does, because Mono and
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
            var values = request.Headers.GetValues("Connection");
            for (int i = 0; i < values.Count; i++)
            {
                if (ExpectContinueHelper.HeaderValueContainsToken(values[i], "close"))
                    return true;
            }

            return false;
        }

        private static async Task<ParsedResponse> SendOnStreamAsync(
            Stream stream,
            UHttpRequest request,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct,
            StreamingOptions streamingOptions)
        {
            context.RecordEvent("TransportSending");
            try
            {
                await Http11RequestSerializer.SerializeAsync(
                        request,
                        stream,
                        ct,
                        requestWriteState,
                        streamingOptions)
                    .ConfigureAwait(false);
            }
            finally
            {
                Http11Exchange.RecordRequestBodyBytesSent(context, requestWriteState);
            }

            context.RecordEvent("TransportReceiving");
            var parsed = await Http11ResponseParser.ParseAsync(stream, request.Method, ct)
                .ConfigureAwait(false);

            context.RecordEvent("TransportComplete");
            return parsed;
        }

        internal bool HasHttp2Connection(string host, int port)
        {
            return _h2Manager != null && _h2Manager.HasConnection(host, port);
        }

        internal bool HasHttp2Connection(
            string originHost,
            int originPort,
            string proxyHost,
            int proxyPort)
        {
            return _h2Manager != null &&
                _h2Manager.HasConnection(originHost, originPort, proxyHost, proxyPort);
        }

        /// <summary>
        /// Cancels every request in flight (they fail with <see cref="UHttpErrorType.NetworkError"/>), then
        /// closes the HTTP/2 connections and disposes the connection pool, which closes the connections
        /// of outstanding HTTP/1.1 exchanges, streamed response bodies included. Idempotent.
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
            _pool?.Dispose();
        }
    }
}
