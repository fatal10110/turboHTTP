using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// A <see cref="MonitorInterceptor"/> created with a <see cref="MonitorCaptureStore"/> has its own settings,
    /// history and byte budgets; the static API keeps serving the shared ones (#1605).
    /// </summary>
    [TestFixture]
    public class MonitorCaptureStoreTests
    {
        private const string TextBody = "0123456789abcdef";

        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            MonitorInterceptor.RedactionPolicy = null;
            MonitorInterceptor.ClearHistory();
        }

        [TearDown]
        public void TearDown()
        {
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
            MonitorInterceptor.RedactionPolicy = null;
            MonitorInterceptor.ClearHistory();
        }

        [Test]
        public void TwoClients_WithDifferentSettings_CaptureIntoSeparateHistories()
        {
            AssertAsync.Run(async () =>
            {
                MonitorInterceptor.CaptureEnabled = true;
                MonitorInterceptor.CaptureWithoutViewer = true;
                var strict = new MonitorCaptureStore
                {
                    MaxCaptureSizeBytes = 4,
                    RedactionPolicy = RedactionPolicy.Default.WithSensitiveHeaders("X-Tenant")
                };
                var open = new MonitorCaptureStore
                {
                    RedactionPolicy = RedactionPolicy.None,
                    HeaderValueTransform = (name, value) => name == "X-Tenant" ? value + "-seen" : value
                };

                using var strictClient = CreateClient(new MonitorInterceptor(strict));
                using var openClient = CreateClient(new MonitorInterceptor(open));
                using var sharedClient = CreateClient(new MonitorInterceptor());
                await SendAsync(strictClient, "https://example.test/strict?token=s1");
                await SendAsync(openClient, "https://example.test/open?token=s2");
                await SendAsync(openClient, "https://example.test/open-again?token=s3");
                await SendAsync(sharedClient, "https://example.test/shared?token=s4");

                var strictHistory = Snapshot(strict);
                Assert.AreEqual(1, strictHistory.Count);
                Assert.That(strictHistory[0].Url, Does.Contain("/strict"));
                Assert.That(strictHistory[0].Url, Does.Not.Contain("s1"));
                Assert.AreEqual(RedactionPolicy.RedactedValue, strictHistory[0].RequestHeaders["X-Tenant"]);
                Assert.AreEqual("0123", Encoding.UTF8.GetString(strictHistory[0].ResponseBody.ToArray()));
                Assert.IsTrue(strictHistory[0].IsResponseBodyTruncated);

                var openHistory = Snapshot(open);
                Assert.AreEqual(2, openHistory.Count);
                Assert.AreEqual("https://example.test/open?token=s2", openHistory[0].Url);
                Assert.AreEqual("https://example.test/open-again?token=s3", openHistory[1].Url);
                Assert.AreEqual("acme-seen", openHistory[0].RequestHeaders["X-Tenant"]);
                Assert.AreEqual(TextBody, openHistory[0].GetResponseBodyAsString());
                Assert.IsFalse(openHistory[0].IsResponseBodyTruncated);

                var sharedHistory = new List<HttpMonitorEvent>();
                MonitorInterceptor.GetHistorySnapshot(sharedHistory);
                Assert.AreEqual(1, sharedHistory.Count);
                Assert.That(sharedHistory[0].Url, Does.Contain("/shared"));
                Assert.That(sharedHistory[0].Url, Does.Not.Contain("s4"));
                Assert.AreEqual("acme", sharedHistory[0].RequestHeaders["X-Tenant"]);
                Assert.AreEqual(TextBody, sharedHistory[0].GetResponseBodyAsString());
            });
        }

        [Test]
        public void NewStore_RedactsByDefault_WhateverTheSharedPolicyIs()
        {
            AssertAsync.Run(async () =>
            {
                MonitorInterceptor.RedactionPolicy = RedactionPolicy.None;
                var store = new MonitorCaptureStore();
                Assert.AreSame(RedactionPolicy.Default, store.RedactionPolicy);

                store.RedactionPolicy = RedactionPolicy.None;
                store.RedactionPolicy = null;
                Assert.AreSame(RedactionPolicy.Default, store.RedactionPolicy, "null restores redaction");

                using var client = CreateClient(new MonitorInterceptor(store));
                await SendAsync(client, "https://example.test/a?token=secret");

                Assert.That(Snapshot(store)[0].Url, Does.Not.Contain("secret"));
                Assert.AreSame(RedactionPolicy.None, MonitorInterceptor.RedactionPolicy);
            });
        }

        [Test]
        public void StoreCaptureSwitch_IsIndependentOfTheSharedSwitches()
        {
            AssertAsync.Run(async () =>
            {
                MonitorInterceptor.CaptureEnabled = false;
                MonitorInterceptor.CaptureWithoutViewer = false;
                var store = new MonitorCaptureStore();
                using var client = CreateClient(new MonitorInterceptor(store));

                await SendAsync(client, "https://example.test/on");
                Assert.AreEqual(1, store.HistoryCount);

                store.CaptureEnabled = false;
                MonitorInterceptor.CaptureEnabled = true;
                MonitorInterceptor.CaptureWithoutViewer = true;
                await SendAsync(client, "https://example.test/off");

                Assert.AreEqual(1, store.HistoryCount);
                Assert.AreEqual(0, MonitorInterceptor.HistoryCount);
            });
        }

        [Test]
        public void HistoryLimits_EvictOnlyFromTheirOwnStore()
        {
            AssertAsync.Run(async () =>
            {
                var small = new MonitorCaptureStore { HistoryCapacity = 2 };
                var large = new MonitorCaptureStore();
                using var smallClient = CreateClient(new MonitorInterceptor(small));
                using var largeClient = CreateClient(new MonitorInterceptor(large));
                for (var i = 0; i < 3; i++)
                {
                    await SendAsync(smallClient, "https://example.test/" + i);
                    await SendAsync(largeClient, "https://example.test/" + i);
                }

                Assert.AreEqual(2, small.HistoryCount);
                Assert.AreEqual("https://example.test/1", Snapshot(small)[0].Url);
                Assert.AreEqual(3, large.HistoryCount);

                var largeBytes = large.TotalCapturedBytes;
                Assert.That(largeBytes, Is.GreaterThan(1024), "three events exceed the minimum budget");
                small.MaxTotalCaptureBytes = 0;
                Assert.AreEqual(1024, small.MaxTotalCaptureBytes);
                Assert.That(small.TotalCapturedBytes, Is.LessThanOrEqualTo(1024));
                Assert.AreEqual(largeBytes, large.TotalCapturedBytes);

                large.MaxTotalCaptureBytes = 1024;
                Assert.That(large.HistoryCount, Is.LessThan(3), "lowering the budget evicts at once");
            });
        }

        [Test]
        public void StreamedCaptures_ReserveFromAndReleaseToTheirOwnBudget()
        {
            AssertAsync.Run(async () =>
            {
                var sharedBefore = MonitorInterceptor.InFlightCaptureBytes;
                var small = new MonitorCaptureStore { MaxTotalCaptureBytes = 1024 };
                var large = new MonitorCaptureStore();

                // Each capture buffers at most max(budget / 4, detection sample) = 512 bytes, so two use up 1 KB.
                var first = await StartStreamAsync(small);
                var second = await StartStreamAsync(small);
                var starved = await StartStreamAsync(small);
                var other = await StartStreamAsync(large);

                Assert.AreEqual(1024, small.History.InFlightCaptureBytes);
                Assert.AreEqual(2048, large.History.InFlightCaptureBytes, "another store's budget is untouched");
                Assert.AreEqual(sharedBefore, MonitorInterceptor.InFlightCaptureBytes);

                await first.DisposeAsync();
                Assert.AreEqual(512, small.History.InFlightCaptureBytes);
                Assert.AreEqual(2048, large.History.InFlightCaptureBytes);

                second.Abort();
                await starved.DisposeAsync();
                await other.DisposeAsync();
                Assert.AreEqual(0, small.History.InFlightCaptureBytes);
                Assert.AreEqual(0, large.History.InFlightCaptureBytes);
                Assert.AreEqual(sharedBefore, MonitorInterceptor.InFlightCaptureBytes);
            });
        }

        [Test]
        public void EventAndClear_ConcernOnlyTheirOwnStore()
        {
            AssertAsync.Run(async () =>
            {
                var first = new MonitorCaptureStore();
                var second = new MonitorCaptureStore();
                var firstEvents = new List<HttpMonitorEvent>();
                var secondEvents = new List<HttpMonitorEvent>();
                var sharedEvents = new List<HttpMonitorEvent>();
                Action<HttpMonitorEvent> onShared = sharedEvents.Add;
                first.OnRequestCaptured += firstEvents.Add;
                second.OnRequestCaptured += secondEvents.Add;
                MonitorInterceptor.OnRequestCaptured += onShared;
                try
                {
                    using var firstClient = CreateClient(new MonitorInterceptor(first));
                    using var secondClient = CreateClient(new MonitorInterceptor(second));
                    await SendAsync(firstClient, "https://example.test/first");
                    await SendAsync(secondClient, "https://example.test/second");
                    first.ClearHistory();

                    Assert.AreEqual(2, firstEvents.Count);
                    Assert.AreEqual("https://example.test/first", firstEvents[0].Url);
                    Assert.IsNull(firstEvents[1], "clearing raises a structural update");
                    Assert.AreEqual(1, secondEvents.Count);
                    Assert.AreEqual(0, sharedEvents.Count);
                    Assert.AreEqual(0, first.HistoryCount);
                    Assert.AreEqual(1, second.HistoryCount);

                    MonitorInterceptor.ClearHistory();
                    Assert.AreEqual(1, sharedEvents.Count);
                    Assert.AreEqual(1, second.HistoryCount);
                }
                finally
                {
                    MonitorInterceptor.OnRequestCaptured -= onShared;
                }

                MonitorInterceptor.ClearHistory();
                Assert.AreEqual(1, sharedEvents.Count, "the static event unsubscribes");
            });
        }

        [Test]
        public void CaptureFailures_GoToTheLoggerOfTheirStore_WithItsOwnThrottle()
        {
            AssertAsync.Run(async () =>
            {
                var firstLog = new List<string>();
                var secondLog = new List<string>();
                var first = CreateFailingStore(firstLog);
                var second = CreateFailingStore(secondLog);
                using var firstClient = CreateClient(new MonitorInterceptor(first));
                using var secondClient = CreateClient(new MonitorInterceptor(second));

                await SendAsync(firstClient, "https://example.test/first");
                await SendAsync(secondClient, "https://example.test/second");

                Assert.AreEqual(1, firstLog.Count);
                Assert.AreEqual(1, secondLog.Count, "the first store's cooldown does not silence the second");
                Assert.That(firstLog[0], Does.Contain(nameof(InvalidOperationException)));
                Assert.That(firstLog[0], Does.Not.Contain("transform text"));
                Assert.AreEqual(1, first.HistoryCount);
            });
        }

        [Test]
        public void NullArguments_Throw()
        {
            Assert.Throws<ArgumentNullException>(() => new MonitorInterceptor(null));
            Assert.Throws<ArgumentNullException>(() => new MonitorCaptureStore().GetHistorySnapshot(null));
        }

