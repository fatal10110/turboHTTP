using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Connection;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// Address-scope limits of the IPv4-literal NAT64 fallback (#817, RFC 6052 section 3.1).
    /// Logic only: behaviour on a real NAT64 network is needs-device-validation (#1283).
    /// </summary>
    [TestFixture]
    public class Nat64AddressSynthesizerScopeTests
    {
        private const string WellKnownAnswer = "64:ff9b::c000:aa";       // 64:ff9b::/96
        private const string NetworkSpecificAnswer = "2001:db8:c000:aa::"; // 2001:db8::/32

        // Non-global literals: never under 64:ff9b::/96.
        [TestCase("0.0.0.1")]
        [TestCase("10.0.0.1")]
        [TestCase("100.64.0.1")]
        [TestCase("100.127.255.254")]
        [TestCase("127.0.0.1")]
        [TestCase("172.16.0.1")]
        [TestCase("172.31.255.254")]
        [TestCase("192.168.1.20")]
        [TestCase("192.0.0.1")]
        [TestCase("192.0.0.170")]
        [TestCase("192.0.0.255")]
        [TestCase("192.0.2.33")]
        [TestCase("198.18.0.1")]
        [TestCase("198.19.255.254")]
        [TestCase("198.51.100.7")]
        [TestCase("203.0.113.9")]
        [TestCase("240.0.0.1")]
        [TestCase("254.255.255.254")]
        [TestCase("169.254.1.1")]
        [TestCase("224.0.0.1")]
        [TestCase("239.255.255.250")]
        [TestCase("255.255.255.255")]
        public void WellKnownPrefix_NonGlobalLiteral_RethrowsOriginalFailure(string literal)
        {
            AssertRethrowsWithoutSynthesis(literal, WellKnownAnswer, expectedResolverCalls: -1);
        }

        // Link-local, multicast and broadcast: never under any prefix, and no ipv4only.arpa query.
        [TestCase("169.254.1.1")]
        [TestCase("224.0.0.1")]
        [TestCase("239.255.255.250")]
        [TestCase("255.255.255.255")]
        public void NetworkSpecificPrefix_LinkScopedLiteral_RethrowsWithoutPrefixQuery(string literal)
        {
            AssertRethrowsWithoutSynthesis(literal, NetworkSpecificAnswer, expectedResolverCalls: 0);
        }

        // Range edges just outside the refused blocks still synthesize under the Well-Known Prefix.
        [TestCase("192.0.0.9")]
        [TestCase("192.0.0.10")]
        [TestCase("192.0.1.1")]
        [TestCase("192.0.3.0")]
        [TestCase("198.17.255.255")]
        [TestCase("198.20.0.0")]
        [TestCase("198.51.99.255")]
        [TestCase("203.0.114.0")]
        [TestCase("100.63.255.255")]
        [TestCase("100.128.0.1")]
        [TestCase("172.15.255.255")]
        [TestCase("172.32.0.1")]
        [TestCase("169.253.0.1")]
        [TestCase("223.255.255.255")]
        [TestCase("1.1.1.1")]
        public void WellKnownPrefix_GlobalLiteral_ConnectsThroughSynthesizedAddress(string literal)
        {
            var connected = ConnectThroughFallback(literal, WellKnownAnswer);

            Assert.AreEqual(IPAddress.Parse("64:ff9b::" + literal), connected);
        }

        // RFC 6052 section 3.1 restricts only the Well-Known Prefix: a Network-Specific Prefix may
        // carry private, shared, documentation, benchmarking and reserved IPv4 space.
        [TestCase("10.0.0.1", "2001:db8:a00:1::")]
        [TestCase("192.0.2.33", "2001:db8:c000:221::")]
        [TestCase("198.18.0.1", "2001:db8:c612:1::")]
        [TestCase("240.0.0.1", "2001:db8:f000:1::")]
        [TestCase("192.168.1.20", "2001:db8:c0a8:114::")]
        [TestCase("100.64.0.1", "2001:db8:6440:1::")]
        public void NetworkSpecificPrefix_PrivateLiteral_ConnectsThroughSynthesizedAddress(string literal, string expected)
        {
            var connected = ConnectThroughFallback(literal, NetworkSpecificAnswer);

            Assert.AreEqual(IPAddress.Parse(expected), connected);
        }

        [Test]
        public void MixedPrefixes_PrivateLiteral_SkipsOnlyWellKnownPrefix()
        {
            var attempts = new List<IPAddress[]>();
            AssertAsync.Run(async () =>
            {
                using var _ = await Nat64AddressSynthesizer.ConnectWithLiteralFallbackAsync(
                    "10.1.2.3",
                    new[] { IPAddress.Parse("10.1.2.3") },
                    candidates => Connect(candidates, attempts),
                    _ => Task.FromResult(new[] { IPAddress.Parse(WellKnownAnswer), IPAddress.Parse(NetworkSpecificAnswer) }),
                    CancellationToken.None);
            });

            Assert.AreEqual(2, attempts.Count);
            CollectionAssert.AreEqual(new[] { IPAddress.Parse("2001:db8:a01:203::") }, attempts[1]);
        }

        [TestCase("64:ff9b::", 96, "10.0.0.1", false)]
        [TestCase("64:ff9b::", 96, "8.8.8.8", true)]
        [TestCase("64:ff9b::", 96, "192.0.2.33", false)]
        [TestCase("64:ff9b::", 96, "192.0.0.9", true)]
        [TestCase("64:ff9b::", 96, "203.0.113.1", false)]
        [TestCase("64:ff9b:1::", 48, "240.0.0.1", true)]
        [TestCase("64:ff9b:1::", 48, "10.0.0.1", true)]   // RFC 8215 local-use prefix is network-specific
        [TestCase("64:ff9b:1::", 48, "169.254.0.1", false)]
        [TestCase("2001:db8:122:344::", 96, "127.0.0.1", true)]
        [TestCase("2001:db8:122:344::", 96, "224.0.0.251", false)]
        public void IsSynthesisAllowed_FollowsPrefixScope(string prefix, int length, string ipv4, bool expected)
        {
            var nat64 = new Nat64AddressSynthesizer.Nat64Prefix(IPAddress.Parse(prefix).GetAddressBytes(), length);

            Assert.AreEqual(expected, Nat64AddressSynthesizer.IsSynthesisAllowed(nat64, IPAddress.Parse(ipv4)));
        }

        private static void AssertRethrowsWithoutSynthesis(string literal, string prefixAnswer, int expectedResolverCalls)
        {
            var attempts = new List<IPAddress[]>();
            int resolverCalls = 0;
            var ex = AssertAsync.ThrowsAsync<SocketException>(async () =>
            {
                using var _ = await Nat64AddressSynthesizer.ConnectWithLiteralFallbackAsync(
                    literal,
                    new[] { IPAddress.Parse(literal) },
                    candidates => Connect(candidates, attempts),
                    _ =>
                    {
                        resolverCalls++;
                        return Task.FromResult(new[] { IPAddress.Parse(prefixAnswer) });
                    },
                    CancellationToken.None);
            });

            Assert.AreEqual(SocketError.NetworkUnreachable, SocketErrorNormalizer.Normalize(ex));
            Assert.AreEqual(1, attempts.Count, "only the original IPv4 connect may run");
            Assert.AreEqual(IPAddress.Parse(literal), attempts[0][0]);
            if (expectedResolverCalls >= 0)
                Assert.AreEqual(expectedResolverCalls, resolverCalls);
        }

        private static IPAddress ConnectThroughFallback(string literal, string prefixAnswer)
        {
            var attempts = new List<IPAddress[]>();
            AssertAsync.Run(async () =>
            {
                using var _ = await Nat64AddressSynthesizer.ConnectWithLiteralFallbackAsync(
                    literal,
                    new[] { IPAddress.Parse(literal) },
                    candidates => Connect(candidates, attempts),
                    _ => Task.FromResult(new[] { IPAddress.Parse(prefixAnswer) }),
                    CancellationToken.None);
            });

            Assert.AreEqual(2, attempts.Count);
            Assert.AreEqual(1, attempts[1].Length);
            return attempts[1][0];
        }

        // IPv4 candidates fail as on an IPv6-only network; synthesized IPv6 candidates "connect"
        // without creating a socket (no network I/O, no IPv6 stack needed on the test host).
        private static Task<Socket> Connect(IPAddress[] candidates, List<IPAddress[]> attempts)
        {
            attempts.Add(candidates);
            if (candidates[0].AddressFamily == AddressFamily.InterNetwork)
                throw new SocketException((int)SocketError.NetworkUnreachable);
            return Task.FromResult<Socket>(null);
        }
    }
}
