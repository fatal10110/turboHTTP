using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// #976: only timeouts and transport failures count against network quality, and one isolated
    /// failure does not change the quality class. #977: the adapted timeout never shortens the
    /// request's own (default) timeout for multipliers &gt;= 1 and leaves infinite timeouts alone.
    /// </summary>
    [TestFixture]
    public class AdaptiveDetectorTests
    {
        private static NetworkQualitySample Ok(double latencyMs) =>
            new NetworkQualitySample(latencyMs, latencyMs, false, false, 100, true);

        private static NetworkQualitySample TimedOut(double latencyMs = 30000) =>
            new NetworkQualitySample(latencyMs, latencyMs, true, true, 0, false);

        private static NetworkQualitySample TransportFailure() =>
            new NetworkQualitySample(40, 40, false, true, 0, false);

        // #976 -------------------------------------------------------------------------------

        [TestCase(HttpStatusCode.NotFound)]
        [TestCase(HttpStatusCode.InternalServerError)]
        [TestCase(HttpStatusCode.Unauthorized)]
        [TestCase(HttpStatusCode.MovedPermanently)]
        public void Handler_ResponseWithStatusLine_IsSuccessSample(HttpStatusCode status)
        {
            AssertAsync.Run(async () =>
            {
                var detector = new NetworkQualityDetector();
                var transport = new MockTransport(status, new HttpHeaders(), new byte[16]);
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[] { new AdaptiveInterceptor(new AdaptivePolicy { Enable = true }, detector) },
                    transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/missing"));

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(status, response.StatusCode);
                Assert.IsTrue(detector.TryGetLatestSample(out var sample));
                Assert.IsTrue(sample.WasSuccess, "a 3xx/4xx/5xx response is a normal response, not a network failure");
                Assert.IsFalse(sample.WasTimeout);
                Assert.IsFalse(sample.WasTransportFailure);
                Assert.AreEqual(1d, detector.GetSnapshot().SuccessRatio);
            });
        }

        [Test]
        public void Handler_InnerHandlerThrowsAfterHead_IsSuccessSample()
        {
            AssertAsync.Run(async () =>
            {
                var detector = new NetworkQualityDetector();
                var handler = new AdaptiveHandler(new ThrowingHandler(), detector, requestBytes: 0, started: TimeSpan.Zero);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/decode"));
                var context = new RequestContext(request);

                try
                {
                    await handler.OnResponseStartAsync(500, new HttpHeaders(), null, context);
                    Assert.Fail("the inner handler's exception must propagate");
                }
                catch (InvalidOperationException)
                {
                }

                Assert.IsTrue(detector.TryGetLatestSample(out var sample));
                Assert.IsTrue(sample.WasSuccess, "the status line arrived; the handler's own failure is not network evidence");
            });
        }

        [TestCase(UHttpErrorType.InvalidRequest)]
        [TestCase(UHttpErrorType.CertificateError)]
        [TestCase(UHttpErrorType.Unknown)]
        [TestCase(UHttpErrorType.HttpError)]
        [TestCase(UHttpErrorType.Cancelled)]
        public void Handler_NonNetworkError_RecordsNoSample(UHttpErrorType errorType)
        {
            var detector = new NetworkQualityDetector();
            var handler = new AdaptiveHandler(new ThrowingHandler(), detector, requestBytes: 0, started: TimeSpan.Zero);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/bad"));
            var context = new RequestContext(request);

            handler.OnResponseError(new UHttpException(new UHttpError(errorType, "rejected")), context);

            var snapshot = detector.GetSnapshot();
            Assert.AreEqual(0, snapshot.SampleCount, "an error that is not a timeout or transport failure is not network evidence");
            Assert.AreEqual(1d, snapshot.SuccessRatio);
            Assert.IsFalse(detector.TryGetLatestSample(out _));
        }

        [TestCase(UHttpErrorType.Timeout)]
        [TestCase(UHttpErrorType.NetworkError)]
        public void Handler_NetworkError_RecordsFailedSample(UHttpErrorType errorType)
        {
            var detector = new NetworkQualityDetector();
            var handler = new AdaptiveHandler(new ThrowingHandler(), detector, requestBytes: 0, started: TimeSpan.Zero);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/net"));
            var context = new RequestContext(request);

            handler.OnResponseError(new UHttpException(new UHttpError(errorType, "network")), context);

            Assert.IsTrue(detector.TryGetLatestSample(out var sample));
            Assert.IsFalse(sample.WasSuccess);
            Assert.AreEqual(errorType == UHttpErrorType.Timeout, sample.WasTimeout);
            Assert.AreEqual(errorType == UHttpErrorType.NetworkError, sample.WasTransportFailure);
        }

        [Test]
        public void Detector_HealthyGoodWindow_OneTimeout_KeepsGood()
        {
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 20; i++)
                detector.AddSample(Ok(200));
            Assert.AreEqual(NetworkQuality.Good, detector.GetSnapshot().Quality);

            detector.AddSample(TimedOut());
            Assert.AreEqual(NetworkQuality.Good, detector.GetSnapshot().Quality, "one timeout must not demote at once");

            for (int i = 0; i < 10; i++)
            {
                detector.AddSample(Ok(200));
                Assert.AreEqual(NetworkQuality.Good, detector.GetSnapshot().Quality, $"after {i + 1} successes");
            }
        }

        [Test]
        public void Detector_HealthyExcellentWindow_OneFailure_KeepsExcellent()
        {
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 64; i++)
                detector.AddSample(Ok(50));
            Assert.AreEqual(NetworkQuality.Excellent, detector.GetSnapshot().Quality);

            detector.AddSample(TransportFailure());
            Assert.AreEqual(NetworkQuality.Excellent, detector.GetSnapshot().Quality);

            for (int i = 0; i < 10; i++)
            {
                detector.AddSample(Ok(50));
                Assert.AreEqual(NetworkQuality.Excellent, detector.GetSnapshot().Quality, $"after {i + 1} successes");
            }
        }

        [Test]
        public void Detector_LowSampleCount_OneTimeout_KeepsGood()
        {
            var detector = new NetworkQualityDetector();
            detector.AddSample(TimedOut());
            Assert.AreEqual(NetworkQuality.Good, detector.GetSnapshot().Quality, "a lone first timeout is not evidence");

            detector.AddSample(Ok(200));
            detector.AddSample(Ok(200));
            Assert.AreEqual(NetworkQuality.Good, detector.GetSnapshot().Quality);
        }

        [Test]
        public void Detector_RepeatedTimeouts_StillDemoteToPoor()
        {
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 10; i++)
                detector.AddSample(Ok(200));

            detector.AddSample(TimedOut());
            detector.AddSample(TimedOut());

            // 2 of 12 samples timed out (17% >= FairTimeoutRatio 8%): immediate demotion.
            Assert.AreEqual(NetworkQuality.Poor, detector.GetSnapshot().Quality);
        }

        [Test]
        public void Detector_Ratios_AreTrueProportionsOverTheWindow()
        {
            var detector = new NetworkQualityDetector(windowSize: 8);
            for (int i = 0; i < 6; i++)
                detector.AddSample(Ok(100));
            detector.AddSample(TimedOut());
            detector.AddSample(TransportFailure());

            var snapshot = detector.GetSnapshot();
            Assert.AreEqual(8, snapshot.SampleCount);
            Assert.That(snapshot.TimeoutRatio, Is.EqualTo(1d / 8).Within(1e-12));
            Assert.That(snapshot.SuccessRatio, Is.EqualTo(6d / 8).Within(1e-12));

            // The two failures leave an 8-sample window after 8 more successes.
            for (int i = 0; i < 8; i++)
                detector.AddSample(Ok(100));
            snapshot = detector.GetSnapshot();
            Assert.AreEqual(0d, snapshot.TimeoutRatio);
            Assert.AreEqual(1d, snapshot.SuccessRatio);
        }

        [Test]
        public void Detector_FailedSamples_DoNotFeedLatency()
        {
            var detector = new NetworkQualityDetector();
            detector.AddSample(Ok(100));
            detector.AddSample(TimedOut(30000));
            detector.AddSample(TransportFailure());

            Assert.AreEqual(100d, detector.GetSnapshot().EwmaLatencyMs);
        }

        // #977 -------------------------------------------------------------------------------

        [Test]
        public void Policy_MaxTimeout_DefaultsToRelative()
        {
            Assert.AreEqual(TimeSpan.Zero, new AdaptivePolicy().MaxTimeout);
        }

        [Test]
        public void DefaultTimeoutAboveMaxTimeout_IsNeverShortened(
            [Values(NetworkQuality.Good, NetworkQuality.Fair, NetworkQuality.Poor)] NetworkQuality quality)
        {
            var sent = SendWithDefaultTimeout(
                TimeSpan.FromSeconds(45),
                new AdaptivePolicy { Enable = true, MinTimeout = TimeSpan.FromSeconds(2), MaxTimeout = TimeSpan.FromSeconds(30) },
                quality);

            Assert.AreEqual(TimeSpan.FromSeconds(45), sent, "MaxTimeout caps a lengthened timeout but never shortens the default");
        }

        [Test]
        public void DefaultPolicy_PoorNetwork_LengthensTheMobileDefault()
        {
            var sent = SendWithDefaultTimeout(TimeSpan.FromSeconds(45), new AdaptivePolicy { Enable = true }, NetworkQuality.Poor);

            Assert.AreEqual(TimeSpan.FromSeconds(90), sent);
        }

        [Test]
        public void InfiniteDefaultTimeout_PassesThroughUnchanged(
            [Values(NetworkQuality.Excellent, NetworkQuality.Good, NetworkQuality.Poor)] NetworkQuality quality)
        {
            var sent = SendWithDefaultTimeout(
                Timeout.InfiniteTimeSpan,
                new AdaptivePolicy { Enable = true, MinTimeout = TimeSpan.FromSeconds(2), MaxTimeout = TimeSpan.FromSeconds(30) },
                quality);

            Assert.AreEqual(Timeout.InfiniteTimeSpan, sent);
        }

        [Test]
        public void AdaptTimeout_NonPositive_PassesThrough()
        {
            var min = TimeSpan.FromSeconds(2);
            var max = TimeSpan.FromSeconds(30);
            Assert.AreEqual(Timeout.InfiniteTimeSpan, AdaptiveInterceptor.AdaptTimeout(Timeout.InfiniteTimeSpan, 2.0, min, max));
            Assert.AreEqual(TimeSpan.Zero, AdaptiveInterceptor.AdaptTimeout(TimeSpan.Zero, 0.8, min, max));
            Assert.AreEqual(TimeSpan.FromSeconds(-5), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(-5), 1.5, min, max));
        }

        [Test]
        public void AdaptTimeout_BoundsAreRelativeToTheRequestTimeout()
        {
            var min = TimeSpan.FromSeconds(2);
            var max = TimeSpan.FromSeconds(30);

            // Excellent shortens, floored at MinTimeout, but never lengthens a timeout already below it.
            Assert.AreEqual(TimeSpan.FromSeconds(8), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(10), 0.8, min, max));
            Assert.AreEqual(TimeSpan.FromSeconds(2), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(2.2), 0.8, min, max));
            Assert.AreEqual(TimeSpan.FromSeconds(1.5), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(1.5), 0.8, min, max));
            Assert.AreEqual(TimeSpan.FromSeconds(1.5), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(1.5), 1.0, min, max));

            // Multipliers >= 1 never return less than the request timeout; MaxTimeout caps only the extension.
            Assert.AreEqual(TimeSpan.FromSeconds(20), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(10), 2.0, min, TimeSpan.FromSeconds(20)));
            Assert.AreEqual(TimeSpan.FromSeconds(60), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(60), 2.0, min, max));

            // No fixed cap: the multiplier alone bounds it, and a huge timeout cannot overflow.
            Assert.AreEqual(TimeSpan.FromSeconds(120), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromSeconds(60), 2.0, min, TimeSpan.Zero));
            Assert.AreEqual(TimeSpan.MaxValue, AdaptiveInterceptor.AdaptTimeout(TimeSpan.MaxValue, 2.0, min, TimeSpan.Zero));
            Assert.AreEqual(TimeSpan.MaxValue, AdaptiveInterceptor.AdaptTimeout(TimeSpan.MaxValue, 1.0, min, max));

            // Lengthening stops at the transport's CancelAfter limit (int.MaxValue ms).
            Assert.AreEqual(TimeSpan.FromMilliseconds(int.MaxValue), AdaptiveInterceptor.AdaptTimeout(TimeSpan.FromDays(20), 2.0, min, TimeSpan.Zero));
        }

        private static TimeSpan SendWithDefaultTimeout(TimeSpan defaultTimeout, AdaptivePolicy policy, NetworkQuality quality)
        {
            var detector = DetectorAt(quality);
            Assert.AreEqual(quality, detector.GetSnapshot().Quality, "detector setup");

            var transport = new MockTransport();
            var options = new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true,
                DefaultTimeout = defaultTimeout
            };
            options.UseAdaptiveNetworking(policy, detector);

            AssertAsync.Run(async () =>
            {
                using var client = new UHttpClient(options);
                using var response = await client.Get("https://example.test/adaptive").SendBufferedAsync();
            });

            return transport.LastRequest.Timeout;
        }

        private static NetworkQualityDetector DetectorAt(NetworkQuality quality)
        {
            var detector = new NetworkQualityDetector();
            switch (quality)
            {
                case NetworkQuality.Excellent:
                    for (int i = 0; i < 3; i++)
                        detector.AddSample(Ok(50));
                    break;
                case NetworkQuality.Good:
                    break;
                case NetworkQuality.Fair:
                    for (int i = 0; i < 3; i++)
                        detector.AddSample(Ok(500));
                    break;
                case NetworkQuality.Poor:
                    for (int i = 0; i < 2; i++)
                        detector.AddSample(TimedOut());
                    break;
            }

            return detector;
        }

        private sealed class ThrowingHandler : IHttpHandler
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
                throw new InvalidOperationException("decoder failed");
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
