using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// Idle reuse order of TcpConnectionPool (#852): an acquire takes the most recently returned connection and
    /// the scavenger evicts from the longest-idle end, so surplus connections age out under steady load.
    /// Ages are set through <see cref="PooledConnection.LastUsed"/> and the pass's clock, never by sleeping.
    /// </summary>
    [TestFixture]
    public class TcpConnectionPoolIdleOrderTests
    {
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);

        [Test]
        public void Acquire_TakesMostRecentlyReturnedFirst()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new TcpConnectionPoolRaceTests.LoopbackPeer();
                using var pool = CreatePool();
                var a = peer.Connect();
                var b = peer.Connect();
                var c = peer.Connect();
                pool.EnqueueConnection(a);
                pool.EnqueueConnection(b);
                pool.EnqueueConnection(c);

                using var first = await AcquireAsync(pool, peer);
                using var second = await AcquireAsync(pool, peer);
                Assert.AreSame(c, first.Connection);
                Assert.AreSame(b, second.Connection);

                // b goes back while a is still idle: b is the hot end again.
                second.ReturnToPool();
                second.Dispose();
                using var third = await AcquireAsync(pool, peer);
                using var fourth = await AcquireAsync(pool, peer);
                Assert.AreSame(b, third.Connection);
                Assert.AreSame(a, fourth.Connection);
            });
        }

        [Test]
        public void SteadyLowConcurrency_KeepsOneConnectionHot_AndTheRestExpire()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new TcpConnectionPoolRaceTests.LoopbackPeer();
                using var pool = CreatePool();
                var idle = new List<PooledConnection>();
                for (int i = 0; i < 4; i++)
                {
                    var connection = peer.Connect();
                    pool.EnqueueConnection(connection);
                    connection.LastUsed = DateTime.UtcNow - TimeSpan.FromSeconds(60);
                    idle.Add(connection);
                }

                var hot = idle[3];
                for (int i = 0; i < 12; i++)
                {
                    using var lease = await AcquireAsync(pool, peer);
                    Assert.AreSame(hot, lease.Connection, "one request at a time needs one connection");
                    lease.ReturnToPool();
                }

                // 90 s after the last request: 150 s since the surplus connections were used, 90 s for the hot one.
                pool.ScavengeIdleConnections(DateTime.UtcNow + TimeSpan.FromSeconds(90));

                Assert.IsTrue(hot.IsAlive, "the connection in use stays pooled");
                for (int i = 0; i < 3; i++)
                    Assert.IsFalse(idle[i].IsAlive, "surplus connection " + i + " expired by idle timeout");
            });
        }

        [Test]
        public void Scavenge_EvictsOldestFirst_AndKeepsTheReuseOrderOfSurvivors()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new TcpConnectionPoolRaceTests.LoopbackPeer();
                using var pool = CreatePool();
                var closed = new List<string>();
                var connections = new List<PooledConnection>();
                foreach (var name in new[] { "a", "b", "c", "d", "e" })
                {
                    var inner = peer.Connect();
                    var connection = new PooledConnection(
                        inner.Socket, new CloseRecordingStream(inner.Socket, name, closed), inner.Host, inner.Port, false);
                    connections.Add(connection);
                    pool.EnqueueConnection(connection);
                }

                // Expired at the cold end and between two live ones.
                var expired = DateTime.UtcNow - IdleTimeout;
                connections[0].LastUsed = expired;
                connections[2].LastUsed = expired;

                pool.ScavengeIdleConnections(DateTime.UtcNow);

                CollectionAssert.AreEqual(new[] { "a", "c" }, closed);
                using var first = await AcquireAsync(pool, peer);
                using var second = await AcquireAsync(pool, peer);
                using var third = await AcquireAsync(pool, peer);
                Assert.AreSame(connections[4], first.Connection);
                Assert.AreSame(connections[3], second.Connection);
                Assert.AreSame(connections[1], third.Connection);
            });
        }

        [Test]
        public void ScavengeSurvivor_StaysBelowAConnectionReturnedDuringThePass()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new TcpConnectionPoolRaceTests.LoopbackPeer();
                using var pool = CreatePool();
                var survivor = peer.Connect();
                var newer = peer.Connect();
                pool.EnqueueConnection(survivor);

                // Fires while the pass holds the survivor, before it puts it back.
                int fired = 0;
                pool.IdleEnqueueHook = _ =>
                {
                    if (Interlocked.Exchange(ref fired, 1) == 0)
                        pool.EnqueueConnection(newer);
                };
                pool.ScavengeIdleConnections(DateTime.UtcNow);

                Assert.AreEqual(1, Volatile.Read(ref fired));
                using var first = await AcquireAsync(pool, peer);
                using var second = await AcquireAsync(pool, peer);
                Assert.AreSame(newer, first.Connection);
                Assert.AreSame(survivor, second.Connection);
            });
        }

        private static TcpConnectionPool CreatePool()
        {
            var pool = new TcpConnectionPool(connectionIdleTimeout: IdleTimeout);
            pool.ScavengeDelayHook = new TcpConnectionPoolRaceTests.DelayGate().Delay;
            return pool;
        }

        private static ValueTask<ConnectionLease> AcquireAsync(TcpConnectionPool pool, TcpConnectionPoolRaceTests.LoopbackPeer peer)
        {
            return pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None);
        }

        private sealed class CloseRecordingStream : NetworkStream
        {
            private readonly string _name;
            private readonly List<string> _closed;

            public CloseRecordingStream(Socket socket, string name, List<string> closed)
                : base(socket, ownsSocket: true)
            {
                _name = name;
                _closed = closed;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_closed.Contains(_name))
                    _closed.Add(_name);
                base.Dispose(disposing);
            }
        }
    }
}
