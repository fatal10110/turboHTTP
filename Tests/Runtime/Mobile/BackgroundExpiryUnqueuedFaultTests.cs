using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// A request the background expiry (not the caller) cancelled and that is not queued fails as a
    /// fault, <see cref="UHttpException"/> with the cancellation as inner, on every unqueued path; a
    /// caller cancellation stays an <see cref="OperationCanceledException"/> (#985).
    /// </summary>
    [TestFixture]
    public class BackgroundExpiryUnqueuedFaultTests
    {
        [Test]
        public void QueueOnAppPauseDisabled_ExpiredScope_FailsWithUHttpException()
        {
            Task.Run(async () =>
            {
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = false
                }, new ExpiredScopeBridge());

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/no-queue"));

                var failure = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                        request,
                        new RequestContext(request),
                        CancellationToken.None);
                });

                AssertExpiryFault(failure);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void QueueFull_ExpiredScope_FailsWithUHttpException()
        {
            Task.Run(async () =>
            {
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    MaxQueuedRequests = 1
                }, new ExpiredScopeBridge());

                using var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/first"));
                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                        first,
                        new RequestContext(first),
                        CancellationToken.None);
                });

                using var second = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/second"));
                var failure = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                        second,
                        new RequestContext(second),
                        CancellationToken.None);
                });

                AssertExpiryFault(failure);
                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Dropped);
                Assert.AreEqual(2, interceptor.Expired);

                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                replay.Dispose();
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void CallerCancellation_WithExpiredScope_StaysOperationCanceled()
        {
            Task.Run(async () =>
            {
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = false
                }, new ExpiredScopeBridge());

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/caller-cancel"));
                using var cts = new CancellationTokenSource();

                var cancellation = await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) =>
                        {
                            cts.Cancel();
                            throw new OperationCanceledException(ct);
                        }),
                        request,
                        new RequestContext(request),
                        cts.Token);
                });

                Assert.IsNotInstanceOf<BackgroundRequestQueuedException>(cancellation);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Dropped);
            }).GetAwaiter().GetResult();
        }

        private static void AssertExpiryFault(UHttpException failure)
        {
            Assert.AreEqual(UHttpErrorType.Cancelled, failure.HttpError.Type);
            Assert.IsInstanceOf<OperationCanceledException>(failure.InnerException);
            Assert.IsFalse(failure.HttpError.IsRetryable());
        }

        /// <summary>A bridge whose scopes are already expired, as after the platform's expiry signal.</summary>
        internal sealed class ExpiredScopeBridge : IBackgroundExecutionBridge
        {
            public ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                var cts = new CancellationTokenSource();
                cts.Cancel();
                return new ValueTask<IBackgroundExecutionScope>(new ExpiredScope(cts));
            }
        }

        private sealed class ExpiredScope : IBackgroundExecutionScope
        {
            private readonly CancellationTokenSource _cts;

            public ExpiredScope(CancellationTokenSource cts)
            {
                _cts = cts;
                ScopeId = Guid.NewGuid().ToString("N");
                StartedAtUtc = DateTime.UtcNow;
            }

            public string ScopeId { get; }
            public DateTime StartedAtUtc { get; }
            public TimeSpan RemainingBudget => TimeSpan.Zero;
            public CancellationToken ExpirationToken => _cts.Token;

            public ValueTask DisposeAsync()
            {
                _cts.Dispose();
                return default;
            }
        }
    }
}
