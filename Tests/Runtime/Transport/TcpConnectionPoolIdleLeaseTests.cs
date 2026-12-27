using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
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
    /// The acquire of a request that reuses an HTTP/1.1 connection (#120):
    /// <see cref="TcpConnectionPool.TryGetIdleConnection"/> takes a connection and a permit, or nothing at all.
    /// </summary>
    [TestFixture]
    public sealed class TcpConnectionPoolIdleLeaseTests
    {
        private const string Host = "origin.test";
        private const int Port = 80;
        private static readonly string Key = TcpConnectionPool.BuildConnectionKey(Host, Port, false);

        [Test]
        public void IdleConnection_IsLeasedWithItsPermit_AndComesBack()
        {
            using var sockets = SocketPair.Create();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
            var connection = Seed(pool, sockets.Client);

            using (var lease = pool.TryGetIdleConnection(Host, Port, secure: false))
            {
                Assert.AreSame(connection, lease.Connection);
                Assert.IsTrue(connection.IsReused);
                Assert.AreEqual(0, Permits(pool)[Key].CurrentCount, "the lease holds the per-host permit");
                Assert.IsNull(pool.TryGetIdleConnection(Host, Port, secure: false));
                lease.ReturnToPool();
            }

            AssertNothingHeld(pool);
            using var again = pool.TryGetIdleConnection(Host, Port, secure: false);
            Assert.AreSame(connection, again.Connection);
        }

        [Test]
        public void NoIdleConnection_TakesNothing()
        {
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);

            Assert.IsNull(pool.TryGetIdleConnection(Host, Port, secure: false));

            Assert.IsFalse(Permits(pool).ContainsKey(Key), "a cold host gets no permit entry");
        }

        [Test]
        public void NoFreePermit_LeavesTheIdleConnectionAndTheReference()
        {
            using var sockets = SocketPair.Create();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
            Seed(pool, sockets.Client);
            var permits = Permits(pool).GetOrAdd(Key, _ => new HostPermitSemaphore(1));
            Assert.IsTrue(permits.TryAddReference() && permits.Wait(0));

            Assert.IsNull(pool.TryGetIdleConnection(Host, Port, secure: false));

            Assert.AreEqual(1, permits.References, "the refused request gave its reference back");
            permits.ReleasePermit();
            using var lease = pool.TryGetIdleConnection(Host, Port, secure: false);
            Assert.IsNotNull(lease, "the connection stayed idle");
        }

        [Test]
        public void DeadIdleConnection_IsClosed_AndThePermitReturned()
        {
            using var sockets = SocketPair.Create();
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
            var connection = Seed(pool, sockets.Client);
            sockets.Client.Dispose();

            Assert.IsNull(pool.TryGetIdleConnection(Host, Port, secure: false));

            Assert.IsFalse(connection.IsAlive);
            AssertNothingHeld(pool);
        }

        [Test]
        public void DisposedPool_ReturnsNull()
        {
            var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
            pool.Dispose();

            Assert.IsNull(pool.TryGetIdleConnection(Host, Port, secure: false));
        }

        // The direct path has no attempt of its own around it, so the transport maps the failure itself. POST: the
        // stale retry must not take it.
        [Test]
        public void ReusedConnectionPost_ReadFails_IsANetworkError_AndGivesThePermitBack()
        {
            AssertAsync.Run(async () =>
            {
                using var sockets = SocketPair.Create();
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1, tlsBackend: TlsBackend.SslStream);
                using var transport = new RawSocketTransport(pool, TlsBackend.SslStream);
                var stream = new AbandonedReadStream { OnRead = () => throw new IOException("connection reset") };
                Seed(pool, sockets.Client, stream);
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    AllowCleartext = true,
                    Proxy = new ProxySettings { UseEnvironmentVariables = false },
                });

                UHttpException failure = null;
                try
                {
                    using var response = await client.Post("http://" + Host + "/").WithBody(new byte[] { 1 }).SendBufferedAsync();
                }
                catch (UHttpException ex)
                {
                    failure = ex;
                }

                Assert.AreEqual(UHttpErrorType.NetworkError, failure?.HttpError.Type);
                Assert.AreEqual(1, stream.ReadCount, "sent once, on the reused connection");
                AssertNothingHeld(pool);
            });
        }

        private static void AssertNothingHeld(TcpConnectionPool pool)
        {
            var permits = Permits(pool)[Key];
            Assert.AreEqual(1, permits.CurrentCount, "free permits");
            Assert.AreEqual(0, permits.References, "requests that hold or wait for a permit");
        }

        private static PooledConnection Seed(TcpConnectionPool pool, Socket socket, Stream stream = null)
        {
            var connection = new PooledConnection(socket, stream ?? Stream.Null, Host, Port, false);
            Field<ConcurrentDictionary<string, IdleConnectionStack>>(pool, "_idleConnections")
                .GetOrAdd(Key, _ => new IdleConnectionStack()).Push(connection);
            return connection;
        }

        private static ConcurrentDictionary<string, HostPermitSemaphore> Permits(TcpConnectionPool pool) =>
            Field<ConcurrentDictionary<string, HostPermitSemaphore>>(pool, "_semaphores");

        private static T Field<T>(TcpConnectionPool pool, string name) =>
            (T)typeof(TcpConnectionPool).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pool);

        /// <summary>A connected socket for the pool's idle check; no byte travels on it.</summary>
        private sealed class SocketPair : IDisposable
        {
            private readonly Socket _peer;

            private SocketPair(Socket client, Socket peer)
            {
                Client = client;
                _peer = peer;
            }

            internal Socket Client { get; }

            internal static SocketPair Create()
            {
                var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    client.Connect(listener.LocalEndpoint);
                    return new SocketPair(client, listener.AcceptSocket());
                }
                finally
                {
                    listener.Stop();
                }
            }

            public void Dispose()
            {
                Client.Dispose();
                _peer.Dispose();
            }
        }
    }
}
