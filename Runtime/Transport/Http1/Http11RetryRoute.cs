using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// Where the one stale-connection retry of an HTTP/1.1 request gets its new connection (#830):
    /// a newly connected socket to the origin, or a new proxy connection (with a new CONNECT tunnel
    /// when <see cref="EstablishTunnel"/>), never the next idle one. It is the acquire-fresh-lease
    /// strategy of the single stale retry (<see cref="AcquireFreshLeaseAsync"/>, #826) as a value, not
    /// a delegate, so a direct request allocates nothing for a retry it rarely takes.
    /// </summary>
    internal readonly struct Http11RetryRoute
    {
        // Null for a direct connection: the request's state machine carries this value, so the fields only a proxied
        // request needs stay out of it (#120).
        private readonly ProxyLeg _proxyLeg;

        private Http11RetryRoute(string host, int port, bool secure, bool offerHttp2, ProxyLeg proxyLeg)
        {
            Host = host;
            Port = port;
            Secure = secure;
            OfferHttp2 = offerHttp2;
            _proxyLeg = proxyLeg;
        }

        /// <summary>True through a forward proxy or CONNECT tunnel; false for a direct connection.</summary>
        public bool ViaProxyConnection => _proxyLeg != null;

        /// <summary>The origin (direct), the tunnel target, or the forwarded origin (forward proxy, #1504).</summary>
        public string Host { get; }
        public int Port { get; }
        public bool Secure { get; }
        public bool EstablishTunnel => _proxyLeg != null && _proxyLeg.EstablishTunnel;

        /// <summary>
        /// False when a new TLS connection on this route offers only <c>http/1.1</c>: HTTP/2 is switched off,
        /// or the origin answered HTTP_1_1_REQUIRED (#707).
        /// </summary>
        public bool OfferHttp2 { get; }

        /// <summary>
        /// How the request head is written on this route, the first attempt and the retry alike (#834): the
        /// <c>Proxy-Authorization</c> of a forward proxy never goes into a tunnel or to an origin.
        /// </summary>
        public ProxyHop Hop => _proxyLeg == null ? default : _proxyLeg.Hop;

        public static Http11RetryRoute Direct(string host, int port, bool secure, bool offerHttp2) =>
            new Http11RetryRoute(host, port, secure, offerHttp2, proxyLeg: null);

        /// <summary>
        /// A route through a proxy. <paramref name="proxyAuthorization"/> is the <c>Proxy-Authorization</c> of a
        /// request to a forward proxy, or null; a tunnel does not use it (its CONNECT builds its own).
        /// </summary>
        public static Http11RetryRoute ViaProxy(
            string proxyHost,
            int proxyPort,
            string poolKeyOverride,
            bool establishTunnel,
            string targetHost,
            int targetPort,
            ProxySettings proxy,
            string proxyAuthorization,
            bool offerHttp2) =>
            new Http11RetryRoute(
                targetHost,
                targetPort,
                secure: false,
                offerHttp2,
                new ProxyLeg(proxyHost, proxyPort, poolKeyOverride, establishTunnel, proxy, proxyAuthorization));

        /// <summary>
        /// A proxy connection ready for the request on this route (<see cref="ViaProxyConnection"/>
        /// only): the forward-proxy connection, or one with a CONNECT tunnel to <see cref="Host"/>.
        /// <paramref name="skipIdle"/> opens a new proxy connection (the stale retry, #831).
        /// </summary>
        public Task<ConnectionLease> AcquirePreparedProxyLeaseAsync(
            ProxyConnector proxyConnector,
            bool skipIdle,
            RequestContext context,
            CancellationToken ct)
        {
            return proxyConnector.AcquirePreparedLeaseAsync(
                _proxyLeg.Host,
                _proxyLeg.Port,
                _proxyLeg.PoolKey,
                _proxyLeg.EstablishTunnel,
                Host,
                Port,
                _proxyLeg.Proxy,
                context,
                ct,
                skipIdle,
                OfferHttp2);
        }

        /// <summary>
        /// The new connection of the stale retry: a newly connected socket, not the next idle one, to
        /// the origin or to the proxy (with a new tunnel), because a NAT drop kills every idle
        /// connection to the host or proxy at once (#47, #831). The lease is the caller's.
        /// </summary>
        public ValueTask<ConnectionLease> AcquireFreshLeaseAsync(
            TcpConnectionPool pool,
            ProxyConnector proxyConnector,
            RequestContext context,
            CancellationToken ct)
        {
            if (ViaProxyConnection)
            {
                return new ValueTask<ConnectionLease>(
                    AcquirePreparedProxyLeaseAsync(proxyConnector, skipIdle: true, context, ct));
            }

            return pool.GetNewConnectionAsync(Host, Port, Secure, ct, OfferHttp2);
        }

        /// <summary>
        /// The key a connection acquired on this route is published under when it negotiated HTTP/2. Built for
        /// the retry, not kept from the first attempt: the new tunnel authenticates with the credentials
        /// the proxy settings have now, and a tunnel is never shared across proxy credentials (#835).
        /// </summary>
        public RouteKey BuildHttp2RouteKey(ProxyConnector proxyConnector)
        {
            return ViaProxyConnection
                ? RouteKey.Tunnel(
                    Host, Port, proxyConnector.GetTunnelProxyKeyHost(_proxyLeg.Host, _proxyLeg.Proxy), _proxyLeg.Port)
                : RouteKey.Direct(Host, Port);
        }

        /// <summary>
        /// True when <paramref name="lease"/>, acquired on this route, negotiated HTTP/2 and goes to
        /// the HTTP/2 hand-off instead of the HTTP/1.1 exchange: a direct connection through ALPN, a
        /// CONNECT tunnel only when HTTP/2 through tunnels is enabled (#103); never a forward proxy, and
        /// never when <see cref="OfferHttp2"/> is false.
        /// </summary>
        public bool NegotiatedHttp2(ConnectionLease lease, ProxyConnector proxyConnector)
        {
            if (!OfferHttp2)
                return false;

            if (!ViaProxyConnection)
                return lease.Connection.NegotiatedAlpnProtocol == AlpnProtocols.H2;

            return EstablishTunnel && proxyConnector.IsHttp2Tunnel(lease);
        }

        /// <summary>The proxy connection of a proxied request. Immutable; one per proxied request.</summary>
        private sealed class ProxyLeg
        {
            internal ProxyLeg(
                string host,
                int port,
                string poolKey,
                bool establishTunnel,
                ProxySettings proxy,
                string proxyAuthorization)
            {
                Host = host;
                Port = port;
                PoolKey = poolKey;
                EstablishTunnel = establishTunnel;
                Proxy = proxy;
                Hop = establishTunnel ? ProxyHop.Tunnel : ProxyHop.Forward(proxyAuthorization);
            }

            internal string Host { get; }
            internal int Port { get; }
            internal string PoolKey { get; }
            internal bool EstablishTunnel { get; }
            internal ProxySettings Proxy { get; }
            internal ProxyHop Hop { get; }
        }
    }
}
