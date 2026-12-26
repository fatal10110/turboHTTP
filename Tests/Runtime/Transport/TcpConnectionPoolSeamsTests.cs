using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #1958: one internal constructor takes the pool's test seams next to the public arguments, so any
    /// combination of them can be set, and a seam that is not set keeps the public default.
    /// </summary>
    [TestFixture]
    public class TcpConnectionPoolSeamsTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [Test]
        public void EveryCombinationOfSeams_IsApplied_AndTheRestKeepsTheDefault(
            [Values] bool dns, [Values] bool tls, [Values] bool cap)
        {
            var addresses = new[] { IPAddress.Loopback };
            var provider = new StubTlsProvider();
            TlsBackend? requested = null;
            Func<string, Task<IPAddress[]>> resolve = _ => Task.FromResult(addresses);
            Func<TlsBackend, ITlsProvider> selectProvider = backend =>
            {
                requested = backend;
                return provider;
            };
            using var pool = new TcpConnectionPool(
                new TcpConnectionPoolSeams(
                    dnsResolver: dns ? resolve : null,
                    tlsProviderResolver: tls ? selectProvider : null,
                    maxConnectionsPerProxy: cap ? 3 : (int?)null),
                maxConnectionsPerHost: 40,
                tlsBackend: TlsBackend.SslStream);

            // Without a cap: the public rule, max(32, maxConnectionsPerHost).
            Assert.AreEqual(cap ? 3 : 40, pool.MaxConnectionsPerProxy);

            if (tls)
            {
                Assert.AreSame(provider, pool.ResolveTlsProvider());
                Assert.AreEqual(TlsBackend.SslStream, requested);
            }
            else
            {
                Assert.IsNull(Field(pool, "_tlsProviderResolver"), "the TLS provider comes from TlsProviderSelector");
            }

            if (dns)
            {
                AssertAsync.Run(async () =>
                    Assert.AreSame(addresses, await pool.ResolveDnsAsync("seams.test", CancellationToken.None)), Guard);
            }
            else
            {
                Assert.IsNull(Field(pool, "_dnsResolver"), "addresses come from Dns.GetHostAddressesAsync");
            }
        }

        [Test]
        public void NullSeams_AreThePublicDefaults()
        {
            using var viaNull = new TcpConnectionPool((TcpConnectionPoolSeams)null);
            using var viaPublic = new TcpConnectionPool();

            foreach (var pool in new[] { viaNull, viaPublic })
            {
                Assert.AreEqual(TcpConnectionPool.DefaultMaxConnectionsPerProxy, pool.MaxConnectionsPerProxy);
                Assert.IsNull(Field(pool, "_tlsProviderResolver"));
                Assert.IsNull(Field(pool, "_dnsResolver"));
            }
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void ProxyCap_NotPositive_Throws(int cap)
        {
            var ex = Assert.Throws<ArgumentOutOfRangeException>(
                () => new TcpConnectionPoolSeams(maxConnectionsPerProxy: cap));
            Assert.AreEqual("maxConnectionsPerProxy", ex.ParamName);
        }

        private static object Field(TcpConnectionPool pool, string name) =>
            typeof(TcpConnectionPool).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pool);

        private sealed class StubTlsProvider : ITlsProvider
        {
            public string ProviderName => "Stub";

            public bool IsAlpnSupported() => false;

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct) =>
                throw new NotSupportedException();
        }
    }
}
