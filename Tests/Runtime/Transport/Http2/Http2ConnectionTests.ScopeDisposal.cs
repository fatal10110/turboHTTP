using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;

namespace TurboHTTP.Tests.Transport.Http2
{
    public partial class Http2ConnectionTests
    {
        private static readonly TimeSpan ScopeDisposalGuard = TimeSpan.FromSeconds(10);

        // #889: a failing assertion leaves the test before its trailing conn.Dispose(); disposing the scope on that
        // path (a using block here, the fixture's [TearDown] for the tests that do not use one) must still end the
        // read loop's pending read, so no connection keeps reading after its test.
        [Test]
        public void ConnectionScope_FailedAssertionInsideUsing_EndsTheReadLoopsPendingRead()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(ScopeDisposalGuard);
                Http2ConnectionScope seen = null;
                try
                {
                    using (var scope = await CreateInitializedConnectionAsync(cts.Token))
                    {
                        seen = scope;
                        await TestWait.UntilAsync(() => scope.Duplex.PendingClientReads == 1,
                            "the idle read loop awaits its next read");
                        Assert.IsTrue(scope.Connection.IsAlive, "the connection reads before the failure");

                        // Constructed, not Assert.Fail: NUnit records Assert.Fail in the test result even when caught.
                        throw new AssertionException("simulated failing assertion");
                    }
                }
                catch (AssertionException)
                {
                    // The failure leaves the using block; the test goes on to check what it left behind.
                }

                await AssertNoPendingClientReadAsync(seen);
            });
        }

        [Test]
        public void ConnectionScope_LeftUndisposedByTheTest_IsDisposedByTheFixtureTearDown()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(ScopeDisposalGuard);
                // No using and no conn.Dispose(): the test "failed" before reaching them.
                var scope = await CreateInitializedConnectionAsync(cts.Token);
                await TestWait.UntilAsync(() => scope.Duplex.PendingClientReads == 1,
                    "the idle read loop awaits its next read");

                // What [TearDown] (DisposeConnectionsAndAssertNoLeak) runs first, after a passed or a failed test.
                _connectionScopes.DisposeAll();

                await AssertNoPendingClientReadAsync(scope);
                Assert.DoesNotThrow(() => _connectionScopes.DisposeAll(), "a second TearDown pass is a no-op");
            });
        }

        private static async Task AssertNoPendingClientReadAsync(Http2ConnectionScope scope)
        {
            Assert.IsNotNull(scope, "the scope was created");
            Assert.IsFalse(scope.Connection.IsAlive, "the disposed connection no longer reads");

            // The read loop's read awaits a semaphore with the connection's token; Dispose cancels it, so the
            // read ends and nothing waits on the stream (no pool thread was ever parked on it, #1297).
            var drained = scope.Duplex.WhenNoPendingClientReadAsync();
            var first = await Task.WhenAny(drained, Task.Delay(ScopeDisposalGuard)).ConfigureAwait(false);
            Assert.AreSame(drained, first, "the read loop's pending read did not end within " + ScopeDisposalGuard);
            Assert.AreEqual(0, scope.Duplex.PendingClientReads);
        }
    }
}
