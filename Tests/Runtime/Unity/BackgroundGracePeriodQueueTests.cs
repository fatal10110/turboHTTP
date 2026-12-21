using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// <see cref="BackgroundNetworkingPolicy.GracePeriodBeforeQueue"/> cancels and queues a running
    /// request once the scope's remaining budget is above zero and below the grace period, before the
    /// platform expires the scope (#988); a request whose expiry token was cancelled is queued and
    /// counted whatever a later budget read reports (#989).
    /// </summary>
    [TestFixture]
    public class BackgroundGracePeriodQueueTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan FastPoll = TimeSpan.FromMilliseconds(10);

        [Test]
        public void BudgetBelowGraceAtStart_QueuesBeforeTheExpiryTokenIsCancelled()
        {
            Task.Run(async () =>
            {
                var bridge = new BudgetScopeBridge(TimeSpan.FromSeconds(1));
                var interceptor = CreateInterceptor(bridge, TimeSpan.FromSeconds(2));

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-start"));
                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await SendAsync(interceptor, request, (req, handler, ctx, ct) => WaitForCancellationAsync(ct));
                });

                Assert.IsFalse(bridge.LastScope.ExpirationToken.IsCancellationRequested,
                    "queued by the grace period, not by the platform expiry");
                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Expired);
                Assert.AreEqual(0, interceptor.Dropped);
                DrainAndDispose(interceptor);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void BudgetFallsBelowGraceMidFlight_CancelsAndQueuesTheRunningRequest()
        {
            Task.Run(async () =>
            {
                var bridge = new BudgetScopeBridge(TimeSpan.FromSeconds(10));
                var interceptor = CreateInterceptor(bridge, TimeSpan.FromSeconds(2));

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-mid"));
                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await SendAsync(interceptor, request, async (req, handler, ctx, ct) =>
                    {
                        Assert.IsFalse(ct.IsCancellationRequested, "a budget above the grace period runs the request");
                        bridge.LastScope.Budget = TimeSpan.FromSeconds(1);

                        await WaitForCancellationAsync(ct).ConfigureAwait(false);
                    });
                });

                Assert.IsFalse(bridge.LastScope.ExpirationToken.IsCancellationRequested);
                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Expired);
                Assert.IsTrue(bridge.LastScope.Disposed);
                Assert.AreEqual(0, bridge.LastScope.ReadsAfterDispose, "the budget poll ends before the scope is released");
                DrainAndDispose(interceptor);
            }).GetAwaiter().GetResult();
        }

        [TestCase(10000L, TestName = "BudgetAboveGrace_RequestRunsUnqueued")]
        [TestCase(0L, TestName = "BudgetZero_RequestRunsUnqueued")]
        [TestCase(-1L, TestName = "BudgetUnknown_RequestRunsUnqueued")]
        public void BudgetOutsideTheGraceWindow_RequestRunsUnqueued(long budgetMilliseconds)
        {
            var budget = budgetMilliseconds < 0 ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(budgetMilliseconds);
            AssertRunsUnqueued(new BudgetScopeBridge(budget), TimeSpan.FromSeconds(2), queueOnAppPause: true);
        }

        [Test]
        public void BudgetReadThrows_FailsOpen_RequestRunsUnqueued()
        {
            AssertRunsUnqueued(new BudgetScopeBridge(TimeSpan.FromSeconds(1)) { ThrowOnRead = true },
                TimeSpan.FromSeconds(2), queueOnAppPause: true);
        }

        [TestCase(0L, TestName = "GracePeriodZero_DisablesTheEarlyQueue")]
        [TestCase(-500L, TestName = "GracePeriodNegative_DisablesTheEarlyQueue")]
        public void GracePeriodNotPositive_DisablesTheEarlyQueue(long graceMilliseconds)
        {
            AssertRunsUnqueued(new BudgetScopeBridge(TimeSpan.FromSeconds(1)),
                TimeSpan.FromMilliseconds(graceMilliseconds), queueOnAppPause: true);
        }

        [Test]
        public void QueueOnAppPauseDisabled_BudgetInsideGrace_RequestRunsUnqueued()
        {
            AssertRunsUnqueued(new BudgetScopeBridge(TimeSpan.FromSeconds(1)), TimeSpan.FromSeconds(2), queueOnAppPause: false);
        }

        [Test]
        public void CallerCancelled_BudgetInsideGrace_StaysCallerCancellation()
        {
            Task.Run(async () =>
            {
                var bridge = new BudgetScopeBridge(TimeSpan.FromSeconds(1));
                var interceptor = CreateInterceptor(bridge, TimeSpan.FromSeconds(2));
                using var callerCts = new CancellationTokenSource();
                callerCts.Cancel();

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-caller"));
                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                {
                    await SendAsync(interceptor, request, (req, handler, ctx, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return Task.CompletedTask;
                    }, callerCts.Token);
                });

                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
                interceptor.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ExpiryTokenCancelled_LaterReadReportsFullBudget_StillQueuedAndCounted()
        {
            Task.Run(async () =>
            {
                // Android after resume: the expiry timer cancelled the token, then the signal reports
                // the whole foreground budget again before the request's catch block runs (#989).
                var bridge = new BudgetScopeBridge(TimeSpan.FromSeconds(5)) { ExpireOnAcquire = true };
                var interceptor = CreateInterceptor(bridge, TimeSpan.FromSeconds(2));

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/expired-resumed"));
                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await SendAsync(interceptor, request, (req, handler, ctx, ct) => throw new OperationCanceledException(ct));
                });

                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Expired);
                Assert.AreEqual(0, interceptor.Dropped);
                DrainAndDispose(interceptor);
            }).GetAwaiter().GetResult();
        }

        private static void AssertRunsUnqueued(BudgetScopeBridge bridge, TimeSpan gracePeriod, bool queueOnAppPause)
        {
            Task.Run(async () =>
            {
                var interceptor = CreateInterceptor(bridge, gracePeriod, queueOnAppPause);
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-outside"));
                var transport = new MockTransport();
                var ran = false;

                await SendAsync(interceptor, request, (req, handler, ctx, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    ran = true;
                    return transport.DispatchAsync(req, handler, ctx, ct);
                });

                Assert.IsTrue(ran);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
                Assert.IsTrue(bridge.LastScope.Disposed);
                interceptor.Dispose();
            }).GetAwaiter().GetResult();
        }

        // Completes when the request token is cancelled; the timeout only bounds a failing run, which
        // then completes the request without a response.
        private static async Task WaitForCancellationAsync(CancellationToken ct)
        {
            await Task.WhenAny(Task.Delay(Timeout.Infinite, ct), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        private static BackgroundNetworkingInterceptor CreateInterceptor(
            IBackgroundExecutionBridge bridge,
            TimeSpan gracePeriod,
            bool queueOnAppPause = true)
        {
            return new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
            {
                Enable = true,
                QueueOnAppPause = queueOnAppPause,
                GracePeriodBeforeQueue = gracePeriod
            }, bridge, FastPoll);
        }

        private static async Task SendAsync(
            BackgroundNetworkingInterceptor interceptor,
            UHttpRequest request,
            DispatchFunc transport,
            CancellationToken cancellationToken = default)
        {
            var send = TransportDispatchHelper.CollectResponseAsync(
                interceptor.Wrap(transport),
                request,
                new RequestContext(request),
                cancellationToken);
            if (await Task.WhenAny(send, Task.Delay(TestTimeout)).ConfigureAwait(false) != send)
                Assert.Fail("the request did not finish");

            using var response = await send.ConfigureAwait(false);
        }

        private static void DrainAndDispose(BackgroundNetworkingInterceptor interceptor)
        {
            while (interceptor.TryDequeueReplayable(out var queued))
                queued.Dispose();

            interceptor.Dispose();
        }

        private sealed class BudgetScopeBridge : IBackgroundExecutionBridge
        {
            private readonly TimeSpan _initialBudget;

            public BudgetScopeBridge(TimeSpan initialBudget)
            {
                _initialBudget = initialBudget;
            }

            public bool ExpireOnAcquire { get; set; }

            public bool ThrowOnRead { get; set; }

            public BudgetScope LastScope { get; private set; }

            public ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                var scope = new BudgetScope(_initialBudget, ThrowOnRead);
                if (ExpireOnAcquire)
                    scope.Expire();

                LastScope = scope;
                return new ValueTask<IBackgroundExecutionScope>(scope);
            }
        }

        private sealed class BudgetScope : IBackgroundExecutionScope
        {
            private readonly CancellationTokenSource _expiration = new CancellationTokenSource();
            private readonly bool _throwOnRead;
            private long _budgetTicks;
            private int _disposed;
            private int _readsAfterDispose;

            public BudgetScope(TimeSpan budget, bool throwOnRead)
            {
                _budgetTicks = budget.Ticks;
                _throwOnRead = throwOnRead;
                ScopeId = Guid.NewGuid().ToString("N");
                StartedAtUtc = DateTime.UtcNow;
            }

            public string ScopeId { get; }

            public DateTime StartedAtUtc { get; }

            public TimeSpan Budget
            {
                get => TimeSpan.FromTicks(Interlocked.Read(ref _budgetTicks));
                set => Interlocked.Exchange(ref _budgetTicks, value.Ticks);
            }

            public TimeSpan RemainingBudget
            {
                get
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        Interlocked.Increment(ref _readsAfterDispose);

                    if (_throwOnRead)
                        throw new InvalidOperationException("budget unreadable");

                    return Budget;
                }
            }

            public CancellationToken ExpirationToken => _expiration.Token;

            public bool Disposed => Volatile.Read(ref _disposed) != 0;

            public int ReadsAfterDispose => Volatile.Read(ref _readsAfterDispose);

            public void Expire()
            {
                _expiration.Cancel();
            }

            public ValueTask DisposeAsync()
            {
                Volatile.Write(ref _disposed, 1);
                return default;
            }
        }
    }
}
