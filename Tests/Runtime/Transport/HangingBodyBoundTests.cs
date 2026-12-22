using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #896: a transport test body that never completes fails its test by timeout instead of blocking the
    /// calling (in PlayMode, the Unity main) thread. The NUnit timeout is the backstop that turns a
    /// regression of the bound into a failure here too.
    /// </summary>
    [TestFixture]
    public class HangingBodyBoundTests
    {
        private static readonly TimeSpan ShortBound = TimeSpan.FromMilliseconds(100);

        [Test]
        [Timeout(30000)]
        public void BodyAwaitingALeaseThatIsNeverGranted_FailsByTimeout()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                using var held = AssertAsync.Run(async () =>
                    await pool.GetConnectionAsync("127.0.0.1", port, false, CancellationToken.None));
                var queued = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                // The body of TcpConnectionPoolTests.MaxConnectionsPerHost_BlocksWhenAtLimit when the pool never
                // wakes the waiter: the only permit stays held.
                Assert.Throws<AssertAsyncTimeoutException>(() => AssertAsync.Run(async () =>
                {
                    var waiting = pool.GetConnectionAsync("127.0.0.1", port, false, CancellationToken.None);
                    queued.TrySetResult(true);
                    using (await waiting)
                    {
                    }

                    finished.TrySetResult(true);
                }, ShortBound));

                AssertAsync.Wait(queued.Task);
                Assert.IsFalse(finished.Task.IsCompleted, "the body was still waiting when its test failed");
                Assert.AreEqual(1, pool.PermitWaiterCount, "the body waits for the held permit");

                // Free the permit, so the abandoned body ends inside this test.
                held.Dispose();
                AssertAsync.Wait(finished.Task);
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
