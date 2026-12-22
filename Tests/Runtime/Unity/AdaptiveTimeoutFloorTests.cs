using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// A shortened timeout never rounds down to zero, which is not a valid request timeout:
    /// <see cref="UHttpRequest.CreateDerived(TimeSpan)"/> rejects it (#978).
    /// </summary>
    [TestFixture]
    public class AdaptiveTimeoutFloorTests
    {
        [TestCase(0L)]
        [TestCase(-1L)]
        public void AdaptTimeout_FewTicksWithoutPositiveMinTimeout_StaysPositive(long minTimeoutTicks)
        {
            for (long ticks = 1; ticks <= 10; ticks++)
            {
                var timeout = TimeSpan.FromTicks(ticks);

                var adapted = AdaptiveInterceptor.AdaptTimeout(
                    timeout,
                    0.8,
                    TimeSpan.FromTicks(minTimeoutTicks),
                    TimeSpan.Zero);

                Assert.Greater(adapted, TimeSpan.Zero, "timeout of " + ticks + " ticks");
                Assert.LessOrEqual(adapted, timeout, "timeout of " + ticks + " ticks is not lengthened");
            }
        }

        [Test]
        public void Dispatch_ExcellentNetworkWithZeroMinTimeout_SendsPositiveTimeout()
        {
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 3; i++)
            {
                detector.AddSample(new NetworkQualitySample(
                    latencyMs: 50,
                    totalDurationMs: 50,
                    wasTimeout: false,
                    wasTransportFailure: false,
                    bytesTransferred: 0,
                    wasSuccess: true));
            }

            Assert.AreEqual(NetworkQuality.Excellent, detector.GetSnapshot().Quality, "detector setup");

            var interceptor = new AdaptiveInterceptor(
                new AdaptivePolicy { Enable = true, MinTimeout = TimeSpan.Zero },
                detector);

            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(
                    HttpMethod.GET,
                    new Uri("https://example.test/adaptive"),
                    timeout: TimeSpan.FromTicks(1));
                var context = new RequestContext(request);
                var sent = TimeSpan.Zero;

                await interceptor.Wrap((req, handler, ctx, ct) =>
                {
                    sent = req.Timeout;
                    return Task.CompletedTask;
                })(request, new NullHandler(), context, CancellationToken.None);

                Assert.AreEqual(TimeSpan.FromTicks(1), sent);
                Assert.AreSame(request, context.Request, "the caller's request is on the context after the send");
            });
        }

        private sealed class NullHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
