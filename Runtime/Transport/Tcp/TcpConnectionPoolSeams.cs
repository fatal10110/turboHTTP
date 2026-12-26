using System;
using System.Net;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// What a test replaces in one <see cref="TcpConnectionPool"/>, in any combination. Passed to the pool's
    /// internal constructor next to the public arguments. Immutable; a null value keeps the behavior of the
    /// public constructors, which always use <see cref="Default"/> (#1958).
    /// </summary>
    internal sealed class TcpConnectionPoolSeams
    {
        /// <summary>Nothing replaced: the only instance production uses.</summary>
        internal static readonly TcpConnectionPoolSeams Default = new TcpConnectionPoolSeams();

        /// <summary>An omitted argument keeps the value of <see cref="Default"/>.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConnectionsPerProxy"/> is not positive.</exception>
        internal TcpConnectionPoolSeams(
            Func<string, Task<IPAddress[]>> dnsResolver = null,
            Func<TlsBackend, ITlsProvider> tlsProviderResolver = null,
            int? maxConnectionsPerProxy = null)
        {
            if (maxConnectionsPerProxy <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxConnectionsPerProxy), "Must be greater than 0");

            DnsResolver = dnsResolver;
            TlsProviderResolver = tlsProviderResolver;
            MaxConnectionsPerProxy = maxConnectionsPerProxy;
        }

        /// <summary>
        /// Replaces <see cref="Dns.GetHostAddressesAsync(string)"/>; the pool's DNS timeout still applies.
        /// Localhost names never reach it (RFC 6761 Section 6.3).
        /// </summary>
        internal Func<string, Task<IPAddress[]>> DnsResolver { get; }

        /// <summary>
        /// Replaces <see cref="TlsProviderSelector.ResolveProvider(TlsBackend)"/> for direct and CONNECT tunnel
        /// handshakes (#918).
        /// </summary>
        internal Func<TlsBackend, ITlsProvider> TlsProviderResolver { get; }

        /// <summary>
        /// The cap of one proxy endpoint; null derives it from
        /// <see cref="TcpConnectionPool.DefaultMaxConnectionsPerProxy"/> and the per-host cap (#851).
        /// </summary>
        internal int? MaxConnectionsPerProxy { get; }
    }
}
