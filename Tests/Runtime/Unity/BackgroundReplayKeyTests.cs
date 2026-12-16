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
    /// The default background replay key (#990) is persisted by deferred work (WorkManager input
    /// data and unique work name on Android) and exposed on the queued exception and event, so it
    /// must not carry the URL: it is <c>"sha256:"</c> and the hex SHA-256 of the method and URL.
    /// Identical method and URL still give the same key, so deferred work stays deduplicated.
    /// </summary>
    [TestFixture]
    public class BackgroundReplayKeyTests
    {
        private const string SecretUrl = "https://alice:hunter2@example.test/expire?token=secret123&id=42";

        [SetUp]
        public void SetUp()
        {
            TurboDiagnostics.SetSink(_ => { });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
        }

        [Test]
        public void DefaultKey_UrlWithQueryTokenAndUserInfo_IsNotExposedOrPersisted()
        {
            Task.Run(async () =>
            {
                var bridge = new RecordingDeferredBridge();
                using var interceptor = CreateInterceptor(bridge);
                var raised = new List<BackgroundRequestQueuedEventArgs>();
                interceptor.RequestQueued += (s, e) => raised.Add(e);

                using var request = new UHttpRequest(HttpMethod.GET, new Uri(SecretUrl));
                var queued = await ExpireAsync(interceptor, request);

                Assert.AreEqual(1, raised.Count);
                Assert.AreEqual(1, bridge.Enqueued.Count);
                foreach (var key in new[] { queued.ReplayDedupeKey, raised[0].ReplayDedupeKey, bridge.Enqueued[0] })
                {
                    AssertCarriesNoUrl(key);
                    Assert.AreEqual(queued.ReplayDedupeKey, key);
                }

                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                using (replay)
                    interceptor.CompleteReplay(replay);

                CollectionAssert.AreEqual(bridge.Enqueued, bridge.Completed,
                    "the replay must release the deferred work by the same key");
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void DefaultKey_SameMethodAndUrl_GivesSameKey()
        {
            Task.Run(async () =>
            {
                var bridge = new RecordingDeferredBridge();
                using var interceptor = CreateInterceptor(bridge);

                using var first = new UHttpRequest(HttpMethod.GET, new Uri(SecretUrl));
                var firstQueued = await ExpireAsync(interceptor, first);
                using var second = new UHttpRequest(HttpMethod.GET, new Uri(SecretUrl));
                var secondQueued = await ExpireAsync(interceptor, second);

                Assert.AreEqual(firstQueued.ReplayDedupeKey, secondQueued.ReplayDedupeKey);
                Assert.AreEqual(2, bridge.Enqueued.Count);
                Assert.AreEqual(bridge.Enqueued[0], bridge.Enqueued[1]);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void DefaultKey_DiffersByMethodAndUrl()
        {
            var get = BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.GET, new Uri(SecretUrl));
            var post = BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(HttpMethod.POST, new Uri(SecretUrl));
            var otherQuery = BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(
                HttpMethod.GET,
                new Uri("https://alice:hunter2@example.test/expire?token=other&id=42"));

            Assert.AreNotEqual(get, post);
            Assert.AreNotEqual(get, otherQuery);
            Assert.AreNotEqual(post, otherQuery);
        }

        [Test]
        public void DefaultKey_IsStableAcrossVersions()
        {
            // Deferred work outlives the process; a key computed by a later build must still match
            // a job a previous build persisted. sha256("GET\nhttps://example.test/event").
            Assert.AreEqual(
                "sha256:ffe81738080bf2b2f190c31fb1d0aa18442874e061cac9ddfb497b4432f0ee80",
                BackgroundNetworkingInterceptor.ComputeDefaultReplayDedupeKey(
                    HttpMethod.GET,
                    new Uri("https://example.test/event")));
        }

        [Test]
        public void ExplicitKey_IsUsedAsGiven()
        {
            Task.Run(async () =>
            {
                var bridge = new RecordingDeferredBridge();
                using var interceptor = CreateInterceptor(bridge);

                using var request = new UHttpRequest(HttpMethod.GET, new Uri(SecretUrl))
                    .WithBackgroundReplayKey("sync-inbox");
                var queued = await ExpireAsync(interceptor, request);

                Assert.AreEqual("sync-inbox", queued.ReplayDedupeKey);
                CollectionAssert.AreEqual(new[] { "sync-inbox" }, bridge.Enqueued);
            }).GetAwaiter().GetResult();
        }

        private static void AssertCarriesNoUrl(string key)
        {
            Assert.IsNotNull(key);
            StringAssert.StartsWith("sha256:", key);
            Assert.AreEqual("sha256:".Length + 64, key.Length);
            foreach (var fragment in new[] { "secret123", "hunter2", "alice", "token", "example.test", "https", "?" })
                StringAssert.DoesNotContain(fragment, key);
        }

        private static BackgroundNetworkingInterceptor CreateInterceptor(IBackgroundExecutionBridge bridge)
        {
            return new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
            {
                Enable = true,
                QueueOnAppPause = true,
                MaxQueuedRequests = 16
            }, bridge);
        }

        private static Task<BackgroundRequestQueuedException> ExpireAsync(
            BackgroundNetworkingInterceptor interceptor,
            UHttpRequest request)
        {
            return TestHelpers.AssertThrowsAsync<BackgroundRequestQueuedException>(async () =>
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
    }
}
