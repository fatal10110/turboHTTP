using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #851: a connection acquired under a pool key override (a CONNECT tunnel) counts its per-host permit
    /// under that key (origin x proxy), and the proxy endpoint has its own, larger cap. Direct connections
    /// keep the per-host cap. All tunnels here dial one loopback listener that stands in for the proxy.
    /// </summary>
    [TestFixture]
    public sealed class ProxyPermitScopeTests
    {
        private static string TunnelKey(int proxyPort, string origin) =>
            ProxyConnector.BuildConnectTunnelPoolKey("127.0.0.1", proxyPort, origin, 443);

        private static ValueTask<ConnectionLease> AcquireTunnel(
            TcpConnectionPool pool, int proxyPort, string origin, CancellationToken ct = default)
        {
            return pool.GetConnectionAsync("127.0.0.1", proxyPort, false, TunnelKey(proxyPort, origin), ct);
        }

        [Test]
        public void TunnelsToDifferentOrigins_DoNotShareThePerHostPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ListeningServer();
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);

                using var first = await AcquireTunnel(pool, proxy.Port, "a.example");
                var second = AcquireTunnel(pool, proxy.Port, "b.example");

                Assert.AreEqual(0, pool.PermitWaiterCount,
                    "A tunnel to another origin waited for the first origin's per-host permit.");
                using var lease = await second;
                Assert.IsNotNull(lease.Connection);
            });
        }

        [Test]
        public void TunnelsToTheSameOrigin_KeepThePerHostCap()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ListeningServer();
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);

                using var first = await AcquireTunnel(pool, proxy.Port, "a.example");
                var second = AcquireTunnel(pool, proxy.Port, "a.example");

                Assert.AreEqual(1, pool.PermitWaiterCount, "A second tunnel to the same origin did not wait.");
                Assert.IsFalse(second.IsCompleted);

                first.Dispose();
                using var lease = await second;
                Assert.IsNotNull(lease.Connection);
            });
        }

        [Test]
        public void ProxyEndpointCap_BoundsTunnelsAcrossOrigins()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ListeningServer();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(maxConnectionsPerProxy: 2), maxConnectionsPerHost: 1);

                using var a = await AcquireTunnel(pool, proxy.Port, "a.example");
                var pendingB = AcquireTunnel(pool, proxy.Port, "b.example");
                // Asserted before the await, so a shared per-host permit fails here instead of hanging.
                Assert.AreEqual(0, pool.PermitWaiterCount, "A second origin waited below the proxy endpoint cap.");
                using var b = await pendingB;
                var c = AcquireTunnel(pool, proxy.Port, "c.example");

                Assert.AreEqual(1, pool.PermitWaiterCount, "A third tunnel exceeded the proxy endpoint cap of 2.");
                Assert.IsFalse(c.IsCompleted);

                a.Dispose();
                using var lease = await c;
                Assert.IsNotNull(lease.Connection);
                Assert.AreEqual(0, pool.PermitWaiterCount);
            });
        }

        [Test]
        public void ProxyEndpointPermit_IsReturnedWithTheLeaseToThePool()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ListeningServer();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(maxConnectionsPerProxy: 1), maxConnectionsPerHost: 4);

                var a = await AcquireTunnel(pool, proxy.Port, "a.example");
                a.ReturnToPool();
                a.Dispose();

                var b = AcquireTunnel(pool, proxy.Port, "b.example");
                Assert.AreEqual(0, pool.PermitWaiterCount, "ReturnToPool kept the proxy endpoint permit.");
                using var lease = await b;
                Assert.IsNotNull(lease.Connection);
            });
        }

        [Test]
        public void CancelledProxyEndpointWait_GivesThePerKeyPermitBack()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ListeningServer();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(maxConnectionsPerProxy: 1), maxConnectionsPerHost: 1);

                var a = await AcquireTunnel(pool, proxy.Port, "a.example");
                using (var cts = new CancellationTokenSource())
                {
                    var waiting = AcquireTunnel(pool, proxy.Port, "b.example", cts.Token);
                    Assert.AreEqual(1, pool.PermitWaiterCount, "The tunnel over the proxy cap did not wait.");

                    cts.Cancel();
                    try
                    {
                        await waiting;
                        Assert.Fail("The cancelled wait returned a lease.");
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                Assert.AreEqual(0, pool.PermitWaiterCount);
                a.Dispose();

                // b.example's per-key permit (cap 1) went back with the cancelled wait.
                var again = AcquireTunnel(pool, proxy.Port, "b.example");
                Assert.AreEqual(0, pool.PermitWaiterCount, "The cancelled endpoint wait leaked its per-key permit.");
                using var lease = await again;
                Assert.IsNotNull(lease.Connection);
            });
        }

        [Test]
        public void DirectConnections_KeepThePerHostCap_AndNeverTakeTheProxyCap()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ListeningServer();
                using var pool = new TcpConnectionPool(
                    new TcpConnectionPoolSeams(maxConnectionsPerProxy: 1), maxConnectionsPerHost: 1);

                using var tunnel = await AcquireTunnel(pool, proxy.Port, "a.example");

                // The same endpoint, dialled directly: its own per-host permit, outside the proxy cap.
                var direct = pool.GetConnectionAsync("127.0.0.1", proxy.Port, false, CancellationToken.None);
                Assert.AreEqual(0, pool.PermitWaiterCount, "A direct connection waited for a tunnel's permit.");
                using var directLease = await direct;

                var overCap = pool.GetConnectionAsync("127.0.0.1", proxy.Port, false, CancellationToken.None);
                Assert.AreEqual(1, pool.PermitWaiterCount, "A second direct connection exceeded the per-host cap.");
                Assert.IsFalse(overCap.IsCompleted);

                directLease.Dispose();
                using var lease = await overCap;
                Assert.IsNotNull(lease.Connection);
            });
        }

        [Test]
        public void ProxyEndpointCap_Defaults()
        {
            using (var pool = new TcpConnectionPool())
                Assert.AreEqual(TcpConnectionPool.DefaultMaxConnectionsPerProxy, pool.MaxConnectionsPerProxy);
            using (var pool = new TcpConnectionPool(maxConnectionsPerHost: 64))
                Assert.AreEqual(64, pool.MaxConnectionsPerProxy, "The proxy cap is never below the per-host cap.");

            Assert.AreEqual(32, TcpConnectionPool.DefaultMaxConnectionsPerProxy);
            Assert.Throws<ArgumentOutOfRangeException>(
                () => new TcpConnectionPool(
                    new TcpConnectionPoolSeams(maxConnectionsPerProxy: 0), maxConnectionsPerHost: 1));
        }

        /// <summary>A loopback listener that accepts and holds connections without reading.</summary>
        private sealed class ListeningServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _lock = new object();
            private int _stopped;

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public ListeningServer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _ = Task.Run(AcceptLoop);
            }

            private async Task AcceptLoop()
            {
                while (Volatile.Read(ref _stopped) == 0)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                        if (Volatile.Read(ref _stopped) != 0)
                            break;
                        continue;
                    }

                    lock (_lock)
                    {
                        if (Volatile.Read(ref _stopped) != 0)
                        {
                            client.Dispose();
                            break;
                        }

                        _clients.Add(client);
                    }
                }
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _stopped, 1);
                _listener.Stop();
                lock (_lock)
                {
                    foreach (var client in _clients)
                        client.Dispose();
                    _clients.Clear();
                }
            }
        }
    }
}
