using System;
using System.Collections.Generic;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// Which connections a request can share (#737): an origin reached directly, or through the CONNECT
    /// tunnel of one proxy. The key of every table of
    /// <see cref="TurboHTTP.Transport.Http2.Http2ConnectionManager"/>, built once per dispatch without
    /// formatting a string (#685).
    /// <para>
    /// Host names are case-insensitive (RFC 9110 Section 4.2.3), so they are kept in ASCII lower case and compared
    /// ordinally. The host of a <see cref="Uri"/> is lower case already: it is only scanned, not copied. A scoped
    /// IPv6 literal stays as given: its zone id is an interface number, not part of a name.
    /// </para>
    /// </summary>
    internal readonly struct RouteKey : IEquatable<RouteKey>
    {
        private RouteKey(string host, int port, string proxyKeyHost, int proxyPort)
        {
            Host = host;
            Port = port;
            ProxyKeyHost = proxyKeyHost;
            ProxyPort = proxyPort;
        }

        /// <summary>The origin host; a direct connection dials it.</summary>
        public string Host { get; }

        /// <summary>The origin port.</summary>
        public int Port { get; }

        /// <summary>
        /// Null for a direct route, else the tunnel key host of
        /// <see cref="TurboHTTP.Transport.Proxy.ProxyConnector.BuildTunnelProxyKeyHost"/>: it carries the proxy credential
        /// discriminator, so a tunnel is never shared across proxy credentials (#835). Never dialed.
        /// </summary>
        public string ProxyKeyHost { get; }

        /// <summary>The proxy port; 0 for a direct route.</summary>
        public int ProxyPort { get; }

        /// <summary>True through a CONNECT tunnel, false for a direct route.</summary>
        public bool IsTunnel => ProxyKeyHost != null;

        /// <summary>The same origin without the proxy.</summary>
        public RouteKey Origin => new RouteKey(Host, Port, null, 0);

        public static RouteKey Direct(string host, int port) => new RouteKey(FoldHost(host), port, null, 0);

        public static RouteKey Tunnel(string host, int port, string proxyKeyHost, int proxyPort) =>
            new RouteKey(
                FoldHost(host),
                port,
                AsciiLower.Fold(proxyKeyHost ?? throw new ArgumentNullException(nameof(proxyKeyHost))),
                proxyPort);

        private static string FoldHost(string host) =>
            host != null && host.IndexOf('%') >= 0 ? host : AsciiLower.Fold(host);

        public bool Equals(RouteKey other) =>
            Port == other.Port &&
            ProxyPort == other.ProxyPort &&
            string.Equals(Host, other.Host, StringComparison.Ordinal) &&
            string.Equals(ProxyKeyHost, other.ProxyKeyHost, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is RouteKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Host?.GetHashCode() ?? 0;
                hash = (hash * 397) ^ Port;
                hash = (hash * 397) ^ (ProxyKeyHost?.GetHashCode() ?? 0);
                return (hash * 397) ^ ProxyPort;
            }
        }

        /// <summary>
        /// Passed to every dictionary: <c>EqualityComparer&lt;RouteKey&gt;.Default</c> is created by reflection, which
        /// IL2CPP may replace with a comparer that boxes.
        /// </summary>
        internal sealed class Comparer : IEqualityComparer<RouteKey>
        {
            public static readonly Comparer Instance = new Comparer();

            public bool Equals(RouteKey x, RouteKey y) => x.Equals(y);

            public int GetHashCode(RouteKey key) => key.GetHashCode();
        }
    }
}
