using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport.Proxy
{
    /// <summary>
    /// The connection side of an HTTP proxy hop (#826): the forward-proxy connection, the CONNECT
    /// tunnel with its TLS session and pool key, the Basic proxy authentication of both (RFC 9110
    /// sections 9.3.6 and 11.7, RFC 7617); how each mode writes the request is a <see cref="ProxyHop"/>. Routing (HTTP/2
    /// hand-off, HTTP/1.1 dispatch with the stale retry) is in <see cref="ProxyDispatcher"/>, the error mapping in
    /// <see cref="DispatchFailureMapper"/>. <c>Proxy-Authorization</c> is built here only, from
    /// <see cref="ProxySettings.Credentials"/>, and goes on the proxy hop only: never inside a tunnel
    /// (CLAUDE.md section 3).
    /// </summary>
    internal sealed class ProxyConnector
    {
        /// <summary>
        /// Largest 407 body drained so the retry can reuse the connection: the one proxy challenge
        /// drain cap, for the forward-proxy 407 (#236) and the CONNECT 407 of both stacks
        /// (<see cref="ConnectReplyReader.MaxDrainBytes"/>, #622). A larger, chunked or
        /// close-delimited body is not drained; the retry goes on a new connection instead.
        /// </summary>
        internal const int MaxProxyChallengeDrainBytes = 64 * 1024;

        /// <summary>
        /// Most forward-proxy Basic records kept (#829). A key comes from configuration (proxy endpoint
        /// and credential), never from a peer; a full set is cleared, which only costs one challenge.
        /// </summary>
        internal const int MaxForwardBasicAuthRecords = 32;

        // Also the TLS backend's owner: tunnel handshakes resolve their provider through it (#918).
        private readonly TcpConnectionPool _pool;
        private readonly bool _http2ThroughConnectTunnels;

        // #829: forward-proxy protection spaces (proxy endpoint x credential, BuildForwardProxyAuthKey)
        // whose Basic challenge was answered successfully. Shared by every concurrent request of this
        // transport; owned by _forwardBasicAuthLock.
        private readonly object _forwardBasicAuthLock = new object();
        private readonly HashSet<string> _forwardBasicAuth = new HashSet<string>(StringComparer.Ordinal);

        // #834: the tunnel pool keys by proxy and origin, so a request on a warm tunnel builds none.
        private readonly EndpointPairKeyCache _tunnelPoolKeys = new EndpointPairKeyCache(BuildConnectTunnelPoolKey);

        // #823: the same for forwarded requests: the pool key of a proxy (the second endpoint is unused) and the
        // permit key of a proxy and an origin.
        private readonly EndpointPairKeyCache _forwardPoolKeys = new EndpointPairKeyCache(
            static (proxyHost, proxyPort, _, _) => BuildForwardProxyPoolKey(proxyHost, proxyPort));
        private readonly EndpointPairKeyCache _forwardPermitKeys = new EndpointPairKeyCache(BuildForwardProxyPermitKey);

        // #834: the last credentialed proxy's key host. Immutable once published; written and read with
        // Volatile, so concurrent requests at worst build it twice.
        private CredentialedKeyHost _lastKeyHost;

        /// <summary>
        /// A connector over <paramref name="pool"/>, whose backend (and test resolver) also selects the
        /// TLS provider inside every CONNECT tunnel, so a tunnel never uses another backend than a direct
        /// connection of the same transport (#918).
        /// </summary>
        internal ProxyConnector(TcpConnectionPool pool, bool http2ThroughConnectTunnels)
        {
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
            _http2ThroughConnectTunnels = http2ThroughConnectTunnels;
        }

        /// <summary>True when the TLS session inside a CONNECT tunnel may negotiate HTTP/2 (#103).</summary>
        internal bool Http2ThroughConnectTunnels => _http2ThroughConnectTunnels;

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
        internal bool IsHttp2Tunnel(ConnectionLease lease) =>
            _http2ThroughConnectTunnels && lease.Connection.NegotiatedAlpnProtocol == AlpnProtocols.H2;

        /// <summary>
        /// The pool key of a CONNECT tunnel: the proxy connection and the tunneled origin, so a tunnel
        /// is reused only for the target it was established to. <paramref name="proxyKeyHost"/> is
        /// <see cref="BuildTunnelProxyKeyHost"/>, so a tunnel is reused only with the proxy credentials
        /// it was authenticated with (#835): <c>tunnel|[cred@]proxyHost:proxyPort:|targetHost:targetPort:s</c>.
        /// </summary>
        internal static string BuildConnectTunnelPoolKey(
            string proxyKeyHost,
            int proxyPort,
            string targetHost,
            int targetPort)
        {
            return "tunnel|" +
                TcpConnectionPool.BuildConnectionKey(proxyKeyHost, proxyPort, false) +
                "|" +
                TcpConnectionPool.BuildConnectionKey(targetHost, targetPort, true);
        }

        /// <summary><see cref="BuildConnectTunnelPoolKey"/>, built once per proxy and origin (#834).</summary>
        internal string GetConnectTunnelPoolKey(string proxyKeyHost, int proxyPort, string targetHost, int targetPort) =>
            _tunnelPoolKeys.Get(proxyKeyHost, proxyPort, targetHost, targetPort);

        /// <summary>
        /// The pool key of forwarded <c>http://</c> requests through a proxy (#1504):
        /// <c>forward|proxyHost:proxyPort:</c>. Every origin behind the proxy shares these idle connections
        /// (a forward-proxy connection is not bound to an origin), and they stay apart from direct
        /// connections to the proxy host.
        /// </summary>
        internal static string BuildForwardProxyPoolKey(string proxyHost, int proxyPort)
        {
            return "forward|" + TcpConnectionPool.BuildConnectionKey(proxyHost, proxyPort, false);
        }

        /// <summary><see cref="BuildForwardProxyPoolKey"/>, built once per proxy (#823).</summary>
        internal string GetForwardProxyPoolKey(string proxyHost, int proxyPort) =>
            _forwardPoolKeys.Get(proxyHost, proxyPort, null, 0);

        /// <summary>
        /// The per-host permit key of a forwarded <c>http://</c> request (#1504):
        /// <c>forward|proxyHost:proxyPort:|targetHost:targetPort:</c>, so each origin behind the proxy has its
        /// own <c>maxConnectionsPerHost</c>, as a CONNECT tunnel to it has.
        /// </summary>
        internal static string BuildForwardProxyPermitKey(
            string proxyHost,
            int proxyPort,
            string targetHost,
            int targetPort)
        {
            return BuildForwardProxyPoolKey(proxyHost, proxyPort) +
                "|" +
                TcpConnectionPool.BuildConnectionKey(targetHost, targetPort, false);
        }

        /// <summary>
        /// The key of a forward-proxy Basic record (#829):
        /// <c>forward-auth|[cred@]proxyHost:proxyPort:</c>, with the credential discriminator of
        /// <see cref="BuildTunnelProxyKeyHost"/> in <paramref name="proxyKeyHost"/>, so a record never lets
        /// other credentials (or none) go out preemptively. Never contains the user name or the password.
        /// </summary>
        internal static string BuildForwardProxyAuthKey(string proxyKeyHost, int proxyPort)
        {
            return "forward-auth|" + TcpConnectionPool.BuildConnectionKey(proxyKeyHost, proxyPort, false);
        }

        /// <summary>
        /// True when a Basic challenge of the proxy behind <paramref name="key"/>
        /// (<see cref="BuildForwardProxyAuthKey"/>) was answered successfully with its credential, so
        /// forwarded requests send <c>Proxy-Authorization</c> preemptively (RFC 7617 section 2.2, #829).
        /// </summary>
        internal bool HasForwardBasicAuth(string key)
        {
            lock (_forwardBasicAuthLock)
                return _forwardBasicAuth.Contains(key);
        }

        /// <summary>Records that the Basic credential behind <paramref name="key"/> was accepted (#829).</summary>
        internal void RememberForwardBasicAuth(string key)
        {
            lock (_forwardBasicAuthLock)
            {
                if (!_forwardBasicAuth.Contains(key) && _forwardBasicAuth.Count >= MaxForwardBasicAuthRecords)
                    _forwardBasicAuth.Clear();
                _forwardBasicAuth.Add(key);
            }
        }

        /// <summary>Drops the record behind <paramref name="key"/>: the proxy answered its credential with a 407 (#829).</summary>
        internal void ForgetForwardBasicAuth(string key)
        {
            lock (_forwardBasicAuthLock)
                _forwardBasicAuth.Remove(key);
        }

        /// <summary>
        /// The proxy host of both CONNECT tunnel keys, the tunnel pool key
        /// (<see cref="BuildConnectTunnelPoolKey"/>) and the tunneled HTTP/2 key of
        /// <see cref="TurboHTTP.Transport.Http2.Http2ConnectionManager"/> (#835): <paramref name="proxyHost"/> without
        /// <see cref="ProxySettings.Credentials"/>, else <c>c&lt;32 hex&gt;@proxyHost</c>, where the hex is a
        /// truncated HMAC-SHA256 of the user name, password and domain under a per-process random key.
        /// Equal credentials (also a <see cref="ProxySettings.Clone"/>) give the same key; different or no
        /// credentials never share a tunnel. Never contains the user name or the password.
        /// </summary>
        internal static string BuildTunnelProxyKeyHost(string proxyHost, ProxySettings proxy)
        {
            var credentials = proxy?.Credentials;
            if (credentials == null)
                return proxyHost;

            return BuildCredentialedKeyHost(proxyHost, credentials.UserName, credentials.Password, credentials.Domain);
        }

        /// <summary>
        /// <see cref="BuildTunnelProxyKeyHost"/> without the HMAC while proxy and credentials stay the same
        /// (#834). The credential values are compared on every call, not the settings object: both
        /// <see cref="ProxySettings"/> and <see cref="NetworkCredential"/> are mutable, and a tunnel is
        /// never shared across credentials (#835).
        /// </summary>
        internal string GetTunnelProxyKeyHost(string proxyHost, ProxySettings proxy)
        {
            var credentials = proxy?.Credentials;
            if (credentials == null)
                return proxyHost;

            var userName = credentials.UserName;
            var password = credentials.Password;
            var domain = credentials.Domain;
            var last = Volatile.Read(ref _lastKeyHost);
            if (last != null && last.IsFor(proxyHost, userName, password, domain))
                return last.KeyHost;

            var keyHost = BuildCredentialedKeyHost(proxyHost, userName, password, domain);
            Volatile.Write(ref _lastKeyHost, new CredentialedKeyHost(proxyHost, userName, password, domain, keyHost));
            return keyHost;
        }

        /// <summary>
        /// One proxy and credential with their key host. Holds the password, as the proxy settings it came
        /// from do; private, one per transport, and it formats only as its type name.
        /// </summary>
        private sealed class CredentialedKeyHost
        {
            private readonly string _proxyHost;
            private readonly string _userName;
            private readonly string _password;
            private readonly string _domain;

            public CredentialedKeyHost(string proxyHost, string userName, string password, string domain, string keyHost)
            {
                _proxyHost = proxyHost;
                _userName = userName;
                _password = password;
                _domain = domain;
                KeyHost = keyHost;
            }

            public string KeyHost { get; }

            public bool IsFor(string proxyHost, string userName, string password, string domain) =>
                string.Equals(_proxyHost, proxyHost, StringComparison.Ordinal) &&
                string.Equals(_userName, userName, StringComparison.Ordinal) &&
                string.Equals(_password, password, StringComparison.Ordinal) &&
                string.Equals(_domain, domain, StringComparison.Ordinal);
        }

        private static string BuildCredentialedKeyHost(string proxyHost, string userName, string password, string domain) =>
            BuildCredentialDiscriminator(userName ?? string.Empty, password ?? string.Empty, domain ?? string.Empty) +
            "@" +
            proxyHost;

        private static string BuildCredentialDiscriminator(string userName, string password, string domain)
        {
            // Length-prefixed fields: no two credential triples encode to the same input.
            var input = userName.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + userName +
                password.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + password +
                domain.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + domain;
            byte[] mac;
            using (var hmac = new HMACSHA256(CredentialKeySecret.Value))
                mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(input));

            const string hex = "0123456789abcdef";
            var chars = new char[33];
            chars[0] = 'c';
            for (int i = 0; i < 16; i++)
            {
                chars[1 + i * 2] = hex[mac[i] >> 4];
                chars[2 + i * 2] = hex[mac[i] & 0xF];
            }

            return new string(chars);
        }

        /// <summary>
        /// The per-process HMAC key of the credential discriminator: stable for the process, so equal
        /// credentials share a tunnel, and secret, so a key that reached diagnostics cannot be
        /// brute-forced back to a password. A holder type, so it is created on the first credentialed
        /// tunnel only (never for a proxy without credentials) and never read before it is complete.
        /// </summary>
        private static class CredentialKeySecret
        {
            internal static readonly byte[] Value = Create();

            private static byte[] Create()
            {
                var secret = new byte[32];
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(secret);
                return secret;
            }
        }

        /// <summary>
        /// <paramref name="request"/> for a direct connection (no proxy, bypass list or NO_PROXY): a
        /// caller-supplied <c>Proxy-Authorization</c> is for the next-hop proxy only (RFC 9110 section
        /// 11.7.2) and there is none, so the copy goes without it (#833). The request itself when it has
        /// none (no allocation on the common path); the user's request is never modified.
        /// </summary>
        internal static UHttpRequest PrepareDirectRequest(UHttpRequest request)
        {
            if (!request.Headers.Contains("Proxy-Authorization"))
                return request;

            var headers = request.Headers.Clone();
            headers.Remove("Proxy-Authorization");
            return request
                .CreateDerived()
                .WithHeaders(headers);
        }

        /// <summary>
        /// A proxy connection ready for an HTTP/1.1 request: the forward-proxy connection, or a
        /// connection with an established CONNECT tunnel to the target. <paramref name="skipIdle"/>
        /// (the stale retry, #831) opens new proxy connections only, for the first connection and for
        /// the authenticated reconnect after a Basic 407 alike. A forward-proxy connection
        /// (<paramref name="establishTunnel"/> false) with <paramref name="targetHost"/> set counts its
        /// per-host permit per origin (<see cref="BuildForwardProxyPermitKey"/>, #1504). With
        /// <paramref name="offerHttp2"/> false a new tunnel offers only <c>http/1.1</c> whatever the option
        /// says (an origin that answered HTTP_1_1_REQUIRED, #707).
        /// </summary>
        internal async Task<ConnectionLease> AcquirePreparedLeaseAsync(
            string proxyHost,
            int proxyPort,
            string poolKeyOverride,
            bool establishTunnel,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            RequestContext context,
            CancellationToken ct,
            bool skipIdle = false,
            bool offerHttp2 = true)
        {
            // The tunnel's TLS provider before any proxy connection (#827, #934): a backend the build
            // lacks or this platform cannot use fails as a TlsHandshakeException with no socket opened.
            // Resolved by the pool, the backend's single owner (#918).
            var tunnelTlsProvider = establishTunnel ? _pool.ResolveTlsProvider() : null;

            // A forwarded request counts against its origin's permit, not the pool key shared by all
            // origins (#1504); a tunnel's pool key already is origin x proxy.
            var permitKey = !establishTunnel && !string.IsNullOrEmpty(poolKeyOverride) && !string.IsNullOrEmpty(targetHost)
                ? _forwardPermitKeys.Get(proxyHost, proxyPort, targetHost, targetPort)
                : null;

            ConnectionLease lease = null;
            try
            {
                // A CONNECT answered with a Basic 407 that cannot be reused (#229) is retried once,
                // with credentials, on a fresh proxy connection.
                var includeAuth = false;
                while (true)
                {
                    if (permitKey != null)
                    {
                        lease = await _pool.GetProxyConnectionAsync(
                                proxyHost,
                                proxyPort,
                                secure: false,
                                poolKeyOverride,
                                permitKey,
                                skipIdle,
                                ct)
                            .ConfigureAwait(false);
                    }
                    else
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
                    }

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
                    using (ConnectionCancellation.RegisterDisposeOnCancel(lease.Connection, ct))
                    {
                        try
                        {
                            tlsResult = await EstablishConnectTunnelAsync(
                                    lease.Connection.Stream,
                                    targetHost,
                                    targetPort,
                                    proxy,
                                    includeAuth,
                                    ct,
                                    tunnelTlsProvider,
                                    offerHttp2)
                                .ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ConnectionCancellation.IsFailureFromCancellation(ex, ct))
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

        internal static void RebindConnectTunnelLease(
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
        /// Sends CONNECT on <paramref name="proxyStream"/> through the shared
        /// <see cref="NegotiateConnectAsync"/> (#1088) and wraps the tunnel in TLS. A Basic 407
        /// is answered once with credentials on the same stream when the reply is safely framed
        /// (<see cref="ConnectReply.CanRetryOnSameConnection"/>); otherwise the method returns
        /// <c>null</c> and the caller retries with <paramref name="includeAuth"/> on a fresh
        /// connection (#229). <paramref name="tlsProvider"/> is the provider the caller resolved before
        /// connecting (#827); null resolves it here.
        /// </summary>
        /// <remarks>
        /// A final non-2xx CONNECT reply is an error, never a response (RFC 9110 section 9.3.6: only a
        /// 2xx opens the tunnel, and the origin request was never sent). The thrown
        /// <see cref="UHttpException"/> carries the proxy's status in <see cref="UHttpError.StatusCode"/>
        /// and a redacted copy of its header fields in <see cref="UHttpError.ResponseHeaders"/> (#670):
        /// a 407 the client cannot answer is a non-retryable <see cref="UHttpErrorType.InvalidRequest"/>
        /// (the proxy credentials or their policy must change); every other status is
        /// <see cref="UHttpErrorType.HttpError"/>, so <see cref="UHttpError.IsRetryable"/> is false for
        /// 4xx and true only for 500, 502, 503 and 504 (#512). Interim 1xx heads are skipped by <see cref="ConnectReplyReader"/>; a
        /// malformed reply is a <see cref="UHttpErrorType.NetworkError"/>.
        /// </remarks>
        internal async Task<TlsResult> EstablishConnectTunnelAsync(
            Stream proxyStream,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            bool includeAuth,
            CancellationToken ct,
            ITlsProvider tlsProvider = null,
            bool offerHttp2 = true)
        {
            var authority = BuildAuthority(targetHost, targetPort);

            var proxyAuthorization = BuildProxyAuthorization(proxy);
            var negotiation = await NegotiateConnectAsync(proxyStream, authority, proxyAuthorization, includeAuth, ct)
                .ConfigureAwait(false);
            if (negotiation.NeedsReconnect)
                return null;

            var response = negotiation.Reply;
            var attemptedAuth = negotiation.AttemptedAuth;

            // RFC 9110 section 9.3.6: any 2xx switches to tunnel mode right after the header block;
            // Content-Length / Transfer-Encoding in a 2xx reply are ignored (#44).
            if (response.IsTunnelEstablished)
            {
                tlsProvider ??= _pool.ResolveTlsProvider();
                // HTTP/2 is offered inside the tunnel only when enabled (#103) and not refused by the origin
                // (#707); RFC 9113 section 3.2 selects h2 over TLS only through ALPN.
                var tlsResult = await tlsProvider.WrapAsync(
                    negotiation.Tunnel,
                    targetHost,
                    offerHttp2 ? ConnectTunnelAlpnProtocols : AlpnProtocols.Http11Only,
                    ct).ConfigureAwait(false);

                // The SslStream provider records its own viability diagnostics (#935).
                return tlsResult;
            }

            var offersBasic = response.StatusCode == 407 &&
                AuthChallengeParser.OffersScheme(response.Headers.GetValues("Proxy-Authenticate"), "Basic");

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
                    $"Proxy authentication required (407); {reason}.",
                    null,
                    (HttpStatusCode)407,
                    RedactConnectReplyHeaders(response.Headers)));
            }

            // RFC 9110 section 15: a 4xx is the client's to fix (not retryable); of the 5xx only
            // 500, 502, 503 and 504 may pass (retryable, #512); see the remarks (#670).
            throw new UHttpException(new UHttpError(
                UHttpErrorType.HttpError,
                $"CONNECT tunnel failed with status {response.StatusCode}.",
                null,
                (HttpStatusCode)response.StatusCode,
                RedactConnectReplyHeaders(response.Headers)));
        }

        /// <summary>
        /// The outcome of <see cref="NegotiateConnectAsync"/> on one proxy connection (#1088).
        /// </summary>
        internal readonly struct ConnectNegotiation
        {
            internal ConnectNegotiation(ConnectReply reply, bool attemptedAuth, bool needsReconnect, Stream tunnel = null)
            {
                Reply = reply;
                AttemptedAuth = attemptedAuth;
                NeedsReconnect = needsReconnect;
                Tunnel = tunnel;
            }

            /// <summary>The final CONNECT reply: a 2xx opened the tunnel, anything else is the caller's to map.</summary>
            public ConnectReply Reply { get; }

            /// <summary>True when the CONNECT that drew <see cref="Reply"/> carried Proxy-Authorization.</summary>
            public bool AttemptedAuth { get; }

            /// <summary>
            /// True when <see cref="Reply"/> is a Basic 407 the caller may answer, but not on this
            /// connection (#229): the caller drops the connection and negotiates again on a new one with
            /// <c>includeAuth</c>.
            /// </summary>
            public bool NeedsReconnect { get; }

            /// <summary>
            /// The stream of the opened tunnel, null unless <see cref="Reply"/> is a 2xx. The caller must
            /// use it instead of the proxy stream: it first serves the tunnel bytes that arrived with the
            /// reply (#625). Without such bytes it is the proxy stream itself; disposing it disposes that one.
            /// </summary>
            public Stream Tunnel { get; }
        }

        /// <summary>
        /// The one CONNECT exchange of both HTTP/1.1 stacks, the HTTP transport's HTTPS tunnel and the
        /// WebSocket proxy tunnel (#1088). Sends CONNECT <paramref name="authority"/> on
        /// <paramref name="proxyStream"/> (RFC 9110 section 9.3.6) and reads the final reply with
        /// <see cref="ConnectReplyReader"/>. It reads in blocks, so the tunnel's first bytes may already be
        /// read when a 2xx is parsed: <see cref="ConnectNegotiation.Tunnel"/> serves them first. A Basic
        /// 407 (RFC 9110 section 11.7.1, RFC 7617; only when the proxy offers Basic, #85) is answered once
        /// with <paramref name="proxyAuthorization"/>: on the same connection when the reply is safely framed
        /// (<see cref="ConnectReply.CanRetryOnSameConnection"/>, body drained), otherwise the result asks
        /// for a reconnect. Every other reply is returned for the caller to map to its error model.
        /// </summary>
        /// <param name="proxyStream">The cleartext connection to the proxy; never disposed here.</param>
        /// <param name="authority">The authority-form target, <c>host:port</c>.</param>
        /// <param name="proxyAuthorization">
        /// The <c>Proxy-Authorization</c> value the caller's policy allows on this leg (credentials and
        /// the cleartext opt-in), or null: a 407 is then never answered. Never logged.
        /// </param>
        /// <param name="includeAuth">Send <paramref name="proxyAuthorization"/> with the first CONNECT (the reconnect after a non-reusable 407).</param>
        /// <param name="ct">Cancels the exchange.</param>
        /// <exception cref="UHttpException">
        /// <see cref="UHttpErrorType.NetworkError"/> for a malformed reply or a body that cannot be drained,
        /// <see cref="UHttpErrorType.LimitExceeded"/> for a reply over a limit of <see cref="ConnectReplyReader"/>.
        /// </exception>
        internal static async Task<ConnectNegotiation> NegotiateConnectAsync(
            Stream proxyStream,
            string authority,
            string proxyAuthorization,
            bool includeAuth,
            CancellationToken ct)
        {
            if (proxyStream == null)
                throw new ArgumentNullException(nameof(proxyStream));

            // Bytes read past one reply stay in front of the next read (a 407 body, the second reply).
            var replies = new ReadAheadStream(proxyStream);
            var attemptedAuth = includeAuth;
            while (true)
            {
                var connectRequest = BuildConnectRequest(authority, attemptedAuth ? proxyAuthorization : null);
                var buffer = Encoding.ASCII.GetBytes(connectRequest);
                await proxyStream.WriteAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                await proxyStream.FlushAsync(ct).ConfigureAwait(false);

                var response = await ConnectReplyReader.ReadAsync(replies, ct).ConfigureAwait(false);
                if (response.IsTunnelEstablished)
                    return new ConnectNegotiation(response, attemptedAuth, needsReconnect: false, replies.Remaining);

                if (response.StatusCode == 407 &&
                    !attemptedAuth &&
                    !string.IsNullOrEmpty(proxyAuthorization) &&
                    AuthChallengeParser.OffersScheme(response.Headers.GetValues("Proxy-Authenticate"), "Basic"))
                {
                    // RFC 9112 sections 6.3 and 9.6: a 407 that closes the connection, has no framing,
                    // or carries both Transfer-Encoding and Content-Length cannot be followed by another
                    // CONNECT on this connection.
                    if (!response.CanRetryOnSameConnection)
                        return new ConnectNegotiation(response, attemptedAuth, needsReconnect: true);

                    // Consume the 407 body so the retried CONNECT reads its own reply.
                    await ConnectReplyReader.DrainBodyAsync(replies, response, ct).ConfigureAwait(false);
                    attemptedAuth = true;
                    continue;
                }

                return new ConnectNegotiation(response, attemptedAuth, needsReconnect: false);
            }
        }

        internal const string RedactedHeaderValue = RedactionDefaults.Placeholder;

        /// <summary>
        /// Copies a failed CONNECT reply's header fields for the exception (#670): every field is kept
        /// so the caller sees what the proxy sent (Retry-After, which challenges were offered), but the
        /// value of each credential-bearing field (the shared default list and name pattern of
        /// <see cref="SensitiveHeaders"/>, the same redaction logs and recordings apply) is replaced by
        /// <see cref="RedactedHeaderValue"/>.
        /// </summary>
        internal static HttpHeaders RedactConnectReplyHeaders(HttpHeaders headers)
        {
            var copy = new HttpHeaders();
            if (headers == null)
                return copy;

            foreach (var field in headers.Pairs)
            {
                copy.Add(field.Key, IsSensitiveHeader(field.Key) ? RedactedHeaderValue : field.Value);
            }

            return copy;
        }

        private static bool IsSensitiveHeader(string name)
        {
            var names = SensitiveHeaders.DefaultNames;
            for (var i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return SensitiveHeaders.MatchesPattern(name);
        }

        /// <summary>True for a 407 that offers the Basic scheme (RFC 9110 section 11.7.1, RFC 7617).</summary>
        internal static bool IsBasicProxyChallenge(ParsedResponseHead head)
        {
            return head.StatusCode == 407 &&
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

        // RFC 9112 section 9.3: HTTP/1.1 connections persist by default; keep-alive only states the
        // intent so the 407 retry can reuse the connection. One request shape for both stacks (#1088).
        private static string BuildConnectRequest(string authority, string proxyAuthorization)
        {
            var sb = new StringBuilder(256);
            sb.Append("CONNECT ");
            sb.Append(authority);
            sb.Append(" HTTP/1.1\r\n");
            sb.Append("Host: ");
            sb.Append(authority);
            sb.Append("\r\n");
            sb.Append("Connection: keep-alive\r\n");

            if (!string.IsNullOrEmpty(proxyAuthorization))
            {
                sb.Append("Proxy-Authorization: ");
                sb.Append(proxyAuthorization);
                sb.Append("\r\n");
            }

            sb.Append("\r\n");
            return sb.ToString();
        }

        // RFC 9110 Section 9.3.6 authority-form: the same ASCII host as Host / :authority (#46).
        private static string BuildAuthority(string host, int port)
        {
            return HttpAuthority.FormatHost(host) + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The Basic value <paramref name="proxy"/> allows on the cleartext proxy leg, for the CONNECT and
        /// for a forwarded request: null without credentials or without the
        /// <see cref="ProxySettings.AllowPlaintextProxyAuth"/> opt-in (RFC 9110 section 11.7.1, RFC 7617 section 4).
        /// </summary>
        internal static string BuildProxyAuthorization(ProxySettings proxy)
        {
            if (proxy?.Credentials == null || !proxy.AllowPlaintextProxyAuth)
                return null;

            return BuildBasicProxyAuthorization(proxy.Credentials.UserName, proxy.Credentials.Password);
        }

        /// <summary>
        /// The one Basic <c>Proxy-Authorization</c> value of the HTTP transport and the WebSocket proxy
        /// tunnel (RFC 7617 section 2, RFC 9110 section 11.7.2, #622): <c>"Basic "</c> and the base64 of
        /// the UTF-8 user-id, a colon and the password (null is empty). The value goes on the proxy hop
        /// only, never inside a tunnel or to an origin, and is never logged.
        /// </summary>
        internal static string BuildBasicProxyAuthorization(string userName, string password)
        {
            var userPass = (userName ?? string.Empty) + ":" + (password ?? string.Empty);
            return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(userPass));
        }
    }
}
