using System;
using System.Net;
using Nat64Prefix = TurboHTTP.Transport.Connection.Nat64AddressSynthesizer.Nat64Prefix;

namespace TurboHTTP.Transport.Connection
{
    /// <summary>
    /// What one connection pool learned about the NAT64 of its current network (#818): the prefixes of the
    /// last discovery that led to a connection, and the IPv4 literals that had no IPv4 route. Kept for
    /// <see cref="Lifetime"/> and dropped as soon as a connect through it fails.
    /// </summary>
    /// <remarks>
    /// The missing route is remembered per literal, not for the network: EHOSTUNREACH, and ENETUNREACH on a
    /// link without a default route, say nothing about the other IPv4 destinations, and a reachable LAN
    /// literal sent through a NAT64 could reach a different host. Thread-safe: concurrent dials share it.
    /// </remarks>
    internal sealed class Nat64PrefixCache
    {
        /// <summary>How long an entry is used after the connect that stored it; later use never extends it.</summary>
        internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

        /// <summary>Literals remembered per entry; a literal past the bound is tried directly first.</summary>
        internal const int MaxLiterals = 32;

        // Wall clock, as the pool's idle times: a monotonic clock may stand still while a mobile device sleeps.
        private readonly Func<DateTime> _utcNow;
        private readonly object _lock = new object();
        private Entry _entry; // guarded by _lock, as are the literals of every entry

        /// <summary>Creates an empty cache; <paramref name="utcNow"/> replaces the clock in tests.</summary>
        internal Nat64PrefixCache(Func<DateTime> utcNow = null)
        {
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>One discovery result. The prefixes are immutable; the literals belong to the cache.</summary>
        internal sealed class Entry
        {
            internal Entry(Nat64Prefix[] prefixes, DateTime storedAt)
            {
                Prefixes = prefixes;
                StoredAt = storedAt;
            }

            internal Nat64Prefix[] Prefixes { get; }
            internal DateTime StoredAt { get; }
            internal IPAddress[] Literals { get; } = new IPAddress[MaxLiterals];
            internal int LiteralCount { get; set; }
        }

        /// <summary>
        /// The live entry, or null. <paramref name="noIpv4Route"/> is true when
        /// <paramref name="literal"/> is known to have no IPv4 route.
        /// </summary>
        internal Entry Find(IPAddress literal, out bool noIpv4Route)
        {
            lock (_lock)
            {
                var entry = GetLiveEntry();
                noIpv4Route = entry != null && Contains(entry, literal);
                return entry;
            }
        }

        /// <summary>
        /// Stores a discovery: <paramref name="literal"/> has no IPv4 route and was reached through
        /// <paramref name="prefixes"/>. A live entry with the same prefixes keeps its age.
        /// </summary>
        internal void Remember(Nat64Prefix[] prefixes, IPAddress literal)
        {
            lock (_lock)
            {
                var entry = GetLiveEntry();
                if (entry == null || !SamePrefixes(entry.Prefixes, prefixes))
                    _entry = entry = new Entry(prefixes, _utcNow());

                AddLiteral(entry, literal);
            }
        }

        /// <summary>
        /// Records that <paramref name="literal"/> has no IPv4 route and was reached through the prefixes of
        /// <paramref name="entry"/>. Does nothing once the entry expired or was replaced: only a discovery
        /// starts a new one.
        /// </summary>
        internal void RememberRoute(Entry entry, IPAddress literal)
        {
            lock (_lock)
            {
                if (ReferenceEquals(GetLiveEntry(), entry))
                    AddLiteral(entry, literal);
            }
        }

        /// <summary>Forgets <paramref name="entry"/>, unless a newer one already replaced it.</summary>
        internal void Drop(Entry entry)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_entry, entry))
                    _entry = null;
            }
        }

        // Caller holds _lock. A clock set back expires the entry too.
        private Entry GetLiveEntry()
        {
            if (_entry != null)
            {
                var age = _utcNow() - _entry.StoredAt;
                if (age < TimeSpan.Zero || age >= Lifetime)
                    _entry = null;
            }

            return _entry;
        }

        // Caller holds _lock.
        private static void AddLiteral(Entry entry, IPAddress literal)
        {
            if (entry.LiteralCount < MaxLiterals && !Contains(entry, literal))
                entry.Literals[entry.LiteralCount++] = literal;
        }

        private static bool Contains(Entry entry, IPAddress literal)
        {
            for (int i = 0; i < entry.LiteralCount; i++)
            {
                if (entry.Literals[i].Equals(literal))
                    return true;
            }

            return false;
        }

        private static bool SamePrefixes(Nat64Prefix[] left, Nat64Prefix[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (!left[i].Equals(right[i]))
                    return false;
            }

            return true;
        }
    }
}
