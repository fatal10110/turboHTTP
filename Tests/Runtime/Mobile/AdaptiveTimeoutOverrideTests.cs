using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// <see cref="AdaptiveInterceptor"/> sends the request it received, without a copy, and carries the adapted
    /// timeout on the context while the request is dispatched (#979).
    /// </summary>
    [TestFixture]
    public sealed class AdaptiveTimeoutOverrideTests
    {
        private static readonly TimeSpan BaseTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan PoorTimeout = TimeSpan.FromSeconds(20);

        private bool _savedCaptureEnabled;
        private IDisposable _viewer;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            MonitorInterceptor.CaptureEnabled = true;
            _viewer = MonitorInterceptor.AttachViewer();
        }

        [TearDown]
        public void TearDown()
        {
            MonitorInterceptor.ClearHistory();
            _viewer.Dispose();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
        }

        [Test]
        public void Dispatch_SendsTheReceivedRequest_WithTheAdaptedTimeoutOnTheContext()
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var context = new RequestContext(request);
                var calls = 0;

                await Interceptor(DetectorAt(NetworkQuality.Poor)).Wrap((sent, handler, ctx, ct) =>
                {
                    calls++;
                    Assert.AreSame(request, sent, "the request is not copied");
                    Assert.AreSame(request, ctx.Request);
                    Assert.AreEqual(PoorTimeout, ctx.GetEffectiveTimeout(sent));
                    Assert.AreEqual(BaseTimeout, sent.Timeout, "the caller's request is not changed");
                    return Task.CompletedTask;
                })(request, NoOpHttpHandler.Instance, context, CancellationToken.None);

                Assert.AreEqual(1, calls);
                Assert.AreEqual(BaseTimeout, context.GetEffectiveTimeout(request), "the timeout is adapted only during the send");
            });
        }

        [TestCase("throw")]
        [TestCase("fault")]
        [TestCase("cancel")]
        public void FailedDispatch_RemovesTheAdaptedTimeout(string failure)
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var context = new RequestContext(request);
                var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var dispatch = Interceptor(DetectorAt(NetworkQuality.Poor)).Wrap((sent, handler, ctx, ct) =>
                {
                    Assert.AreEqual(PoorTimeout, ctx.GetEffectiveTimeout(sent));
                    return failure == "throw" ? throw new IOException("reset") : (Task)pending.Task;
                })(request, NoOpHttpHandler.Instance, context, CancellationToken.None);

                if (failure == "fault")
                    pending.SetException(new IOException("reset"));
                else if (failure == "cancel")
                    pending.SetCanceled();

                await TestHelpers.AssertThrowsInstanceOfAsync<Exception>(async () => await dispatch);

                Assert.IsNull(context.TimeoutOverride);
                Assert.AreEqual(BaseTimeout, context.GetEffectiveTimeout(request));
                Assert.DoesNotThrow(() => request.ThrowIfDisposed(), "the request stays the caller's");
            });
        }

        [Test]
        public void SecondAttemptOnTheSameContext_AdaptsTheOriginalTimeoutAgain()
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var context = new RequestContext(request);
                var seen = new List<TimeSpan>();
                DispatchFunc next = (sent, handler, ctx, ct) =>
                {
                    seen.Add(ctx.GetEffectiveTimeout(sent));
                    return Task.CompletedTask;
                };

                // As a retry interceptor outside the adaptive one: the network got better, then the policy went off.
                foreach (var quality in new[] { NetworkQuality.Poor, NetworkQuality.Poor, NetworkQuality.Excellent })
                    await Interceptor(DetectorAt(quality)).Wrap(next)(request, NoOpHttpHandler.Instance, context, CancellationToken.None);
                await Interceptor(DetectorAt(NetworkQuality.Poor), enable: false)
                    .Wrap(next)(request, NoOpHttpHandler.Instance, context, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { PoorTimeout, PoorTimeout, TimeSpan.FromSeconds(8), BaseTimeout }, seen);
            });
        }

        [Test]
        public void NestedInterceptors_AdaptTheOuterResult_AndPutItBack()
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var seen = new List<TimeSpan>();
                var inner = Interceptor(DetectorAt(NetworkQuality.Excellent)).Wrap((sent, handler, ctx, ct) =>
                {
                    seen.Add(ctx.GetEffectiveTimeout(sent));
                    return Task.CompletedTask;
                });

                await Interceptor(DetectorAt(NetworkQuality.Poor)).Wrap(async (sent, handler, ctx, ct) =>
                {
                    await inner(sent, handler, ctx, ct);
                    seen.Add(ctx.GetEffectiveTimeout(sent));
                })(request, NoOpHttpHandler.Instance, new RequestContext(request), CancellationToken.None);

                CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(16), PoorTimeout }, seen);
            });
        }

        [TestCase(1L)]
        [TestCase(3L)]
        public void FewTicksOnAnExcellentNetwork_StayPositive(long ticks)
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(
                    HttpMethod.GET, new Uri("https://example.test/adaptive"), timeout: TimeSpan.FromTicks(ticks));
                var sentTimeout = TimeSpan.Zero;
                var interceptor = new AdaptiveInterceptor(
                    new AdaptivePolicy { Enable = true, MinTimeout = TimeSpan.Zero },
                    DetectorAt(NetworkQuality.Excellent));

                await interceptor.Wrap((sent, handler, ctx, ct) =>
                {
                    sentTimeout = ctx.GetEffectiveTimeout(sent);
                    return Task.CompletedTask;
                })(request, NoOpHttpHandler.Instance, new RequestContext(request), CancellationToken.None);

                Assert.That(sentTimeout, Is.GreaterThan(TimeSpan.Zero).And.LessThanOrEqualTo(TimeSpan.FromTicks(ticks)));
            });
        }

        [Test]
        public void ContextState_KeepsTheValueTypes()
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var context = new RequestContext(request);
                var detector = DetectorAt(NetworkQuality.Poor);

                await Interceptor(detector).Wrap((sent, handler, ctx, ct) => Task.CompletedTask)(
                    request, NoOpHttpHandler.Instance, context, CancellationToken.None);

                Assert.AreEqual(NetworkQuality.Poor, context.GetState("adaptive.quality", NetworkQuality.Good));
                Assert.AreEqual(2.0, context.GetState("adaptive.timeout_multiplier", 0.0));
                Assert.AreEqual(detector.GetSnapshot().SampleCount, context.GetState("adaptive.sample_count", -1));
            });
        }

        [Test]
        public void ContextState_ReusesTheBoxedValues()
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var dispatch = Interceptor(DetectorAt(NetworkQuality.Poor))
                    .Wrap((sent, handler, ctx, ct) => Task.CompletedTask);
                var first = new RequestContext(request);
                var second = new RequestContext(request);

                await dispatch(request, NoOpHttpHandler.Instance, first, CancellationToken.None);
                await dispatch(request, NoOpHttpHandler.Instance, second, CancellationToken.None);

                foreach (var key in new[] { "adaptive.quality", "adaptive.timeout_multiplier", "adaptive.sample_count" })
                    Assert.AreSame(first.State[key], second.State[key], key);
            });
        }

        [Test]
        public void ExpiredAdaptedTimeout_IsInTheErrorAndInTheMonitor()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                transport.EnqueueResponse(delay: TimeSpan.FromMinutes(5));
                var options = new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true,
                    DefaultTimeout = TimeSpan.FromMilliseconds(25),
                    Interceptors = new List<IHttpInterceptor>
                    {
                        Interceptor(DetectorAt(NetworkQuality.Poor)),
                        new MonitorInterceptor()
                    }
                };
                using var client = new UHttpClient(options);

                // The monitor stores its event after the caller got the error.
                var captured = new TaskCompletionSource<HttpMonitorEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                Action<HttpMonitorEvent> onCaptured = evt =>
                {
                    if (evt != null && evt.Url.Contains("/adaptive-monitor"))
                        captured.TrySetResult(evt);
                };
                MonitorInterceptor.OnRequestCaptured += onCaptured;
                UHttpException error;
                HttpMonitorEvent monitored;
                try
                {
                    error = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                    {
                        using var response = await client.Get("https://example.test/adaptive-monitor").SendBufferedAsync();
                    });
                    monitored = await captured.Task;
                }
                finally
                {
                    MonitorInterceptor.OnRequestCaptured -= onCaptured;
                }

                Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                StringAssert.Contains("timed out after 0.05s", error.HttpError.Message);
                StringAssert.Contains("timed out after 0.05s", monitored.Error);
            });
        }

        [Test]
        public void BackgroundRevalidation_KeepsTheAdaptedTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var revalidated = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
                var calls = 0;
                using var transport = new MockTransport((sent, ctx, ct) =>
                {
                    if (Interlocked.Increment(ref calls) == 2)
                        revalidated.TrySetResult(ctx.GetEffectiveTimeout(sent));
                    var headers = new HttpHeaders();
                    headers.Set("ETag", "\"v1\"");
                    headers.Set("Cache-Control", "max-age=0, stale-while-revalidate=600");
                    return new ValueTask<UHttpResponse>(
                        new UHttpResponse(HttpStatusCode.OK, headers, new byte[] { 1 }, TimeSpan.Zero, sent));
                });
                using var cache = new CacheInterceptor(new CachePolicy { Storage = new MemoryCacheStorage() });
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DefaultTimeout = BaseTimeout,
                    Interceptors = new List<IHttpInterceptor> { Interceptor(DetectorAt(NetworkQuality.Poor)), cache }
                });

                using (await client.Get("https://example.test/cached").SendBufferedAsync())
                {
                }

                using var stale = await client.Get("https://example.test/cached").SendBufferedAsync();

                Assert.AreEqual("STALE", stale.Headers.Get("X-Cache"));
                Assert.AreEqual(PoorTimeout, await revalidated.Task);
            });
        }

        private static UHttpRequest NewRequest() =>
            new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/adaptive"), timeout: BaseTimeout);

        private static AdaptiveInterceptor Interceptor(NetworkQualityDetector detector, bool enable = true) =>
            new AdaptiveInterceptor(
                new AdaptivePolicy { Enable = enable, MinTimeout = TimeSpan.FromMilliseconds(1), MaxTimeout = TimeSpan.FromMinutes(5) },
                detector);

        private static NetworkQualityDetector DetectorAt(NetworkQuality quality)
        {
            var poor = quality == NetworkQuality.Poor;
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 16; i++)
                detector.AddSample(new NetworkQualitySample(poor ? 2000 : 50, poor ? 2000 : 50, poor, poor, 0, !poor));

            Assert.AreEqual(quality, detector.GetSnapshot().Quality, "detector setup");
            return detector;
        }
    }
}
