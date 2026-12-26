using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Connection;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #818 through the pool: dials to an IPv4 literal on a simulated IPv6-only NAT64 network. The dialer and
    /// the resolver are test seams; behaviour on a real NAT64 network is needs-device-validation (#1283).
    /// </summary>
    [TestFixture]
    public sealed class Nat64PoolCacheTests
    {
        private const string Literal = "8.8.8.8";
        private static readonly IPAddress Synthesized = IPAddress.Parse("64:ff9b::808:808");

        [Test]
        public void LaterDialsToALiteral_SkipThePrefixLookupAndTheDirectAttempt()
        {
            const int dials = 10;
            AssertAsync.Run(async () =>
            {
                using var network = new Nat64Network();
                using var pool = network.CreatePool();

                for (int i = 0; i < dials; i++)
                    await network.DialAsync(pool);

                // Without the cache: 10 lookups, 10 direct attempts, 10 synthesized attempts.
                Assert.AreEqual(1, network.PrefixLookups, "ipv4only.arpa lookups");
                Assert.AreEqual(1, network.DirectAttempts, "direct IPv4 attempts");
                Assert.AreEqual(dials, network.SynthesizedAttempts, "synthesized attempts");
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void EachPool_HasItsOwnCache()
        {
            AssertAsync.Run(async () =>
            {
                using var network = new Nat64Network();
                using var first = network.CreatePool();
                using var second = network.CreatePool();

                await network.DialAsync(first);
                await network.DialAsync(second);

                Assert.AreEqual(2, network.PrefixLookups);
                Assert.AreEqual(2, network.DirectAttempts);
            }, TimeSpan.FromSeconds(30));
        }

        [Test]
        public void ExpiredCache_IsDiscoveredAgain()
        {
            AssertAsync.Run(async () =>
            {
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                using var network = new Nat64Network();
                using var pool = network.CreatePool();
                pool.Nat64Cache = new Nat64PrefixCache(() => now);

                await network.DialAsync(pool);
                now += Nat64PrefixCache.Lifetime;
                await network.DialAsync(pool);

                Assert.AreEqual(2, network.PrefixLookups);
                Assert.AreEqual(2, network.DirectAttempts);
            }, TimeSpan.FromSeconds(30));
        }

        /// <summary>IPv4 is unroutable; the synthesized address reaches a loopback listener.</summary>
        private sealed class Nat64Network : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private int _prefixLookups;
            private int _directAttempts;
            private int _synthesizedAttempts;

            public Nat64Network() => _listener.Start();

            public int PrefixLookups => Volatile.Read(ref _prefixLookups);
            public int DirectAttempts => Volatile.Read(ref _directAttempts);
            public int SynthesizedAttempts => Volatile.Read(ref _synthesizedAttempts);

            public TcpConnectionPool CreatePool() =>
                new TcpConnectionPool(
                    new TcpConnectionPoolSeams(dnsResolver: Resolve), dnsTimeout: TimeSpan.FromSeconds(30))
                {
                    SocketConnectHook = ConnectAsync
                };

            public async Task DialAsync(TcpConnectionPool pool)
            {
                using var lease = await pool.GetNewConnectionAsync(Literal, 80, secure: false, CancellationToken.None);
                Assert.AreEqual(Literal, lease.Connection.Host, "The connection keeps the caller's host.");
            }

            public void Dispose() => _listener.Stop();

            private Task<IPAddress[]> Resolve(string host)
            {
                if (host != Nat64AddressSynthesizer.WellKnownName)
                    return Task.FromResult(new[] { IPAddress.Parse(host) });
                Interlocked.Increment(ref _prefixLookups);
                return Task.FromResult(new[] { IPAddress.Parse("64:ff9b::c000:aa") });
            }

            private async Task<Socket> ConnectAsync(IPAddress address, int port, CancellationToken ct)
            {
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    Interlocked.Increment(ref _directAttempts);
                    throw new SocketException((int)SocketError.NetworkUnreachable);
                }

                Assert.AreEqual(Synthesized, address);
                Interlocked.Increment(ref _synthesizedAttempts);
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(_listener.LocalEndpoint);
                    return socket;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }
    }
}
