using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// TcpConnectionPool lifetime and race regressions: the idle scavenger does not keep an undisposed pool
    /// alive and runs only while idle connections exist (#849); eviction never lets one key exceed its
    /// per-host limit (#856); an idle enqueue racing a scavenger pass, an eviction or Dispose never orphans
    /// a connection (#857). Each race is driven through the pool's test hooks, never by sleeping.
    /// </summary>
    [TestFixture]
    public class TcpConnectionPoolRaceTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        // ---- #849: weakly referenced, idle-armed scavenger ----

        [Test]
        public void UndisposedUnreferencedPool_IsCollected_AndItsScavengerStops()
        {
            const int PoolCount = 4;
            using var peer = new LoopbackPeer();
            var gates = new DelayGate[PoolCount];
            for (int i = 0; i < PoolCount; i++)
                gates[i] = new DelayGate();
            var connections = new List<PooledConnection>();

            try
            {
                var dropped = DropPoolsWithIdleConnection(peer, gates, connections);
                foreach (var gate in gates)
                    AssertAsync.Run(() => gate.CallMade(0), Bound);

                CollectAndFinalize();

                int collected = 0;
                for (int i = 0; i < PoolCount; i++)
                {
                    if (!dropped[i].Pool.IsAlive)
                        collected++;
                }

                // Before #849 the scavenger loop rooted every pool. A conservative stack scan (Mono) may keep
                // one alive by chance, so the test asks for at least one collected pool.
                Assert.Greater(collected, 0, "an undisposed pool nobody references is collectable");

                for (int i = 0; i < PoolCount; i++)
                {
                    if (dropped[i].Pool.IsAlive)
                    {
                        (dropped[i].Pool.Target as TcpConnectionPool)?.Dispose();
                        continue;
                    }

                    gates[i].Release(0);
                    var scavenger = dropped[i].Scavenger;
                    AssertAsync.Run(() => scavenger, Bound);
                    Assert.AreEqual(1, gates[i].CallCount, "the scavenger of a collected pool exits at its next tick");
                }
            }
            finally
            {
                foreach (var connection in connections)
                    connection.Dispose();
            }
        }

        [Test]
        public void Scavenger_IsArmedOnlyWhileIdleConnectionsExist()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new LoopbackPeer();
                var gate = new DelayGate();
                using var pool = new TcpConnectionPool();
                pool.ScavengeDelayHook = gate.Delay;

                Assert.IsNull(pool.ScavengerTask, "no idle connection: no scavenger");

                var first = peer.Connect();
                var second = peer.Connect();
                pool.EnqueueConnection(first);
                var firstLoop = pool.ScavengerTask;
                Assert.IsNotNull(firstLoop, "the first idle connection arms the scavenger");
                pool.EnqueueConnection(second);
                Assert.AreSame(firstLoop, pool.ScavengerTask, "one loop at a time");
                await gate.CallMade(0);

                // Both idle connections are taken: the next pass finds none and the loop exits.
                var leaseA = await pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None);
                var leaseB = await pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None);
                Assert.IsTrue(leaseA.Connection.IsReused && leaseB.Connection.IsReused);
                gate.Release(0);
                await firstLoop;
                Assert.AreEqual(1, gate.CallCount, "a pass that leaves no idle connection disarms the timer");

                // A returned connection arms a new loop, which keeps running while that connection idles.
                leaseA.ReturnToPool();
                leaseA.Dispose();
                var secondLoop = pool.ScavengerTask;
                Assert.AreNotSame(firstLoop, secondLoop);
                await gate.CallMade(1);
                gate.Release(1);
                await gate.CallMade(2);
                Assert.IsFalse(secondLoop.IsCompleted, "an idle connection keeps the scavenger armed");

                leaseB.Dispose();
                pool.Dispose();
                await AssertCompletesAsync(secondLoop);
            });
        }

        // ---- #856: per-host limit under eviction ----

        [Test]
        public void Eviction_RacingAnAcquire_NeverExceedsPerHostLimit()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new LoopbackPeer();
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                var semaphores = PermitMap(pool);
                AddHeldDummies(semaphores);
                var key = TcpConnectionPool.BuildConnectionKey("127.0.0.1", peer.Port, false);

                // Eviction runs between this request's semaphore lookup and its permit: before #856 it
                // removed the still-free entry, and the next request got a second semaphore for the key.
                int fired = 0;
                pool.PermitReferenceHook = k =>
                {
                    if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase) && Interlocked.Exchange(ref fired, 1) == 0)
                        pool.EvictSemaphoresIfNeeded("other-key");
                };

                var leaseA = await pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None);
                Assert.AreEqual(1, Volatile.Read(ref fired));
                Assert.IsTrue(semaphores.ContainsKey(key), "a referenced entry is not evicted");

                var pendingB = pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None).AsTask();
                Assert.AreEqual(1, pool.PermitWaiterCount,
                    "the second request waits on the same semaphore: a second holder would exceed maxConnectionsPerHost");
                Assert.IsFalse(pendingB.IsCompleted);

                leaseA.Dispose();
                using var leaseB = await pendingB;
                Assert.IsNotNull(leaseB.Connection);
            });
        }

        [Test]
        public void Eviction_RetiresOnlyUnreferencedEntries()
        {
            using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
            var semaphores = PermitMap(pool);
            AddHeldDummies(semaphores);
            var idle = new HostPermitSemaphore(1);
            semaphores["idle-entry"] = idle;

            pool.EvictSemaphoresIfNeeded("other-key");

            Assert.IsFalse(semaphores.ContainsKey("idle-entry"));
            Assert.AreEqual(-1, idle.References, "an evicted entry is retired and takes no new reference");
            Assert.IsFalse(idle.TryAddReference());
            Assert.AreEqual(1000, semaphores.Count, "referenced entries stay");
        }

        [Test]
        public void Acquire_FindingARetiredEntry_ReplacesIt()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new LoopbackPeer();
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                var semaphores = PermitMap(pool);
                var key = TcpConnectionPool.BuildConnectionKey("127.0.0.1", peer.Port, false);

                // An eviction retired the entry but has not unmapped it yet.
                var retired = new HostPermitSemaphore(1);
                Assert.IsTrue(retired.TryRetire());
                semaphores[key] = retired;

                using (var lease = await pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None))
                {
                    Assert.IsTrue(semaphores.TryGetValue(key, out var current));
                    Assert.AreNotSame(retired, current);
                    Assert.AreEqual(1, current.References);
                    Assert.AreEqual(1, retired.CurrentCount, "no permit of a retired semaphore is handed out");
                }

                Assert.AreEqual(0, semaphores[key].References, "the lease gave its reference back");
            });
        }

        // ---- #857: idle enqueue vs scavenger, eviction, Dispose ----

        [Test]
        public void Enqueue_RacingScavengerUnmap_ReHomesConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new LoopbackPeer();
                using var pool = new TcpConnectionPool();
                pool.ScavengeDelayHook = new DelayGate().Delay;
                var connection = peer.Connect();

                // The pass sees the freshly added, still empty queue and unmaps it before the enqueue.
                int fired = 0;
                pool.IdleEnqueueHook = _ =>
                {
                    if (Interlocked.Exchange(ref fired, 1) == 0)
                        pool.ScavengeIdleConnections(DateTime.UtcNow);
                };

                pool.EnqueueConnection(connection);

                Assert.AreEqual(1, Volatile.Read(ref fired));
                using var lease = await pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None);
                Assert.AreSame(connection, lease.Connection, "the connection is in the mapped queue, not orphaned");
            });
        }

        [Test]
        public void Enqueue_RacingEviction_IsNeverOrphaned()
        {
            using var peer = new LoopbackPeer();
            var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
            pool.ScavengeDelayHook = new DelayGate().Delay;
            var connection = peer.Connect();
            var key = TcpConnectionPool.BuildConnectionKey("127.0.0.1", peer.Port, false);
            try
            {
                var semaphores = PermitMap(pool);
                AddHeldDummies(semaphores);
                semaphores[key] = new HostPermitSemaphore(1);

                int fired = 0;
                pool.IdleEnqueueHook = _ =>
                {
                    if (Interlocked.Exchange(ref fired, 1) == 0)
                        pool.EvictSemaphoresIfNeeded("other-key");
                };

                pool.EnqueueConnection(connection);

                Assert.IsFalse(semaphores.ContainsKey(key), "the eviction ran inside the enqueue");
                Assert.IsTrue(IdleMap(pool).TryGetValue(key, out var queue) && Array.IndexOf(queue.ToArray(), connection) >= 0,
                    "the enqueue re-homed the connection into a mapped queue");
                Assert.IsTrue(connection.IsAlive);
            }
            finally
            {
                pool.Dispose();
            }

            Assert.IsFalse(connection.IsAlive, "Dispose reached the connection");
        }

        [Test]
        public void Enqueue_RacingDispose_ClosesConnection()
        {
            using var peer = new LoopbackPeer();
            var pool = new TcpConnectionPool();
            pool.ScavengeDelayHook = new DelayGate().Delay;
            var connection = peer.Connect();
            pool.IdleEnqueueHook = _ => pool.Dispose();

            pool.EnqueueConnection(connection);

            Assert.IsFalse(connection.IsAlive, "a connection that lost the race to Dispose is closed");
            Assert.AreEqual(0, IdleMap(pool).Count);
        }

        [Test]
        public void ScavengerSurvivor_RacingDispose_IsClosed()
        {
            using var peer = new LoopbackPeer();
            var pool = new TcpConnectionPool();
            pool.ScavengeDelayHook = new DelayGate().Delay;
            var connection = peer.Connect();
            bool disposeOnEnqueue = false;
            pool.IdleEnqueueHook = _ =>
            {
                if (disposeOnEnqueue)
                    pool.Dispose();
            };

            pool.EnqueueConnection(connection);
            disposeOnEnqueue = true;

            // The pass takes the live connection out, Dispose drains the queue meanwhile, then the pass
            // puts it back: before #857 it went into a queue nobody would drain again.
            pool.ScavengeIdleConnections(DateTime.UtcNow);

            Assert.IsFalse(connection.IsAlive, "the survivor a pass re-enqueued after Dispose is closed");
        }

        [Test]
        public void EnqueueRacingScavengeEvictAndDispose_LeaksNoConnection([Values(0, 1, 2, 3, 4, 5, 6, 7)] int round)
        {
            const int Workers = 3;
            const int MaxPerHost = 2;
            AssertAsync.Run(async () =>
            {
                using var peer = new LoopbackPeer();
                var pool = new TcpConnectionPool(maxConnectionsPerHost: MaxPerHost);
                pool.ScavengeDelayHook = new DelayGate().Delay;
                AddHeldDummies(PermitMap(pool));

                var seen = new ConcurrentDictionary<PooledConnection, bool>();
                int holders = 0;
                int maxHolders = 0;
                int iterations = 0;
                int stop = 0;

                async Task Worker()
                {
                    while (Volatile.Read(ref stop) == 0)
                    {
                        ConnectionLease lease;
                        try
                        {
                            lease = await pool.GetConnectionAsync("127.0.0.1", peer.Port, false, CancellationToken.None);
                        }
                        catch (ObjectDisposedException)
                        {
                            return;
                        }

                        int now = Interlocked.Increment(ref holders);
                        InterlockedMax(ref maxHolders, now);
                        seen.TryAdd(lease.Connection, true);
                        Interlocked.Decrement(ref holders);
                        lease.ReturnToPool();
                        lease.Dispose();
                        Interlocked.Increment(ref iterations);
                    }
                }

                void Churn()
                {
                    for (int pass = 0; Volatile.Read(ref stop) == 0; pass++)
                    {
                        // Every other pass treats every idle connection as expired, so queues empty and unmap.
                        pool.ScavengeIdleConnections(pass % 2 == 0 ? DateTime.UtcNow : DateTime.UtcNow.AddDays(1));
                        pool.EvictSemaphoresIfNeeded("other-key");
                        if (Volatile.Read(ref iterations) >= 60 + (round * 10))
                        {
                            pool.Dispose();
                            Volatile.Write(ref stop, 1);
                        }
                    }
                }

                var tasks = new List<Task>();
                for (int i = 0; i < Workers; i++)
                    tasks.Add(Task.Run(Worker));
                tasks.Add(Task.Run(Churn));
                await Task.WhenAll(tasks);
                pool.Dispose();

                Assert.LessOrEqual(Volatile.Read(ref maxHolders), MaxPerHost, "per-host limit held under eviction");
                Assert.Greater(seen.Count, 0);
                foreach (var connection in seen.Keys)
                    Assert.IsFalse(connection.IsAlive, "every pooled connection is closed after Dispose");
            });
        }

        // ---- helpers ----

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value)
            {
                if (Interlocked.CompareExchange(ref target, value, current) == current)
                    return;
            }
        }

        private static async Task AssertCompletesAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                // A cancelled loop completed too.
            }
        }

        private static ConcurrentDictionary<string, HostPermitSemaphore> PermitMap(TcpConnectionPool pool)
        {
            return (ConcurrentDictionary<string, HostPermitSemaphore>)typeof(TcpConnectionPool)
                .GetField("_semaphores", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(pool);
        }

        private static ConcurrentDictionary<string, ConcurrentQueue<PooledConnection>> IdleMap(TcpConnectionPool pool)
        {
            return (ConcurrentDictionary<string, ConcurrentQueue<PooledConnection>>)typeof(TcpConnectionPool)
                .GetField("_idleConnections", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(pool);
        }

        // 1000 entries a request holds: the map is at its cap, so the next entry triggers eviction, and
        // none of these is eligible.
        private static void AddHeldDummies(ConcurrentDictionary<string, HostPermitSemaphore> semaphores)
        {
            for (int i = 0; i < 1000; i++)
            {
                var held = new HostPermitSemaphore(1);
                held.TryAddReference();
                held.Wait(0);
                semaphores["dummy-" + i] = held;
            }
        }

        private static void CollectAndFinalize()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        private struct DroppedPool
        {
            public WeakReference Pool;
            public Task Scavenger;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DroppedPool[] DropPoolsWithIdleConnection(
            LoopbackPeer peer,
            DelayGate[] gates,
            List<PooledConnection> connections)
        {
            var dropped = new DroppedPool[gates.Length];
            for (int i = 0; i < gates.Length; i++)
            {
                var pool = new TcpConnectionPool();
                pool.ScavengeDelayHook = gates[i].Delay;
                var connection = peer.Connect();
                connections.Add(connection);
                pool.EnqueueConnection(connection);
                dropped[i] = new DroppedPool { Pool = new WeakReference(pool), Scavenger = pool.ScavengerTask };
                Assert.IsNotNull(dropped[i].Scavenger);
            }

            return dropped;
        }

        /// <summary>
        /// Scavenger delay the test completes by hand. It holds no reference to the pool. Every call gets
        /// its own task; cancellation (pool Dispose) cancels it.
        /// </summary>
        private sealed class DelayGate
        {
            private readonly object _lock = new object();
            private readonly List<TaskCompletionSource<bool>> _delays = new List<TaskCompletionSource<bool>>();
            private readonly List<TaskCompletionSource<bool>> _calls = new List<TaskCompletionSource<bool>>();

            public int CallCount
            {
                get
                {
                    lock (_lock)
                        return _delays.Count;
                }
            }

            public Task Delay(TimeSpan interval, CancellationToken ct)
            {
                var delay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    _delays.Add(delay);
                    CallSlot(_delays.Count - 1).TrySetResult(true);
                }

                ct.Register(() => delay.TrySetCanceled());
                return delay.Task;
            }

            public Task CallMade(int index)
            {
                lock (_lock)
                    return CallSlot(index).Task;
            }

            public void Release(int index)
            {
                lock (_lock)
                    _delays[index].TrySetResult(true);
            }

            private TaskCompletionSource<bool> CallSlot(int index)
            {
                while (_calls.Count <= index)
                    _calls.Add(new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                return _calls[index];
            }
        }

        /// <summary>
        /// Loopback listener that accepts every connection and keeps the server sockets open (silent peer),
        /// so pooled client connections stay alive until the pool closes them.
        /// </summary>
        private sealed class LoopbackPeer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly ConcurrentBag<Socket> _accepted = new ConcurrentBag<Socket>();
            private readonly Task _acceptLoop;

            public LoopbackPeer()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _acceptLoop = Task.Run(AcceptLoop);
            }

            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public PooledConnection Connect()
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Connect(IPAddress.Loopback, Port);
                return new PooledConnection(socket, new NetworkStream(socket, ownsSocket: true), "127.0.0.1", Port, false);
            }

            private async Task AcceptLoop()
            {
                while (true)
                {
                    try
                    {
                        _accepted.Add(await _listener.AcceptSocketAsync().ConfigureAwait(false));
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        return;
                    }
                }
            }

            public void Dispose()
            {
                _listener.Stop();
                foreach (var socket in _accepted)
                {
                    try { socket.Dispose(); }
                    catch { /* best effort */ }
                }

                GC.KeepAlive(_acceptLoop);
            }
        }
    }
}
