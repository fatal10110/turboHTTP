using System;
using System.Collections.Generic;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// The connection key strings of (endpoint, endpoint) pairs, such as a proxy and the origin behind it,
    /// each built once (#834). Thread-safe: <see cref="_keys"/> is owned by its lock. Origins can come from
    /// a peer (redirects), so the cache is bounded: a full one is cleared, which only costs rebuilding.
    /// Callers pass hosts, never credentials (a credentialed proxy host is the discriminator of
    /// <see cref="TurboHTTP.Transport.Proxy.ProxyConnector.BuildTunnelProxyKeyHost"/>).
    /// </summary>
    internal sealed class EndpointPairKeyCache
    {
        internal const int MaxEntries = 256;

        private readonly Func<string, int, string, int, string> _build;
        private readonly Dictionary<EndpointPair, string> _keys =
            new Dictionary<EndpointPair, string>(EndpointPairComparer.Instance);

        /// <param name="build">Builds the key of a pair: first host and port, second host and port.</param>
        internal EndpointPairKeyCache(Func<string, int, string, int, string> build)
        {
            _build = build ?? throw new ArgumentNullException(nameof(build));
        }

        internal int Count
        {
            get
            {
                lock (_keys)
                    return _keys.Count;
            }
        }

        internal string Get(string firstHost, int firstPort, string secondHost, int secondPort)
        {
            var pair = new EndpointPair(firstHost, firstPort, secondHost, secondPort);
            lock (_keys)
            {
                if (_keys.TryGetValue(pair, out var key))
                    return key;

                key = _build(firstHost, firstPort, secondHost, secondPort);
                if (_keys.Count >= MaxEntries)
                    _keys.Clear();
                _keys.Add(pair, key);
                return key;
            }
        }

        private readonly struct EndpointPair
        {
            public readonly string FirstHost;
            public readonly int FirstPort;
            public readonly string SecondHost;
            public readonly int SecondPort;

            public EndpointPair(string firstHost, int firstPort, string secondHost, int secondPort)
            {
                FirstHost = firstHost;
                FirstPort = firstPort;
                SecondHost = secondHost;
                SecondPort = secondPort;
            }
        }

        // The default comparer would box a struct key that is not IEquatable.
        private sealed class EndpointPairComparer : IEqualityComparer<EndpointPair>
        {
            public static readonly EndpointPairComparer Instance = new EndpointPairComparer();

            public bool Equals(EndpointPair x, EndpointPair y) =>
                x.FirstPort == y.FirstPort &&
                x.SecondPort == y.SecondPort &&
                string.Equals(x.FirstHost, y.FirstHost, StringComparison.Ordinal) &&
                string.Equals(x.SecondHost, y.SecondHost, StringComparison.Ordinal);

            public int GetHashCode(EndpointPair pair)
            {
                unchecked
                {
                    int hash = pair.FirstHost?.GetHashCode() ?? 0;
                    hash = (hash * 397) ^ pair.FirstPort;
                    hash = (hash * 397) ^ (pair.SecondHost?.GetHashCode() ?? 0);
                    return (hash * 397) ^ pair.SecondPort;
                }
            }
        }
    }
}
