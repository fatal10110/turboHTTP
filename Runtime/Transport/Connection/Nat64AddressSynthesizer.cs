using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Connection
{
    /// <summary>
    /// NAT64 support for IPv4 address literals on IPv6-only networks (RFC 8305 section 7.1):
    /// discovers the Pref64::/n through the well-known name <c>ipv4only.arpa</c> (RFC 7050 section 3)
    /// and synthesizes IPv4-embedded IPv6 addresses (RFC 6052 section 2.2).
    /// </summary>
    /// <remarks>
    /// Hostnames do not need this: the platform resolver (getaddrinfo with DNS64) already returns
    /// synthesized AAAA records. An IPv4 literal never reaches the resolver, so it is first tried
    /// as-is; only when that fails because the host has no IPv4 route is the prefix discovered and
    /// the synthesized addresses raced instead. Dual-stack and IPv4 networks therefore pay nothing.
    /// <see cref="Nat64PrefixCache"/> spares later dials of a pool the failed attempt and the lookup.
    /// </remarks>
    internal static class Nat64AddressSynthesizer
    {
        /// <summary>The RFC 7050 well-known IPv4-only name.</summary>
        internal const string WellKnownName = "ipv4only.arpa";

        // RFC 7050 section 2.2: the well-known IPv4 addresses of ipv4only.arpa, searched in this order.
        private static readonly byte[][] WellKnownIpv4 =
        {
            new byte[] { 192, 0, 0, 170 },
            new byte[] { 192, 0, 0, 171 },
        };

        // RFC 6052 section 2.2: valid prefix lengths and the octets that carry the IPv4 address
        // (octet 8, the "u" octet, is always zero and never carries address bits).
        private static readonly int[] PrefixLengths = { 32, 40, 48, 56, 64, 96 };

        private static readonly int[][] Ipv4Octets =
        {
            new[] { 4, 5, 6, 7 },
            new[] { 5, 6, 7, 9 },
            new[] { 6, 7, 9, 10 },
            new[] { 7, 9, 10, 11 },
            new[] { 9, 10, 11, 12 },
            new[] { 12, 13, 14, 15 },
        };

        /// <summary>A discovered Pref64::/n.</summary>
        internal readonly struct Nat64Prefix : IEquatable<Nat64Prefix>
        {
            internal Nat64Prefix(byte[] prefixBytes, int length)
            {
                PrefixBytes = prefixBytes;
                Length = length;
            }

            /// <summary>16 bytes; every bit after <see cref="Length"/> is zero.</summary>
            internal byte[] PrefixBytes { get; }

            /// <summary>Prefix length in bits: 32, 40, 48, 56, 64 or 96.</summary>
            internal int Length { get; }

            public bool Equals(Nat64Prefix other)
            {
                if (Length != other.Length)
                    return false;
                for (int i = 0; i < 16; i++)
                {
                    if (PrefixBytes[i] != other.PrefixBytes[i])
                        return false;
                }

                return true;
            }

            public override bool Equals(object obj) => obj is Nat64Prefix other && Equals(other);

            public override int GetHashCode() => Length ^ (PrefixBytes[0] << 8) ^ PrefixBytes[1];

            public override string ToString() => new IPAddress(PrefixBytes) + "/" + Length;
        }

        /// <summary>
        /// Extracts the Pref64::/n from one AAAA answer for <see cref="WellKnownName"/>
        /// (RFC 7050 section 3). The well-known IPv4 address must appear at exactly one RFC 6052
        /// position; when 192.0.0.170 is ambiguous the search repeats with 192.0.0.171.
        /// </summary>
        internal static bool TryExtractPrefix(IPAddress synthesized, out Nat64Prefix prefix)
        {
            prefix = default;
            if (synthesized == null || synthesized.AddressFamily != AddressFamily.InterNetworkV6)
                return false;

            var bytes = synthesized.GetAddressBytes();
            if (bytes[8] != 0)
                return false; // RFC 6052 section 2.2: bits 64-71 MUST be zero in every format.

            for (int w = 0; w < WellKnownIpv4.Length; w++)
            {
                int found = -1;
                int matches = 0;
                for (int f = 0; f < PrefixLengths.Length; f++)
                {
                    if (Matches(bytes, Ipv4Octets[f], WellKnownIpv4[w]))
                    {
                        matches++;
                        found = f;
                    }
                }

                if (matches != 1)
                    continue;

                int length = PrefixLengths[found];
                var prefixBytes = new byte[16];
                Buffer.BlockCopy(bytes, 0, prefixBytes, 0, length / 8);
                prefix = new Nat64Prefix(prefixBytes, length);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Builds the IPv4-embedded IPv6 address for <paramref name="ipv4"/> under
        /// <paramref name="prefix"/> (RFC 6052 section 2.2; "u" octet and suffix zero).
        /// </summary>
        internal static IPAddress Synthesize(Nat64Prefix prefix, IPAddress ipv4)
        {
            if (ipv4 == null) throw new ArgumentNullException(nameof(ipv4));
            if (ipv4.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("An IPv4 address is required.", nameof(ipv4));

            int format = Array.IndexOf(PrefixLengths, prefix.Length);
            if (format < 0 || prefix.PrefixBytes == null || prefix.PrefixBytes.Length != 16)
                throw new ArgumentException("Invalid NAT64 prefix.", nameof(prefix));

            var result = new byte[16];
            Buffer.BlockCopy(prefix.PrefixBytes, 0, result, 0, prefix.Length / 8);
            var v4 = ipv4.GetAddressBytes();
            var octets = Ipv4Octets[format];
            for (int i = 0; i < 4; i++)
                result[octets[i]] = v4[i];
            return new IPAddress(result);
        }

        /// <summary>
        /// Resolves <see cref="WellKnownName"/> through <paramref name="resolve"/> and returns every
        /// distinct Pref64::/n in the order the AAAA answers arrived (RFC 7050 section 3). An empty
        /// list means no DNS64 on this network (A answers only, a negative answer, or a failure).
        /// </summary>
        internal static async Task<List<Nat64Prefix>> DiscoverPrefixesAsync(
            Func<string, Task<IPAddress[]>> resolve,
            CancellationToken ct)
        {
            if (resolve == null) throw new ArgumentNullException(nameof(resolve));

            var prefixes = new List<Nat64Prefix>();
            IPAddress[] answers;
            try
            {
                answers = await resolve(WellKnownName).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // NXDOMAIN, timeout, no resolver: synthesis is impossible (RFC 7050 section 3).
                ct.ThrowIfCancellationRequested();
                return prefixes;
            }

            if (answers == null)
                return prefixes;

            for (int i = 0; i < answers.Length; i++)
            {
                if (TryExtractPrefix(answers[i], out var prefix) && !prefixes.Contains(prefix))
                    prefixes.Add(prefix);
            }

            return prefixes;
        }

        /// <summary>
        /// Connects to <paramref name="resolved"/>. When <paramref name="host"/> is an IPv4 literal and
        /// that connect fails because the host has no IPv4 route, discovers the NAT64 prefixes and
        /// connects to the synthesized IPv6 addresses instead (every prefix that may carry the literal,
        /// in discovery order; see <see cref="IsSynthesisAllowed(Nat64Prefix, IPAddress)"/>). Without such a prefix the
        /// original failure is rethrown unchanged.
        /// </summary>
        /// <remarks>
        /// With a <paramref name="cache"/> (#818) a literal it knows to have no IPv4 route goes to the
        /// synthesized addresses at once, and another literal reuses the cached prefixes instead of a lookup.
        /// Any failure of a connect through the cache drops the entry. A <see cref="SocketException"/> then
        /// continues as without the cache, from the direct address. Any other failure is rethrown: the connect
        /// deadline is spent, or the caller cancelled.
        /// </remarks>
        internal static async Task<Socket> ConnectWithLiteralFallbackAsync(
            string host,
            IPAddress[] resolved,
            Func<IPAddress[], Task<Socket>> connect,
            Func<string, Task<IPAddress[]>> resolve,
            CancellationToken ct,
            Nat64PrefixCache cache = null)
        {
            if (connect == null) throw new ArgumentNullException(nameof(connect));

            if (!TryParseIpv4Literal(host, out var literal))
                return await connect(resolved).ConfigureAwait(false);

            // The attempt through the cache that failed in this dial, if any.
            IPAddress[] failedCandidates = null;
            ExceptionDispatchInfo cachedFailure = null;

            if (cache != null)
            {
                var entry = cache.Find(literal, out var noIpv4Route);
                if (noIpv4Route)
                {
                    var candidates = SynthesizeAllowed(entry.Prefixes, literal);
                    try
                    {
                        return await connect(candidates).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        cache.Drop(entry);
                        if (!(ex is SocketException) || ct.IsCancellationRequested)
                            throw;
                        failedCandidates = candidates;
                        cachedFailure = ExceptionDispatchInfo.Capture(ex);
                    }
                }
            }

            try
            {
                return await connect(resolved).ConfigureAwait(false);
            }
            catch (SocketException ex) when (IsNoIpv4RouteError(ex.SocketErrorCode) && !ct.IsCancellationRequested)
            {
                // Link-local, multicast and broadcast literals are never synthesized under any prefix,
                // so the ipv4only.arpa query is skipped for them.
                if (IsNeverSynthesized(literal.GetAddressBytes()))
                    throw;

                // Prefixes another literal discovered: no lookup, unless they do not work for this one.
                if (cache != null && cachedFailure == null)
                {
                    var entry = cache.Find(literal, out _);
                    var candidates = entry != null ? SynthesizeAllowed(entry.Prefixes, literal) : Array.Empty<IPAddress>();
                    if (candidates.Length > 0)
                    {
                        try
                        {
                            var socket = await connect(candidates).ConfigureAwait(false);
                            cache.RememberRoute(entry, literal);
                            return socket;
                        }
                        catch (Exception cachedEx)
                        {
                            cache.Drop(entry);
                            if (!(cachedEx is SocketException) || ct.IsCancellationRequested)
                                throw;
                            failedCandidates = candidates;
                            cachedFailure = ExceptionDispatchInfo.Capture(cachedEx);
                        }
                    }
                }

                var prefixes = (await DiscoverPrefixesAsync(resolve, ct).ConfigureAwait(false)).ToArray();
                var synthesized = SynthesizeAllowed(prefixes, literal);
                if (synthesized.Length == 0)
                    throw;

                // The network did not change: these addresses just failed, so their error is the result.
                if (cachedFailure != null && SameAddresses(failedCandidates, synthesized))
                    cachedFailure.Throw();

                var connected = await connect(synthesized).ConfigureAwait(false);
                cache?.Remember(prefixes, literal);
                return connected;
            }
        }

        // The addresses of literal under every prefix that may carry it, in prefix order.
        private static IPAddress[] SynthesizeAllowed(Nat64Prefix[] prefixes, IPAddress literal)
        {
            var literalBytes = literal.GetAddressBytes();
            var synthesized = new List<IPAddress>(prefixes.Length);
            for (int i = 0; i < prefixes.Length; i++)
            {
                if (IsSynthesisAllowedCore(prefixes[i], literalBytes))
                    synthesized.Add(Synthesize(prefixes[i], literal));
            }

            return synthesized.ToArray();
        }

        // Order-insensitive (a resolver may rotate its answers); neither list holds duplicates.
        private static bool SameAddresses(IPAddress[] left, IPAddress[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (Array.IndexOf(right, left[i]) < 0)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// True when <paramref name="ipv4"/> may be represented under <paramref name="prefix"/>.
        /// Link-local (169.254/16), multicast (224/4) and the limited broadcast address never are:
        /// they are scoped to the local IPv4 link, which a translator cannot reach. Under the
        /// Well-Known Prefix 64:ff9b::/96 every non-global address is also refused (RFC 6052
        /// section 3.1: the WKP MUST NOT represent non-global IPv4 addresses): the blocks the IANA
        /// IPv4 special-purpose registry (RFC 6890) marks "Globally Reachable = False", namely 0/8,
        /// 10/8, 100.64/10, 127/8, 172.16/12, 192.0.0/24 (except the global 192.0.0.9 and
        /// 192.0.0.10), 192.0.2/24, 192.168/16, 198.18/15, 198.51.100/24, 203.0.113/24 and 240/4.
        /// A Network-Specific Prefix may carry those ranges.
        /// </summary>
        internal static bool IsSynthesisAllowed(Nat64Prefix prefix, IPAddress ipv4)
        {
            if (ipv4 == null) throw new ArgumentNullException(nameof(ipv4));
            if (ipv4.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("An IPv4 address is required.", nameof(ipv4));
            return IsSynthesisAllowedCore(prefix, ipv4.GetAddressBytes());
        }

        private static bool IsSynthesisAllowedCore(Nat64Prefix prefix, byte[] v4)
        {
            if (IsNeverSynthesized(v4))
                return false;
            return !IsWellKnownPrefix(prefix) || !IsNonGlobal(v4);
        }

        // 169.254.0.0/16 link-local (RFC 3927), 224.0.0.0/4 multicast (RFC 5771),
        // 255.255.255.255 limited broadcast (RFC 919).
        private static bool IsNeverSynthesized(byte[] v4) =>
            (v4[0] == 169 && v4[1] == 254)
            || (v4[0] & 0xF0) == 224
            || (v4[0] == 255 && v4[1] == 255 && v4[2] == 255 && v4[3] == 255);

        // Non-global ranges the Well-Known Prefix must not carry (RFC 6052 section 3.1): the IANA
        // IPv4 special-purpose registry (RFC 6890) entries with "Globally Reachable = False".
        // The link-scoped blocks of IsNeverSynthesized are checked before this table.
        private static readonly Ipv4Block[] s_nonGlobalBlocks =
        {
            new Ipv4Block(0x00000000u, 8),  // 0.0.0.0/8 "this network" (RFC 791)
            new Ipv4Block(0x0A000000u, 8),  // 10.0.0.0/8 private (RFC 1918)
            new Ipv4Block(0x64400000u, 10), // 100.64.0.0/10 shared address space (RFC 6598)
            new Ipv4Block(0x7F000000u, 8),  // 127.0.0.0/8 loopback (RFC 1122)
            new Ipv4Block(0xAC100000u, 12), // 172.16.0.0/12 private (RFC 1918)
            new Ipv4Block(0xC0000000u, 24), // 192.0.0.0/24 IETF protocol assignments (RFC 6890)
            new Ipv4Block(0xC0000200u, 24), // 192.0.2.0/24 TEST-NET-1 (RFC 5737)
            new Ipv4Block(0xC0A80000u, 16), // 192.168.0.0/16 private (RFC 1918)
            new Ipv4Block(0xC6120000u, 15), // 198.18.0.0/15 benchmarking (RFC 2544)
            new Ipv4Block(0xC6336400u, 24), // 198.51.100.0/24 TEST-NET-2 (RFC 5737)
            new Ipv4Block(0xCB007100u, 24), // 203.0.113.0/24 TEST-NET-3 (RFC 5737)
            new Ipv4Block(0xF0000000u, 4),  // 240.0.0.0/4 reserved (RFC 1112)
        };

        private static bool IsNonGlobal(byte[] v4)
        {
            uint address = ((uint)v4[0] << 24) | ((uint)v4[1] << 16) | ((uint)v4[2] << 8) | v4[3];

            // 192.0.0.9/32 (PCP anycast, RFC 7723) and 192.0.0.10/32 (TURN anycast, RFC 8155) are
            // globally reachable inside 192.0.0.0/24.
            if (address == 0xC0000009u || address == 0xC000000Au)
                return false;

            for (int i = 0; i < s_nonGlobalBlocks.Length; i++)
            {
                if (s_nonGlobalBlocks[i].Contains(address))
                    return true;
            }

            return false;
        }

        private readonly struct Ipv4Block
        {
            private readonly uint _network;
            private readonly uint _mask;

            public Ipv4Block(uint network, int prefixLength)
            {
                _mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
                _network = network & _mask;
            }

            public bool Contains(uint address) => (address & _mask) == _network;
        }

        // 64:ff9b::/96 (RFC 6052 section 2.1). 64:ff9b:1::/48 (RFC 8215) is a Network-Specific Prefix.
        private static bool IsWellKnownPrefix(Nat64Prefix prefix)
        {
            var bytes = prefix.PrefixBytes;
            if (prefix.Length != 96 || bytes == null || bytes.Length != 16)
                return false;
            if (bytes[0] != 0x00 || bytes[1] != 0x64 || bytes[2] != 0xFF || bytes[3] != 0x9B)
                return false;
            for (int i = 4; i < 12; i++)
            {
                if (bytes[i] != 0)
                    return false;
            }

            return true;
        }

        /// <summary>True when <paramref name="host"/> is an IPv4 address literal.</summary>
        internal static bool TryParseIpv4Literal(string host, out IPAddress address)
        {
            address = null;
            if (string.IsNullOrEmpty(host) || !IPAddress.TryParse(host, out var parsed))
                return false;
            if (parsed.AddressFamily != AddressFamily.InterNetwork)
                return false;
            address = parsed;
            return true;
        }

        /// <summary>
        /// Connect errors that mean "no IPv4 path from this host" (an IPv6-only network) rather
        /// than "the peer refused or did not answer". A raw errno (IL2CPP on Android and iOS reports
        /// ENETUNREACH and EHOSTUNREACH unmapped, #1290) is normalized first.
        /// </summary>
        internal static bool IsNoIpv4RouteError(SocketError error) =>
            IsNoIpv4RouteError(error, SocketErrorNormalizer.CurrentTable);

        /// <summary><see cref="IsNoIpv4RouteError(SocketError)"/> with a raw errno read in <paramref name="table"/>.</summary>
        internal static bool IsNoIpv4RouteError(SocketError error, SocketErrorNormalizer.ErrnoTable table)
        {
            switch (SocketErrorNormalizer.Normalize(error, table))
            {
                case SocketError.NetworkUnreachable:
                case SocketError.HostUnreachable:
                case SocketError.AddressFamilyNotSupported:
                case SocketError.AddressNotAvailable:
                    return true;
                default:
                    return false;
            }
        }

        private static bool Matches(byte[] address, int[] octets, byte[] ipv4)
        {
            for (int i = 0; i < 4; i++)
            {
                if (address[octets[i]] != ipv4[i])
                    return false;
            }

            return true;
        }
    }
}
