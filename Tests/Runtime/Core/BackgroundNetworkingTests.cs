using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity.Mobile;
using TurboHTTP.Unity.Mobile.Android;

namespace TurboHTTP.Tests.Core
{
    [TestFixture]
    public class BackgroundNetworkingTests
    {
        [Test]
        public void PolicyDisabled_NoBehaviorChange()
        {
            Task.Run(async () =>
            {
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = false
                });

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/a"));
                var context = new RequestContext(request);
                var transport = new MockTransport();

                using var response = await TransportDispatchHelper.CollectResponseAsync(
                    interceptor.Wrap(transport.DispatchAsync),
                    request,
                    context,
                    CancellationToken.None);

                Assert.IsTrue(response.IsSuccessStatusCode);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ReplayUnsafeBody_Rejected()
        {
            Task.Run(async () =>
            {
                var bridge = new FakeBackgroundExecutionBridge(expireImmediately: true);
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    RequireReplayableBodyForQueue = true
                }, bridge);

                using var stream = new NonSeekableStream(Encoding.UTF8.GetBytes("post"));
                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/post"))
                    .WithStreamBody(stream, contentLength: 4, leaveOpen: true);
                var context = new RequestContext(request);

                try
                {
                    var failure = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                    {
                        await TransportDispatchHelper.CollectResponseAsync(
                            interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                            request,
                            context,
                            CancellationToken.None);
                    });

                    // Expired and not queued: a fault with the cancellation as inner (#985).
                    Assert.AreEqual(UHttpErrorType.Cancelled, failure.HttpError.Type);
                    Assert.IsInstanceOf<OperationCanceledException>(failure.InnerException);
                    Assert.AreEqual(0, interceptor.Queued);
                    Assert.AreEqual(1, interceptor.Dropped);
                }
                finally
                {
                    request.Dispose();
                }
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void NoBridge_Cancellation_DoesNotQueue()
        {
            Task.Run(async () =>
            {
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    RequireReplayableBodyForQueue = true
                });

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/cancel-no-bridge"));
                var context = new RequestContext(request);

                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                        request,
                        context,
                        CancellationToken.None);
                });

                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Expired);
                Assert.AreEqual(0, interceptor.Dropped);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void IosExpiration_TriggersQueue()
        {
            Task.Run(async () =>
            {
                var bridge = new FakeBackgroundExecutionBridge(expireImmediately: true);
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    RequireReplayableBodyForQueue = true
                }, bridge);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/get"));
                var context = new RequestContext(request);

                var queued = await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                        request,
                        context,
                        CancellationToken.None);
                });

                Assert.AreEqual(BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.GET, new Uri("https://example.test/get")), queued.ReplayDedupeKey);
                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Expired);
                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                Assert.AreEqual(HttpMethod.GET, replay.Method);
                Assert.AreEqual(0, interceptor.Replayed, "dequeue alone is not a replay");
                interceptor.CompleteReplay(replay);
                replay.Dispose();
                Assert.AreEqual(1, interceptor.Replayed);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void UserCancellation_DoesNotQueueWhenScopeActive()
        {
            Task.Run(async () =>
            {
                var bridge = new FakeBackgroundExecutionBridge(expireImmediately: false);
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    RequireReplayableBodyForQueue = true
                }, bridge);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/cancel"));
                var context = new RequestContext(request);
                using var cts = new CancellationTokenSource();

                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap(async (req, handler, ctx, ct) =>
                        {
                            cts.Cancel();
                            ct.ThrowIfCancellationRequested();
                            await Task.Yield();
                        }),
                        request,
                        context,
                        cts.Token);
                });

                Assert.AreEqual(0, interceptor.Queued);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void AndroidQueue_DeduplicatesWorkId()
        {
            var bridge = new AndroidBackgroundWorkBridge(new AndroidBackgroundWorkConfig
            {
                EnableDeferredWork = true,
                MaxQueuedRequests = 10
            });

            Assert.IsTrue(bridge.TryEnqueueDeferredWork("same-key"));
            Assert.IsFalse(bridge.TryEnqueueDeferredWork("same-key"));
            Assert.IsTrue(bridge.TryMarkReplayComplete("same-key"));
            Assert.IsTrue(bridge.TryEnqueueDeferredWork("same-key"));
        }

        [Test]
        public void ClientSendAsync_PreservesQueuedBackgroundException()
        {
            Task.Run(async () =>
            {
                var bridge = new FakeBackgroundExecutionBridge(expireImmediately: true);
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    RequireReplayableBodyForQueue = true
                }, bridge);

                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(
                        (request, context, ct) => new ValueTask<UHttpResponse>(
                            Task.FromException<UHttpResponse>(new OperationCanceledException(ct))),
                        preferValueTaskHandler: true),
                    DisposeTransport = true,
                    Interceptors = new System.Collections.Generic.List<IHttpInterceptor> { interceptor }
                });

                var ex = await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await client.Get("https://example.test/client-queue").SendBufferedAsync();
                });

                Assert.AreEqual(BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.GET, new Uri("https://example.test/client-queue")), ex.ReplayDedupeKey);
                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                Assert.AreEqual(HttpMethod.GET, replay.Method);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void DeferredBridge_ReceivesEnqueueAndReplaySignals()
        {
            Task.Run(async () =>
            {
                var bridge = new FakeDeferredBridge();
                var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true
                }, bridge);

                var request = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("https://example.test/deferred"),
                    metadata: new System.Collections.Generic.Dictionary<string, object>
                    {
                        [RequestMetadataKeys.BackgroundReplayDedupeKey] = "replay-key"
                    });

                var context = new RequestContext(request);

                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                        request,
                        context,
                        CancellationToken.None);
                });

                Assert.AreEqual(1, bridge.EnqueueCalls);
                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                Assert.AreEqual(0, bridge.CompleteCalls, "the deferred job stays until the replay completes");
                interceptor.CompleteReplay(replay);
                replay.Dispose();
                Assert.AreEqual(1, bridge.CompleteCalls);
            }).GetAwaiter().GetResult();
        }

        private sealed class FakeBackgroundExecutionBridge : IBackgroundExecutionBridge
        {
            private readonly bool _expireImmediately;

            public FakeBackgroundExecutionBridge(bool expireImmediately)
            {
                _expireImmediately = expireImmediately;
            }

            public ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (_expireImmediately)
                    cts.Cancel();

                IBackgroundExecutionScope scope = new FakeScope(cts);
                return new ValueTask<IBackgroundExecutionScope>(scope);
            }
        }

        private sealed class FakeScope : IBackgroundExecutionScope
        {
            private readonly CancellationTokenSource _cts;

            public FakeScope(CancellationTokenSource cts)
            {
                _cts = cts;
                ScopeId = Guid.NewGuid().ToString("N");
                StartedAtUtc = DateTime.UtcNow;
            }

            public string ScopeId { get; }
            public DateTime StartedAtUtc { get; }
            public TimeSpan RemainingBudget => _cts.IsCancellationRequested
                ? TimeSpan.Zero
                : TimeSpan.FromSeconds(10);
            public CancellationToken ExpirationToken => _cts.Token;

            public ValueTask DisposeAsync()
            {
                _cts.Cancel();
                _cts.Dispose();
                return default;
            }
        }

        private sealed class FakeDeferredBridge : IBackgroundExecutionBridge, IDeferredBackgroundWorkBridge
        {
            public int EnqueueCalls { get; private set; }
            public int CompleteCalls { get; private set; }

            public ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.Cancel();
                IBackgroundExecutionScope scope = new FakeScope(cts);
                return new ValueTask<IBackgroundExecutionScope>(scope);
            }

            public bool TryEnqueueDeferredWork(string dedupeKey)
            {
                EnqueueCalls++;
                return true;
            }

            public bool TryMarkReplayComplete(string dedupeKey)
            {
                CompleteCalls++;
                return true;
            }
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] buffer)
                : base(buffer, writable: false)
            {
            }

            public override bool CanSeek => false;
        }
    }
}
