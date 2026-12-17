using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Mobile;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// The background replay queue (#984): a queued request raises
    /// <see cref="BackgroundNetworkingInterceptor.RequestQueued"/>, dequeuing hands the copy to the
    /// caller without releasing the deferred work, <see cref="BackgroundNetworkingInterceptor.CompleteReplay"/>
    /// releases it, and every queued copy is disposed when the interceptor (or the client that owns
    /// it) is disposed, or when the queue refuses it.
    /// </summary>
    [TestFixture]
    public class BackgroundReplayTests
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

        [SetUp]
        public void SetUp()
        {
            // The handler-throws test logs on purpose; keep it out of the run log.
            TurboDiagnostics.SetSink(_ => { });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
        }

        [Test]
        public void ExpiredRequest_RaisesRequestQueued_WithKeyAndScope()
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(new RecordingDeferredBridge());
                var raised = new List<BackgroundRequestQueuedEventArgs>();
                object sender = null;
                interceptor.RequestQueued += (s, e) =>
                {
                    sender = s;
                    raised.Add(e);
                };

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/event"));
                var queued = await ExpireAsync<BackgroundRequestQueuedException>(interceptor, request);

                Assert.AreEqual(1, raised.Count);
                Assert.AreSame(interceptor, sender);
                Assert.AreEqual(BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.GET, new Uri("https://example.test/event")), raised[0].ReplayDedupeKey);
                Assert.AreEqual(queued.ReplayDedupeKey, raised[0].ReplayDedupeKey);
                Assert.IsNotNull(raised[0].ScopeId);
                Assert.AreEqual(queued.ScopeId, raised[0].ScopeId);
                Assert.AreEqual(1, interceptor.Queued);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void RequestQueuedHandlerThrows_RequestStillQueued()
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(new RecordingDeferredBridge());
                interceptor.RequestQueued += (s, e) => throw new InvalidOperationException("handler bug");

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/throwing-handler"));
                await ExpireAsync<BackgroundRequestQueuedException>(interceptor, request);

                Assert.AreEqual(1, interceptor.Queued);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ExpiredRequestNotQueued_DoesNotRaiseRequestQueued()
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(new RecordingDeferredBridge(), maxQueued: 1);
                var raised = 0;
                interceptor.RequestQueued += (s, e) => raised++;

                using var first = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/first"));
                await ExpireAsync<BackgroundRequestQueuedException>(interceptor, first);
                using var second = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/second"));
                await ExpireAsync<UHttpException>(interceptor, second);

                Assert.AreEqual(1, raised);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Dequeue_KeepsDeferredWork_CompleteReplayReleasesIt()
        {
            Task.Run(async () =>
            {
                var bridge = new RecordingDeferredBridge();
                using var interceptor = CreateInterceptor(bridge);

                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/complete"));
                await ExpireAsync<BackgroundRequestQueuedException>(interceptor, request);
                CollectionAssert.AreEqual(new[] { BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.GET, new Uri("https://example.test/complete")) }, bridge.Enqueued);

                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                using (replay)
                {
                    Assert.AreEqual(0, interceptor.Queued);
                    CollectionAssert.IsEmpty(bridge.Completed, "dequeue must not cancel the deferred job");
                    Assert.AreEqual(0, interceptor.Replayed);

                    interceptor.CompleteReplay(replay);
                }

                CollectionAssert.AreEqual(new[] { BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.GET, new Uri("https://example.test/complete")) }, bridge.Completed);
                Assert.AreEqual(1, interceptor.Replayed);
                Assert.Throws<ArgumentNullException>(() => interceptor.CompleteReplay(null));
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Dispose_DisposesQueuedCopies_AndReleasesTheirDeferredWork()
        {
            Task.Run(async () =>
            {
                var bridge = new RecordingDeferredBridge();
                var interceptor = CreateInterceptor(bridge);
                var tracker = new BodyTracker();

                using var first = CreatePost("https://example.test/a", tracker);
                using var second = CreatePost("https://example.test/b", tracker);
                await ExpireAsync<BackgroundRequestQueuedException>(interceptor, first);
                await ExpireAsync<BackgroundRequestQueuedException>(interceptor, second);
                Assert.AreEqual(2, interceptor.Queued);
                Assert.AreEqual(2, tracker.Clones);
                Assert.AreEqual(0, tracker.ClonesDisposed);

                interceptor.Dispose();
                interceptor.Dispose();

                Assert.AreEqual(2, tracker.ClonesDisposed, "every queued copy is disposed once");
                Assert.AreEqual(0, tracker.OriginalsDisposed, "the caller's requests stay the caller's");
                Assert.AreEqual(0, interceptor.Queued);
                Assert.IsFalse(interceptor.TryDequeueReplayable(out var none));
                Assert.IsNull(none);
                CollectionAssert.AreEquivalent(
                    new[] { BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.POST, new Uri("https://example.test/a")), BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.POST, new Uri("https://example.test/b")) },
                    bridge.Completed);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ExpiryAfterDispose_IsNotQueued_AndTheCopyIsDisposed()
        {
            Task.Run(async () =>
            {
                var interceptor = CreateInterceptor(new RecordingDeferredBridge());
                var raised = 0;
                interceptor.RequestQueued += (s, e) => raised++;
                interceptor.Dispose();
                var tracker = new BodyTracker();

                using var request = CreatePost("https://example.test/late", tracker);
                await ExpireAsync<UHttpException>(interceptor, request);

                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Dropped);
                Assert.AreEqual(0, raised);
                Assert.AreEqual(tracker.Clones, tracker.ClonesDisposed);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void QueueFull_RefusedCopyIsDisposed()
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(new RecordingDeferredBridge(), maxQueued: 1);
                var tracker = new BodyTracker();

                using var first = CreatePost("https://example.test/kept", tracker);
                await ExpireAsync<BackgroundRequestQueuedException>(interceptor, first);
                using var second = CreatePost("https://example.test/refused", tracker);
                await ExpireAsync<UHttpException>(interceptor, second);

                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(2, tracker.Clones);
                Assert.AreEqual(1, tracker.ClonesDisposed, "the refused copy is disposed, the queued one kept");
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ClientDispose_WithDisposeInterceptors_DisposesQueuedCopies()
        {
            Task.Run(async () =>
            {
                var options = new UHttpClientOptions
                {
                    Transport = new MockTransport(
                        (request, context, ct) => new ValueTask<UHttpResponse>(
                            Task.FromException<UHttpResponse>(new OperationCanceledException(ct))),
                        preferValueTaskHandler: true),
                    DisposeTransport = true,
                    DisposeInterceptors = true
                };
                var interceptor = options.UseBackgroundNetworking(
                    new BackgroundNetworkingPolicy { Enable = true, QueueOnAppPause = true },
                    new BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge());
                var tracker = new BodyTracker();
                var client = new UHttpClient(options);

                using var request = CreatePost("https://example.test/client", tracker);
                await TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
                {
                    using var response = await client.SendBufferedAsync(request);
                });
                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(1, tracker.Clones);
                Assert.AreEqual(0, tracker.ClonesDisposed);

                client.Dispose();

                Assert.AreEqual(1, tracker.ClonesDisposed);
                Assert.AreEqual(0, interceptor.Queued);
            }).GetAwaiter().GetResult();
        }

        private static BackgroundNetworkingInterceptor CreateInterceptor(
            IBackgroundExecutionBridge bridge,
            int maxQueued = 16)
        {
            return new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
            {
                Enable = true,
                QueueOnAppPause = true,
                MaxQueuedRequests = maxQueued
            }, bridge);
        }

        private static UHttpRequest CreatePost(string uri, BodyTracker tracker)
        {
            return UHttpRequest.CreateDerived(
                HttpMethod.POST,
                new Uri(uri),
                headers: null,
                new TrackingBody(tracker, isClone: false),
                ownsContent: true,
                RequestTimeout,
                metadata: null)
                .WithNonIdempotentBackgroundReplay(); // a POST is queued only on opt-in (#986)
        }

        private static Task<T> ExpireAsync<T>(BackgroundNetworkingInterceptor interceptor, UHttpRequest request)
            where T : Exception
        {
            return TestHelpers.AssertThrowsAsync<T>(async () =>
            {
                await TransportDispatchHelper.CollectResponseAsync(
                    interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                    request,
                    new RequestContext(request),
                    CancellationToken.None);
            });
        }

        // Scopes expire at once; records the deferred-work calls.
        private sealed class RecordingDeferredBridge : IBackgroundExecutionBridge, IDeferredBackgroundWorkBridge
        {
            private readonly BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge _scopes =
                new BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge();

            public List<string> Enqueued { get; } = new List<string>();
            public List<string> Completed { get; } = new List<string>();

            public ValueTask<IBackgroundExecutionScope> AcquireAsync(
                RequestContext context,
                CancellationToken cancellationToken)
            {
                return _scopes.AcquireAsync(context, cancellationToken);
            }

            public bool TryEnqueueDeferredWork(string dedupeKey)
            {
                lock (Enqueued)
                    Enqueued.Add(dedupeKey);
                return true;
            }

            public bool TryMarkReplayComplete(string dedupeKey)
            {
                lock (Completed)
                    Completed.Add(dedupeKey);
                return true;
            }
        }

        private sealed class BodyTracker
        {
            private int _clones;
            private int _clonesDisposed;
            private int _originalsDisposed;

            public int Clones => Volatile.Read(ref _clones);
            public int ClonesDisposed => Volatile.Read(ref _clonesDisposed);
            public int OriginalsDisposed => Volatile.Read(ref _originalsDisposed);

            public void OnClone() => Interlocked.Increment(ref _clones);

            public void OnDispose(bool isClone)
            {
                if (isClone)
                    Interlocked.Increment(ref _clonesDisposed);
                else
                    Interlocked.Increment(ref _originalsDisposed);
            }
        }

        // A replayable body whose detached clones report their disposal; it is never read.
        private sealed class TrackingBody : UHttpRequestBody
        {
            private readonly BodyTracker _tracker;
            private readonly bool _isClone;

            public TrackingBody(BodyTracker tracker, bool isClone)
            {
                _tracker = tracker;
                _isClone = isClone;
            }

            public override bool IsEmpty => false;

            public override long? Length => 1;

            public override RequestBodyReplayability Replayability => RequestBodyReplayability.Replayable;

            public override bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            internal override ValueTask<RequestBodyReadSession> OpenReadSessionCoreAsync(CancellationToken ct)
            {
                throw new NotSupportedException("The tracking body is never sent.");
            }

            internal override UHttpRequestBody CloneDetachedCore()
            {
                _tracker.OnClone();
                return new TrackingBody(_tracker, isClone: true);
            }

            protected override void DisposeCore()
            {
                _tracker.OnDispose(_isClone);
            }
        }
    }
}
