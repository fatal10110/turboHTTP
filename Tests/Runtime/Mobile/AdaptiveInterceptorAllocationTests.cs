#if NETCOREAPP
using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// Adapting the timeout costs a request no allocation (#979): a request with an adapted timeout allocates as much
    /// as one whose explicit timeout is left alone, which needs only the response handler and, in the unoptimized
    /// assemblies this harness runs, the async method's state machine object.
    /// </summary>
    [TestFixture]
    public sealed class AdaptiveInterceptorAllocationTests
    {
        // What the same dispatch allocated while the interceptor copied the request and boxed the state values.
        private const long BytesWithRequestCopy = 848;

        [Test]
        public void AdaptedTimeout_AllocatesNothingMoreThanAnUntouchedOne()
        {
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 16; i++)
                detector.AddSample(new NetworkQualitySample(2000, 2000, true, true, 0, false));
            Assert.AreEqual(NetworkQuality.Poor, detector.GetSnapshot().Quality, "detector setup");

            var disabled = MeasureDispatch(detector, enable: false, explicitTimeout: false);
            var untouched = MeasureDispatch(detector, enable: true, explicitTimeout: true) - disabled;
            var adapted = MeasureDispatch(detector, enable: true, explicitTimeout: false) - disabled;
            var handler = ThreadAllocations.PerRun(
                () => new AdaptiveHandler(NoOpHttpHandler.Instance, detector, requestBytes: 0, started: TimeSpan.Zero));

            TestContext.Out.WriteLine(
                "adaptive_dispatch adapted_bytes=" + adapted + " explicit_timeout_bytes=" + untouched +
                " handler_bytes=" + handler);
            Assert.AreEqual(untouched, adapted);
            Assert.Less(adapted, BytesWithRequestCopy / 2);
        }

        private static long MeasureDispatch(NetworkQualityDetector detector, bool enable, bool explicitTimeout)
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/adaptive"))
                .WithHeader("Accept", "application/json")
                .WithHeader("Accept-Language", "en")
                .WithHeader("X-Client", "allocations");
            if (explicitTimeout)
                request.WithTimeout(TimeSpan.FromSeconds(30));
            var dispatch = new AdaptiveInterceptor(new AdaptivePolicy { Enable = enable }, detector)
                .Wrap((sent, handler, context, ct) => Task.CompletedTask);

            return ThreadAllocations.PerRun(() =>
            {
                var context = new RequestContext(request);
                var send = dispatch(request, NoOpHttpHandler.Instance, context, CancellationToken.None);
                if (!send.IsCompletedSuccessfully)
                    throw new InvalidOperationException("The dispatch must complete synchronously.");
                context.Clear();
            });
        }
    }
}
#endif
