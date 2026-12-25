using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #737: who owns what after <see cref="Http2ConnectionManager.GetOrCreateAsync"/> failed. For the direct
    /// route and the tunnel alike, the one hand-off closes the dialed stream, returns the permit once, releases
    /// the cold-dial claim to the requests awaiting it and leaves the route usable; it never answers with a
    /// connection of another route.
    /// </summary>
    [TestFixture]
    public sealed class Http2HandOffOwnershipTests
    {
        private const string Host = "ownership.example.com";
        private const int Port = 443;

        private static readonly RouteKey s_direct = RouteKey.Direct(Host, Port);
        private static readonly RouteKey s_tunnel = RouteKey.Tunnel(Host, Port, "c0123@proxy.example.com", 3128);

        public enum Failure
        {
            PrefaceWrite,
            Cancelled,
            ManagerDisposed,
        }

        [Test]
        public void FailedGetOrCreate_ReleasesStreamPermitAndClaim(
            [Values(false, true)] bool tunnel,
            [Values(false, true)] bool holdPermitUntilPublished,
            [Values(Failure.PrefaceWrite, Failure.Cancelled, Failure.ManagerDisposed)] Failure failure)
        {
            AssertAsync.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(10000);
                using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                using var manager = CreateManager();
                var route = tunnel ? s_tunnel : s_direct;

                Assert.IsNull(manager.ClaimOrJoinColdDial(route, out var claim));
                Assert.IsNotNull(claim);
                var waiter = manager.ClaimOrJoinColdDial(route, out _);
                Assert.IsNotNull(waiter, "a second request awaits the claimed dial");

                using var permit = new SemaphoreSlim(0, 2);
                var stream = new RefusingWriteStream();
                if (failure == Failure.Cancelled)
                    requestCts.Cancel();
                else if (failure == Failure.ManagerDisposed)
                    manager.Dispose();

                Assert.IsNotNull(
                    await CatchPublishAsync(
                        manager, route, CreateLease(stream, permit), holdPermitUntilPublished, claim, requestCts.Token),
                    "with nothing to fall back to, the failure surfaces");

                Assert.IsTrue(stream.IsDisposed, "the dialed stream is closed");
                Assert.AreEqual(1, permit.CurrentCount, "the permit is returned exactly once");
                Assert.IsFalse(manager.HasConnection(route), "the failed connection is never published");
                Assert.AreSame(
                    waiter, await Task.WhenAny(waiter, Task.Delay(Timeout.Infinite, timeout.Token)), "the waiter is woken");
                Assert.AreEqual(
                    failure != Failure.PrefaceWrite, await waiter, "true: look again; false: dial yourself");

                if (failure == Failure.ManagerDisposed)
                    return;

                // The route is usable again: the next request claims the dial and publishes.
                Assert.IsNull(manager.ClaimOrJoinColdDial(route, out var nextClaim));
                Assert.IsNotNull(nextClaim, "the failed dial left no claim behind");
                using var nextPermit = new SemaphoreSlim(0, 2);
                var context = CreateContext();
                var connection = await new Http2HandOff(manager).PublishAsync(
                    CreateLease(new TestDuplexStream().ClientStream, nextPermit),
                    holdPermitUntilPublished,
                    route,
                    null,
                    nextClaim,
                    context.Request,
                    context,
                    timeout.Token);
                Assert.AreSame(connection, manager.GetIfExists(route));
                Assert.AreEqual(1, nextPermit.CurrentCount);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FailedGetOrCreate_NeverFallsBackToTheOtherRoute(bool tunnel)
        {
            AssertAsync.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(10000);
                using var manager = CreateManager();
                var failing = tunnel ? s_tunnel : s_direct;
                var other = tunnel ? s_direct : s_tunnel;
                var otherConnection = await manager.GetOrCreateAsync(
                    other, new TestDuplexStream().ClientStream, timeout.Token);

                using var permit = new SemaphoreSlim(0, 2);
                Assert.IsNotNull(
                    await CatchPublishAsync(
                        manager, failing, CreateLease(new RefusingWriteStream(), permit), true, null, timeout.Token),
                    "a connection of the same origin over another route is not a fallback");

                Assert.AreEqual(1, permit.CurrentCount);
                Assert.IsFalse(manager.HasConnection(failing));
                Assert.AreSame(otherConnection, manager.GetIfExists(other), "the other route keeps its connection");
            });
        }

        private static async Task<Exception> CatchPublishAsync(
            Http2ConnectionManager manager,
            RouteKey route,
            ConnectionLease lease,
            bool holdPermitUntilPublished,
            Http2ConnectionManager.ColdDialClaim claim,
            CancellationToken ct)
        {
            var context = CreateContext();
            try
            {
                await new Http2HandOff(manager).PublishAsync(
                    lease, holdPermitUntilPublished, route, null, claim, context.Request, context, ct);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static RequestContext CreateContext() =>
            new RequestContext(new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}/")));

        private static Http2ConnectionManager CreateManager() =>
            new Http2ConnectionManager(new Http2Options { PingInterval = TimeSpan.Zero }, new StreamingOptions());

        private static ConnectionLease CreateLease(Stream stream, SemaphoreSlim permit)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            return new ConnectionLease(null, permit, new PooledConnection(socket, stream, Host, Port, true));
        }

        /// <summary>Every write fails, so the client preface does.</summary>
        private sealed class RefusingWriteStream : MemoryStream
        {
            private int _disposed;

            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            public override void Write(byte[] buffer, int offset, int count) => throw Refused();

            public override void Write(ReadOnlySpan<byte> buffer) => throw Refused();

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromException(Refused());

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask(Task.FromException(Refused()));

            protected override void Dispose(bool disposing)
            {
                Volatile.Write(ref _disposed, 1);
                base.Dispose(disposing);
            }

            private static IOException Refused() => new IOException("The peer refused the write.");
        }
    }
}
