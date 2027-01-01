using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// The transport's loops with a catch (#1324): the pool closes every outstanding lease, the poll loop goes on
    /// serving operations after a failed poll, and a failing SAEA send chunk ends the send.
    /// </summary>
    [TestFixture]
    public sealed class CatchLoopTransportTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [Test]
        public void PoolDispose_ClosesEveryOutstandingLease([Values("....", ".X", "X...", ".X..", "XX.X", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            var pool = new TcpConnectionPool();
            var leases = (HashSet<ConnectionLease>)typeof(TcpConnectionPool)
                .GetField("_activeLeases", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(pool);
            var sockets = new List<Socket>();
            try
            {
                for (int i = 0; i < trace.Count; i++)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    sockets.Add(socket);
                    int index = i;
                    var connection = new PooledConnection(
                        socket, new DisposeRecordingStream(() => trace.Visit(index)), "item-" + i + ".test", 80, isSecure: false);

                    // PooledConnection swallows its stream's exception. A permit released once too often is what
                    // makes the lease's own Dispose throw (SemaphoreFullException).
                    var permit = new SemaphoreSlim(trace.Throws(i) ? 1 : 0, 1);
                    leases.Add(new ConnectionLease(pool, permit, connection));
                }

                trace.Run(pool.Dispose);

                trace.AssertVisited(trace.FirstToLast);
            }
            finally
            {
                foreach (var socket in sockets)
                    socket.Dispose();
            }
        }

        // A zero-byte receive always goes through the poll loop. A closed socket makes its poll throw, and each
        // such failure must end that receive only. Every failing item follows the completing ones: a socket stays closed.
        [Test]
        public void PollLoop_ServesEveryReceive([Values("....", "...X", "..XX", "XXXX")] string items)
        {
            var trace = new CatchLoopTrace(items);
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using var channel = new PollSelectSocketChannel(pair.Client);
                pair.Server.Send(new byte[] { 1 }); // stays unread, so the socket stays readable

                for (int i = 0; i < trace.Count; i++)
                {
                    if (trace.Throws(i))
                        pair.Client.Close();

                    long iterations = channel.PollIterations;
                    Exception failure = null;
                    try
                    {
                        Assert.AreEqual(0, await channel.ReceiveAsync(new byte[1], 0, 0, CancellationToken.None));
                    }
                    catch (Exception ex) when (!(ex is AssertionException))
                    {
                        failure = ex;
                    }

                    Assert.AreEqual(trace.Throws(i), failure != null, "receive " + i + ": " + failure);
                    // An ended loop also fails a receive, but it never iterates again. The next iteration may start
                    // after the receive completed: the loop counts an iteration before it looks for work.
                    await AbandonedSocketIoTests.WaitUntilAsync(
                        () => channel.PollIterations > iterations, "the loop no longer runs for receive " + i);
                    trace.Record(i.ToString());
                }
            }, Guard + Guard); // longer than the wait above, whose message says what went wrong

            trace.AssertVisited(trace.FirstToLast);
        }

        // The catch of this loop leaves it: one failure for the whole send and no chunk after it.
        [Test]
        public void SaeaSend_FailingChunkEndsTheSend([Values(0, 1, 2)] int failingChunk)
        {
            int chunks = 0;
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                using var channel = new SaeaSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                hooks.Activated = () =>
                {
                    if (Interlocked.Increment(ref chunks) == failingChunk + 1)
                        throw new InvalidOperationException("chunk fails on purpose");
                };

                Exception failure = null;
                try
                {
                    await channel.SendAsync(new byte[256 * 1024], CancellationToken.None);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                StringAssert.Contains("chunk fails on purpose", failure?.ToString());
            }, Guard);

            Assert.AreEqual(failingChunk + 1, chunks, "chunks started");
        }

        private sealed class DisposeRecordingStream : MemoryStream
        {
            private readonly Action _disposed;

            public DisposeRecordingStream(Action disposed)
            {
                _disposed = disposed;
            }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing)
                    _disposed();
            }
        }
    }
}
