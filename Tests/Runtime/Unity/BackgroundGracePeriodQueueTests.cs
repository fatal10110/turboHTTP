using System;
using System.Collections.Generic;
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
    /// counted whatever a later budget read reports (#989). One budget poll serves every running
    /// request, and no request waits for a read.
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
                        await AfterTwoReadsAsync(bridge.LastScope.Reads).ConfigureAwait(false);
                        Assert.IsFalse(ct.IsCancellationRequested, "a budget above the grace period runs the request");
                        bridge.LastScope.Budget = TimeSpan.FromSeconds(1);

                        await WaitForCancellationAsync(ct).ConfigureAwait(false);
                    });
                });

                Assert.IsFalse(bridge.LastScope.ExpirationToken.IsCancellationRequested);
                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Expired);
                Assert.IsTrue(bridge.LastScope.Disposed);
                DrainAndDispose(interceptor);
            }).GetAwaiter().GetResult();
        }

        [TestCase(10000L, TestName = "BudgetAboveGrace_RequestRunsUnqueued")]
        [TestCase(0L, TestName = "BudgetZero_RequestRunsUnqueued")]
        [TestCase(-1L, TestName = "BudgetUnknown_RequestRunsUnqueued")]
        public void BudgetOutsideTheGraceWindow_RequestRunsUnqueued(long budgetMilliseconds)
        {
            var budget = budgetMilliseconds < 0 ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(budgetMilliseconds);
            AssertRunsUnqueued(new BudgetScopeBridge(budget), TimeSpan.FromSeconds(2), queueOnAppPause: true, expectBudgetReads: true);
        }

        [Test]
        public void BudgetReadThrows_FailsOpen_RequestRunsUnqueued()
        {
            AssertRunsUnqueued(new BudgetScopeBridge(TimeSpan.FromSeconds(1)) { ThrowOnRead = true },
                TimeSpan.FromSeconds(2), queueOnAppPause: true, expectBudgetReads: true);
        }

        [TestCase(0L, TestName = "GracePeriodZero_DisablesTheEarlyQueue")]
        [TestCase(-500L, TestName = "GracePeriodNegative_DisablesTheEarlyQueue")]
        public void GracePeriodNotPositive_DisablesTheEarlyQueue(long graceMilliseconds)
        {
            AssertRunsUnqueued(new BudgetScopeBridge(TimeSpan.FromSeconds(1)),
                TimeSpan.FromMilliseconds(graceMilliseconds), queueOnAppPause: true, expectBudgetReads: false);
        }

        [Test]
        public void QueueOnAppPauseDisabled_BudgetInsideGrace_RequestRunsUnqueued()
        {
            AssertRunsUnqueued(new BudgetScopeBridge(TimeSpan.FromSeconds(1)), TimeSpan.FromSeconds(2),
                queueOnAppPause: false, expectBudgetReads: false);
        }

        [Test]
        public void NonReplayableRequest_BudgetInsideGrace_RunsToCompletionWhileAReplayableOneIsQueued()
        {
            Task.Run(async () =>
            {
                // A POST without the replay opt-in (#986) would be dropped, so the grace period leaves
                // it running; the GET beside it shows the window was reached.
                var bridge = new BudgetScopeBridge(TimeSpan.FromSeconds(1));
                var interceptor = CreateInterceptor(bridge, TimeSpan.FromSeconds(2));
                var transport = new MockTransport();
                var postRunning = NewSignal();
                var getDone = NewSignal();
                BudgetScope postScope = null;

                using var post = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/grace-post"));
                using var get = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-get"));
                var postSend = SendAsync(interceptor, post, async (req, handler, ctx, ct) =>
                {
                    postScope = bridge.LastScope;
                    postRunning.TrySetResult(true);
                    await BoundedAsync(getDone.Task, "the GET was not queued").ConfigureAwait(false);
                    Assert.IsFalse(ct.IsCancellationRequested, "a request that cannot be queued is not cancelled early");
                    await transport.DispatchAsync(req, handler, ctx, ct).ConfigureAwait(false);
                });

                await BoundedAsync(postRunning.Task, "the POST did not start").ConfigureAwait(false);
                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await SendAsync(interceptor, get, (req, handler, ctx, ct) => WaitForCancellationAsync(ct));
                });
                getDone.TrySetResult(true);
                await postSend.ConfigureAwait(false);

                Assert.AreEqual(1, interceptor.Queued, "only the GET is queued");
                Assert.AreEqual(1, interceptor.Expired);
                Assert.AreEqual(0, interceptor.Dropped);
                Assert.AreEqual(0, postScope.Reads.Count, "the POST's budget is never read");
                DrainAndDispose(interceptor);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void BudgetReadBlocked_RequestCompletesWithoutWaitingForIt()
        {
            Task.Run(async () =>
            {
                // The iOS read waits for the main thread (dispatch_sync); a request must not wait for
                // it, or a main thread that waits for the request deadlocks.
                using var gate = new ManualResetEventSlim(false);
                var bridge = new BudgetScopeBridge(TimeSpan.FromSeconds(1)) { ReadGate = gate };
                var interceptor = CreateInterceptor(bridge, TimeSpan.FromSeconds(2));
                var transport = new MockTransport();
                BudgetScope blocked = null;

                try
                {
                    using (var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-blocked")))
                    {
                        await SendAsync(interceptor, request, async (req, handler, ctx, ct) =>
                        {
                            blocked = bridge.LastScope;
                            await BoundedAsync(blocked.Reads.WaitForAsync(1), "the budget was not read").ConfigureAwait(false);
                            await transport.DispatchAsync(req, handler, ctx, ct).ConfigureAwait(false);
                        });
                    }

                    Assert.IsTrue(blocked.Disposed, "the request finished and released its scope");
                    Assert.AreEqual(0, blocked.Returned.Count, "the read is still blocked");
                }
                finally
                {
                    gate.Set();
                }

                // The late read reports a budget inside the window; it no longer reaches the request.
                await BoundedAsync(blocked.Returned.WaitForAsync(1), "the blocked read did not return").ConfigureAwait(false);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
                Assert.AreEqual(0, interceptor.Dropped);

                // The poll still works for the next request.
                bridge.ReadGate = null;
                using var next = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-after-blocked"));
                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await SendAsync(interceptor, next, (req, handler, ctx, ct) => WaitForCancellationAsync(ct));
                });
                Assert.AreEqual(1, interceptor.Queued);
                DrainAndDispose(interceptor);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ConcurrentRequests_ShareOneBudgetReadPerInterval()
        {
            Task.Run(async () =>
            {
                var bridge = new BudgetScopeBridge(TimeSpan.FromSeconds(10));
                var interceptor = CreateInterceptor(bridge, TimeSpan.FromSeconds(2));
                var transport = new MockTransport();
                var release = NewSignal();
                var scopes = new BudgetScope[3];
                var requests = new UHttpRequest[3];
                var sends = new Task[3];

                try
                {
                    for (var i = 0; i < 3; i++)
                    {
                        var index = i;
                        var running = NewSignal();
                        requests[i] = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-shared-" + i));
                        sends[i] = SendAsync(interceptor, requests[i], async (req, handler, ctx, ct) =>
                        {
                            scopes[index] = bridge.LastScope;
                            running.TrySetResult(true);
                            await BoundedAsync(release.Task, "the test did not release the request").ConfigureAwait(false);
                            await transport.DispatchAsync(req, handler, ctx, ct).ConfigureAwait(false);
                        });
                        await BoundedAsync(running.Task, "a request did not start").ConfigureAwait(false);
                    }

                    // A read already in flight may have picked an older scope; every later read picks
                    // the scope of the newest request, and reads run one at a time.
                    await BoundedAsync(bridge.TotalReads.WaitForAsync(bridge.TotalReads.Count + 1), "no budget read").ConfigureAwait(false);
                    var first = scopes[0].Reads.Count;
                    var second = scopes[1].Reads.Count;
                    var third = scopes[2].Reads.Count;
                    await BoundedAsync(bridge.TotalReads.WaitForAsync(bridge.TotalReads.Count + 3), "no budget reads").ConfigureAwait(false);

                    Assert.AreEqual(first, scopes[0].Reads.Count, "one read per interval, not one per request");
                    Assert.AreEqual(second, scopes[1].Reads.Count, "one read per interval, not one per request");
                    Assert.That(scopes[2].Reads.Count, Is.GreaterThanOrEqualTo(third + 3));
                    Assert.AreEqual(1, bridge.MaxReadsInFlight, "at most one read in flight");

                    release.TrySetResult(true);
                    for (var i = 0; i < 3; i++)
                        await sends[i].ConfigureAwait(false);
                }
                finally
                {
                    release.TrySetResult(true);
                    for (var i = 0; i < 3; i++)
                        requests[i]?.Dispose();
                }

                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
                interceptor.Dispose();
            }).GetAwaiter().GetResult();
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
                // budget again before the request's catch block runs (#989).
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

        private static void AssertRunsUnqueued(
            BudgetScopeBridge bridge,
            TimeSpan gracePeriod,
            bool queueOnAppPause,
            bool expectBudgetReads)
        {
            Task.Run(async () =>
            {
                var interceptor = CreateInterceptor(bridge, gracePeriod, queueOnAppPause);
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/grace-outside"));
                var transport = new MockTransport();
                var ran = false;

                await SendAsync(interceptor, request, async (req, handler, ctx, ct) =>
                {
                    if (expectBudgetReads)
                        await AfterTwoReadsAsync(bridge.LastScope.Reads).ConfigureAwait(false);

                    Assert.IsFalse(ct.IsCancellationRequested, "the budget read did not cancel the request");
                    ran = true;
                    await transport.DispatchAsync(req, handler, ctx, ct).ConfigureAwait(false);
                });

                Assert.IsTrue(ran);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
                Assert.AreEqual(0, interceptor.Dropped);
                Assert.IsTrue(bridge.LastScope.Disposed);
                if (!expectBudgetReads)
                    Assert.AreEqual(0, bridge.LastScope.Reads.Count, "no budget poll runs");

                interceptor.Dispose();
            }).GetAwaiter().GetResult();
        }

        // Reads run one at a time, so once the second read starts the first one's outcome is applied.
        private static Task AfterTwoReadsAsync(ReadCounter reads)
        {
            return BoundedAsync(reads.WaitForAsync(2), "the budget was not read twice");
        }

        private static async Task BoundedAsync(Task task, string failure)
        {
            if (await Task.WhenAny(task, Task.Delay(TestTimeout)).ConfigureAwait(false) != task)
                Assert.Fail(failure);

            await task.ConfigureAwait(false);
        }

        private static TaskCompletionSource<bool> NewSignal()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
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

        /// <summary>Counts events and completes waiters once a count is reached.</summary>
        private sealed class ReadCounter
        {
            private readonly object _gate = new object();
            private readonly List<KeyValuePair<int, TaskCompletionSource<bool>>> _waiters =
                new List<KeyValuePair<int, TaskCompletionSource<bool>>>();
            private int _count;

            public int Count
            {
                get
                {
                    lock (_gate)
                    {
                        return _count;
                    }
                }
            }

            public void Increment()
            {
                List<TaskCompletionSource<bool>> reached = null;
                lock (_gate)
                {
                    _count++;
                    for (var i = _waiters.Count - 1; i >= 0; i--)
                    {
                        if (_waiters[i].Key > _count)
                            continue;

                        (reached ??= new List<TaskCompletionSource<bool>>()).Add(_waiters[i].Value);
                        _waiters.RemoveAt(i);
                    }
                }

                if (reached == null)
                    return;

                foreach (var waiter in reached)
                    waiter.TrySetResult(true);
            }

            public Task WaitForAsync(int count)
            {
                lock (_gate)
                {
                    if (_count >= count)
                        return Task.CompletedTask;

                    var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(new KeyValuePair<int, TaskCompletionSource<bool>>(count, waiter));
                    return waiter.Task;
                }
            }
        }

        private sealed class BudgetScopeBridge : IBackgroundExecutionBridge
        {
            private readonly TimeSpan _initialBudget;
            private BudgetScope _lastScope;
            private ManualResetEventSlim _readGate;
            private int _readsInFlight;
            private int _maxReadsInFlight;

            public BudgetScopeBridge(TimeSpan initialBudget)
            {
                _initialBudget = initialBudget;
            }

            public bool ExpireOnAcquire { get; set; }

            public bool ThrowOnRead { get; set; }

            // Scopes acquired while set block every budget read until the gate opens (the iOS
            // main-thread hop).
            public ManualResetEventSlim ReadGate
            {
                get => Volatile.Read(ref _readGate);
                set => Volatile.Write(ref _readGate, value);
            }

            public ReadCounter TotalReads { get; } = new ReadCounter();

            public int MaxReadsInFlight => Volatile.Read(ref _maxReadsInFlight);

            public BudgetScope LastScope => Volatile.Read(ref _lastScope);

            public ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                var scope = new BudgetScope(this, _initialBudget, ThrowOnRead, ReadGate);
                if (ExpireOnAcquire)
                    scope.Expire();

                Volatile.Write(ref _lastScope, scope);
                return new ValueTask<IBackgroundExecutionScope>(scope);
            }

            internal void ReadStarted()
            {
                var inFlight = Interlocked.Increment(ref _readsInFlight);
                int max;
                while (inFlight > (max = Volatile.Read(ref _maxReadsInFlight)))
                {
                    if (Interlocked.CompareExchange(ref _maxReadsInFlight, inFlight, max) == max)
                        break;
                }

                TotalReads.Increment();
            }

            internal void ReadEnded()
            {
                Interlocked.Decrement(ref _readsInFlight);
            }
        }

        private sealed class BudgetScope : IBackgroundExecutionScope
        {
            private readonly CancellationTokenSource _expiration = new CancellationTokenSource();
            private readonly BudgetScopeBridge _bridge;
            private readonly bool _throwOnRead;
            private readonly ManualResetEventSlim _readGate;
            private long _budgetTicks;
            private int _disposed;

            public BudgetScope(BudgetScopeBridge bridge, TimeSpan budget, bool throwOnRead, ManualResetEventSlim readGate)
            {
                _bridge = bridge;
                _budgetTicks = budget.Ticks;
                _throwOnRead = throwOnRead;
                _readGate = readGate;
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

            // Reads started, and reads that returned (after the gate, if any).
            public ReadCounter Reads { get; } = new ReadCounter();

            public ReadCounter Returned { get; } = new ReadCounter();

            public TimeSpan RemainingBudget
            {
                get
                {
                    // The scope's count first: a waiter on the total then sees it.
                    Reads.Increment();
                    _bridge.ReadStarted();
                    try
                    {
                        // Bounded: a failing test must not hold a pool thread forever.
                        _readGate?.Wait(TestTimeout);
                        if (_throwOnRead)
                            throw new InvalidOperationException("budget unreadable");

                        return Budget;
                    }
                    finally
                    {
                        _bridge.ReadEnded();
                        Returned.Increment();
                    }
                }
            }

            public CancellationToken ExpirationToken => _expiration.Token;

            public bool Disposed => Volatile.Read(ref _disposed) != 0;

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
