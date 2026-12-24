using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Connection;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #818: which addresses a dial to an IPv4 literal tries, in order, with a warm
    /// <see cref="Nat64PrefixCache"/>: per-literal route memory, stale prefixes, failures and expiry.
    /// </summary>
    [TestFixture]
    public sealed class Nat64PrefixCacheTests
    {
        private const string A = "8.8.8.8";
        private const string B = "1.1.1.1";
        private const string SynthesizedA = "64:ff9b::808:808";
        private const string SynthesizedB = "64:ff9b::101:101";
        private const string WellKnownAnswer = "64:ff9b::c000:aa";
        private const string OtherAnswer = "2001:db8:c000:aa::";

        [Test]
        public void AnotherLiteral_ReusesThePrefixesButTriesItsOwnRouteFirst()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                await network.DialAsync(B);
                await network.DialAsync(B);
                await network.DialAsync(A);

                network.AssertAttempts(A, SynthesizedA, B, SynthesizedB, SynthesizedB, SynthesizedA);
                Assert.AreEqual(1, network.Lookups);
            });
        }

        // An unreachable host proves nothing about the others: a LAN literal must not go to the NAT64.
        [Test]
        public void RoutableLiteral_StaysDirectWhileAnotherHasNoRoute()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                network.Fail.Remove(B);
                await network.DialAsync(B);

                network.AssertAttempts(A, SynthesizedA, B);
            });
        }

        [Test]
        public void MovedToAnIpv4Network_FallsBackToTheDirectAddressAndDropsTheEntry()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                network.Fail.Remove(A);
                network.Fail[SynthesizedA] = NoRoute();
                await network.DialAsync(A);
                await network.DialAsync(A);

                network.AssertAttempts(A, SynthesizedA, SynthesizedA, A, A);
                Assert.AreEqual(1, network.Lookups);
            });
        }

        [Test]
        public void MovedToAnotherNat64Network_DiscoversTheNewPrefix([Values(A, B)] string literal)
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                network.Fail[SynthesizedA] = NoRoute();
                network.Fail[SynthesizedB] = NoRoute();
                network.PrefixAnswer = OtherAnswer;
                network.Attempts.Clear();
                await network.DialAsync(literal);

                Assert.AreEqual(2, network.Lookups);
                Assert.AreEqual(1, network.Attempts.Count(a => a.StartsWith("2001:db8:", StringComparison.Ordinal)));

                network.Attempts.Clear();
                await network.DialAsync(literal);
                Assert.AreEqual(1, network.Attempts.Count);
                Assert.AreEqual(2, network.Lookups);
            });
        }

        // The peer refuses through a valid NAT64: the same error as without the cache, tried once.
        [Test]
        public void RefusingPeer_SurfacesTheSynthesizedErrorWithoutRepeatingTheAttempt()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                network.Fail[SynthesizedA] = new SocketException((int)SocketError.ConnectionRefused);
                network.Attempts.Clear();

                var ex = AssertAsync.ThrowsAsync<SocketException>(() => network.DialAsync(A));

                Assert.AreEqual(SocketError.ConnectionRefused, SocketErrorNormalizer.Normalize(ex));
                network.AssertAttempts(SynthesizedA, A);
                Assert.AreEqual(2, network.Lookups);
                await Task.CompletedTask;
            });
        }

        // The deadline is spent: no second connect window in this dial, and the next one starts direct.
        [Test]
        public void DeadlineOnTheCachedPath_SurfacesAndDropsTheEntry()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                network.Fail[SynthesizedA] = new UHttpException(new UHttpError(UHttpErrorType.Timeout, "deadline"));
                network.Attempts.Clear();

                var ex = AssertAsync.ThrowsAsync<UHttpException>(() => network.DialAsync(A));
                Assert.AreEqual(UHttpErrorType.Timeout, ex.HttpError.Type);
                network.AssertAttempts(SynthesizedA);

                network.Fail.Remove(A);
                await network.DialAsync(A);
                network.AssertAttempts(SynthesizedA, A);
            });
        }

        // A request timeout shorter than the connect deadline must not keep a dead path cached.
        [Test]
        public void CancelledCachedDial_DropsTheEntryAndTriesNothingElse()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                using var cts = new CancellationTokenSource();
                network.Fail[SynthesizedA] = new SocketException((int)SocketError.OperationAborted);
                network.OnAttempt = _ => cts.Cancel();
                network.Attempts.Clear();

                AssertAsync.ThrowsAsync<SocketException>(() => network.DialAsync(A, cts.Token));
                network.AssertAttempts(SynthesizedA);

                network.OnAttempt = null;
                network.Fail.Remove(A);
                await network.DialAsync(A);
                network.AssertAttempts(SynthesizedA, A);
            });
        }

        [Test]
        public void FailedSynthesizedConnect_IsNeverCached()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                network.Fail[SynthesizedA] = new SocketException((int)SocketError.ConnectionRefused);
                AssertAsync.ThrowsAsync<SocketException>(() => network.DialAsync(A));
                network.Fail.Remove(SynthesizedA);
                await network.DialAsync(A);

                network.AssertAttempts(A, SynthesizedA, A, SynthesizedA);
                Assert.AreEqual(2, network.Lookups);
            });
        }

        [Test]
        public void Entry_LivesForItsLifetimeOnlyAndIsNotExtendedByUse()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                network.Now += Nat64PrefixCache.Lifetime - TimeSpan.FromTicks(1);
                await network.DialAsync(A);
                await network.DialAsync(B);
                Assert.AreEqual(1, network.Lookups);

                network.Now += TimeSpan.FromTicks(1);
                network.Attempts.Clear();
                await network.DialAsync(A);
                network.AssertAttempts(A, SynthesizedA);
                Assert.AreEqual(2, network.Lookups);

                // A clock set back must not extend the entry.
                network.Now -= TimeSpan.FromHours(1);
                await network.DialAsync(A);
                Assert.AreEqual(3, network.Lookups);
            });
        }

        // Another literal connecting through the entry while it expires must not start a new lifetime.
        [Test]
        public void EntryExpiringDuringAReusingConnect_IsNotRenewed()
        {
            AssertAsync.Run(async () =>
            {
                var network = new FakeNetwork();
                await network.DialAsync(A);
                network.OnAttempt = _ => network.Now += Nat64PrefixCache.Lifetime / 2;
                await network.DialAsync(B);
                network.OnAttempt = null;
                Assert.AreEqual(1, network.Lookups);

                await network.DialAsync(B);
                Assert.AreEqual(2, network.Lookups);
            });
        }

        [Test]
        public void LateFailure_DoesNotDropANewerEntry()
        {
            var cache = new Nat64PrefixCache(() => DateTime.UnixEpoch);
            var literal = IPAddress.Parse(A);
            var old = new[] { Prefix("64:ff9b::", 96) };
            var current = new[] { Prefix("2001:db8::", 32) };

            cache.Remember(old, literal);
            var stale = cache.Find(literal, out _);
            cache.Remember(current, literal);
            cache.Drop(stale);

            var entry = cache.Find(literal, out var noIpv4Route);
            Assert.IsNotNull(entry);
            Assert.IsTrue(noIpv4Route);
            CollectionAssert.AreEqual(current, entry.Prefixes);
        }

        [Test]
        public void RememberedLiterals_AreBounded()
        {
            var cache = new Nat64PrefixCache(() => DateTime.UnixEpoch);
            var prefixes = new[] { Prefix("64:ff9b::", 96) };
            for (int i = 0; i <= Nat64PrefixCache.MaxLiterals; i++)
                cache.Remember(prefixes, new IPAddress(new byte[] { 8, 8, 8, (byte)i }));

            cache.Find(new IPAddress(new byte[] { 8, 8, 8, (byte)(Nat64PrefixCache.MaxLiterals - 1) }), out var last);
            var entry = cache.Find(new IPAddress(new byte[] { 8, 8, 8, (byte)Nat64PrefixCache.MaxLiterals }), out var over);

            Assert.IsTrue(last);
            Assert.IsFalse(over, "A literal past the bound is tried directly first.");
            Assert.IsNotNull(entry, "The prefixes still serve it.");
        }

        private static Nat64AddressSynthesizer.Nat64Prefix Prefix(string address, int length) =>
            new Nat64AddressSynthesizer.Nat64Prefix(IPAddress.Parse(address).GetAddressBytes(), length);

        private static SocketException NoRoute() => new SocketException((int)SocketError.NetworkUnreachable);

        /// <summary>Addresses in <see cref="Fail"/> fail to connect; the others "connect" without a socket.</summary>
        private sealed class FakeNetwork
        {
            private readonly Nat64PrefixCache _cache;

            public FakeNetwork() => _cache = new Nat64PrefixCache(() => Now);

            public DateTime Now { get; set; } = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            public string PrefixAnswer { get; set; } = WellKnownAnswer;
            public Action<string> OnAttempt { get; set; }
            public int Lookups { get; private set; }
            public List<string> Attempts { get; } = new List<string>();
            public Dictionary<string, Exception> Fail { get; } = new Dictionary<string, Exception>
            {
                [A] = NoRoute(),
                [B] = NoRoute(),
            };

            public async Task DialAsync(string literal, CancellationToken ct = default)
            {
                using var _ = await Nat64AddressSynthesizer.ConnectWithLiteralFallbackAsync(
                    literal, new[] { IPAddress.Parse(literal) }, Connect, Resolve, ct, _cache);
            }

            public void AssertAttempts(params string[] expected) =>
                CollectionAssert.AreEqual(expected.Select(Normalize), Attempts);

            private Task<Socket> Connect(IPAddress[] candidates)
            {
                var address = candidates.Single().ToString();
                Attempts.Add(address);
                OnAttempt?.Invoke(address);
                foreach (var failure in Fail)
                {
                    if (Normalize(failure.Key) == address)
                        return Task.FromException<Socket>(failure.Value);
                }

                return Task.FromResult<Socket>(null);
            }

            private Task<IPAddress[]> Resolve(string name)
            {
                Assert.AreEqual(Nat64AddressSynthesizer.WellKnownName, name);
                Lookups++;
                return Task.FromResult(new[] { IPAddress.Parse(PrefixAnswer) });
            }

            private static string Normalize(string address) => IPAddress.Parse(address).ToString();
        }
    }
}
