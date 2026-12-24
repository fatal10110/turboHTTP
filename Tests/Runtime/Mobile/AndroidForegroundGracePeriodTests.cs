#if UNITY_ANDROID || UNITY_EDITOR
using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;
using TurboHTTP.Unity.Mobile;
using TurboHTTP.Unity.Mobile.Android;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// In the foreground an Android scope reports an unknown budget, not the configured background
    /// budget, so <see cref="BackgroundNetworkingPolicy.GracePeriodBeforeQueue"/> never queues a
    /// foreground request, even with a budget shorter than the grace period (#988). Fake plugin, real
    /// pause signal.
    /// </summary>
    [TestFixture]
    public class AndroidForegroundGracePeriodTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

        [SetUp]
        public void SetUp()
        {
            AndroidAppPauseSource.ResetStaticState();
        }

        [TearDown]
        public void TearDown()
        {
            AndroidAppPauseSource.ResetStaticState();
        }

        [Test]
        public void ForegroundScope_BudgetBelowGrace_RequestRunsUnqueued()
        {
            AssertAsync.Run(async () =>
            {
                var config = new AndroidBackgroundWorkConfig { BackgroundBudgetMilliseconds = 1000 };
                var bridge = new ReadCountingBridge(new AndroidBackgroundWorkBridge(
                    config,
                    new FakeAndroidPlugin(),
                    new AndroidPauseExpirySignal(config.BackgroundBudgetMilliseconds)));
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    GracePeriodBeforeQueue = TimeSpan.FromSeconds(2)
                }, bridge, TimeSpan.FromMilliseconds(10));
                var transport = new MockTransport();

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/android-foreground"));
                var send = TransportDispatchHelper.CollectResponseAsync(
                    interceptor.Wrap(async (req, handler, ctx, ct) =>
                    {
                        // Reads run one at a time: once the second starts, the first one's outcome is applied.
                        var twoReads = bridge.TwoReads;
                        if (await Task.WhenAny(twoReads, Task.Delay(TestTimeout)).ConfigureAwait(false) != twoReads)
                            Assert.Fail("the budget was not read twice");

                        Assert.IsFalse(ct.IsCancellationRequested, "a foreground request is not cancelled early");
                        await transport.DispatchAsync(req, handler, ctx, ct).ConfigureAwait(false);
                    }),
                    request,
                    new RequestContext(request),
                    CancellationToken.None);
                if (await Task.WhenAny(send, Task.Delay(TestTimeout)).ConfigureAwait(false) != send)
                    Assert.Fail("the request did not finish");

                using (await send.ConfigureAwait(false))
                {
                }

                Assert.AreEqual(TimeSpan.MaxValue, bridge.LastReading);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
                Assert.AreEqual(0, interceptor.Dropped);
                interceptor.Dispose();
            });
        }

        private sealed class ReadCountingBridge : IBackgroundExecutionBridge
        {
            private readonly IBackgroundExecutionBridge _inner;
            private readonly TaskCompletionSource<bool> _twoReads =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _reads;
            private long _lastReadingTicks;

            public ReadCountingBridge(IBackgroundExecutionBridge inner)
            {
                _inner = inner;
            }

            public Task TwoReads => _twoReads.Task;

            public TimeSpan LastReading => TimeSpan.FromTicks(Interlocked.Read(ref _lastReadingTicks));

            public async ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                var scope = await _inner.AcquireAsync(context, cancellationToken).ConfigureAwait(false);
                return scope == null ? null : new CountingScope(this, scope);
            }

            private TimeSpan Read(IBackgroundExecutionScope scope)
            {
                var reading = scope.RemainingBudget;
                Interlocked.Exchange(ref _lastReadingTicks, reading.Ticks);
                if (Interlocked.Increment(ref _reads) >= 2)
                    _twoReads.TrySetResult(true);

                return reading;
            }

            private sealed class CountingScope : IBackgroundExecutionScope
            {
                private readonly ReadCountingBridge _owner;
                private readonly IBackgroundExecutionScope _inner;

                public CountingScope(ReadCountingBridge owner, IBackgroundExecutionScope inner)
                {
                    _owner = owner;
                    _inner = inner;
                }

                public string ScopeId => _inner.ScopeId;

                public DateTime StartedAtUtc => _inner.StartedAtUtc;

                public TimeSpan RemainingBudget => _owner.Read(_inner);

                public CancellationToken ExpirationToken => _inner.ExpirationToken;

                public ValueTask DisposeAsync() => _inner.DisposeAsync();
            }
        }

        private sealed class FakeAndroidPlugin : IAndroidBackgroundPlugin
        {
            public bool EnsureInitialized() => true;

            public bool BeginGuard(string scopeId, int graceMilliseconds) => true;

            public void EndGuard(string scopeId)
            {
            }

            public bool EnqueueDeferredWork(string dedupeKey) => true;

            public void CancelDeferredWork(string dedupeKey)
            {
            }
        }
    }
}
#endif