#if UNITY_EDITOR // the registration is compiled only in the Editor (#1060)
        [Test]
        public void EditorRegistration_AddsNoSharedMonitor_ToAClientWithItsOwnStore()
        {
            var configured = new IHttpInterceptor[] { new MonitorInterceptor(new MonitorCaptureStore()) };

            Assert.IsNull(ObservabilityModuleRegistration.CreateMonitorInterceptor(configured));
        }
#endif

        private static MonitorCaptureStore CreateFailingStore(List<string> log)
        {
            return new MonitorCaptureStore
            {
                HeaderValueTransform = (name, value) => throw new InvalidOperationException("transform text"),
                DiagnosticLogger = log.Add
            };
        }

        private static UHttpClient CreateClient(MonitorInterceptor monitor)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "text/plain");
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes(TextBody)),
                Interceptors = new List<IHttpInterceptor> { monitor }
            });
        }

        private static async Task SendAsync(UHttpClient client, string url)
        {
            using (await client.Get(url).WithHeader("X-Tenant", "acme").SendBufferedAsync())
            {
            }
        }

        private static List<HttpMonitorEvent> Snapshot(MonitorCaptureStore store)
        {
            var history = new List<HttpMonitorEvent>();
            store.GetHistorySnapshot(history);
            return history;
        }

        /// <summary>Starts a 2 KB streamed text response and reads it to the end without disposing it.</summary>
        private static async Task<IResponseBodySource> StartStreamAsync(MonitorCaptureStore store)
        {
            IResponseBodySource observed = null;
            var chunk = new byte[2048];
            for (var i = 0; i < chunk.Length; i++)
                chunk[i] = (byte)'a';
            var source = new MockResponseBodySource(
                new List<ReadOnlyMemory<byte>> { chunk }, chunk.Length, HttpHeaders.Empty, exposeBufferedData: false);

            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/stream"));
            var context = new RequestContext(request);
            var send = new MonitorInterceptor(store).Wrap(
                async (req, handler, ctx, ct) =>
                {
                    handler.OnRequestStart(req, ctx);
                    await handler.OnResponseStartAsync(200, new HttpHeaders(), source, ctx);
                });
            await send(request, new BodyCapturingHandler(body => observed = body), context, CancellationToken.None);

            var buffer = new byte[chunk.Length];
            while (await observed.ReadAsync(buffer, CancellationToken.None) > 0)
            {
            }

            return observed;
        }

        private sealed class BodyCapturingHandler : IHttpHandler
        {
            private readonly Action<IResponseBodySource> _onBody;

            internal BodyCapturingHandler(Action<IResponseBodySource> onBody)
            {
                _onBody = onBody;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                _onBody(body);
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
