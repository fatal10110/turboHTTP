using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// The metrics handler creates its body callbacks only for a body it has to observe (#1052); what it counts
    /// does not depend on how the body arrives.
    /// </summary>
    [TestFixture]
    public sealed class MetricsHandlerAllocationTests
    {
        private static readonly Uri Resource = new Uri("https://test.com/metrics");

        [TestCase(200, true)]
        [TestCase(200, false)]
        [TestCase(503, true)]
        [TestCase(503, false)]
        public void BufferedAndStreamedResponses_RecordTheSameMetrics(int statusCode, bool buffered)
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = new MetricsInterceptor();
                var body = Body(buffered);
                var dispatch = interceptor.Wrap(
                    (_, handler, ctx, _) => handler.OnResponseStartAsync(statusCode, new HttpHeaders(), body, ctx).AsTask());
                using var request = new UHttpRequest(HttpMethod.POST, Resource).WithBody(new byte[5]);

                await dispatch(request, new ConsumingHandler(), new RequestContext(request), CancellationToken.None);

                var metrics = interceptor.Metrics;
                Assert.AreEqual(1, metrics.TotalRequests);
                Assert.AreEqual(statusCode == 200 ? 1 : 0, metrics.SuccessfulRequests);
                Assert.AreEqual(statusCode == 200 ? 0 : 1, metrics.FailedRequests);
                Assert.AreEqual(8, metrics.TotalBytesReceived);
                Assert.AreEqual(5, metrics.TotalBytesSent);
                Assert.AreEqual(1, metrics.RequestsByStatusCode[statusCode]);
                Assert.AreEqual(1, metrics.RequestsByHost["test.com"]);
            });
        }

#if NETCOREAPP
        [Test]
        public void BufferedResponse_AllocatesOnlyTheHandler()
        {
            var request = new UHttpRequest(HttpMethod.GET, Resource);
            var context = new RequestContext(request);
            var headers = new HttpHeaders();
            var body = Body(buffered: true);
            DispatchFunc transport = (_, handler, ctx, _) => handler.OnResponseStartAsync(200, headers, body, ctx).AsTask();

            var direct = MeasureDispatch(transport, request, context);
            var observed = MeasureDispatch(new MetricsInterceptor().Wrap(transport), request, context);
            var handlerObject = ObjectBytes(typeof(MetricsHandler));

            // An unoptimized build compiles the async state machine as a class, a release build as a struct.
            var stateMachine = typeof(MetricsHandler)
                .GetMethod(nameof(MetricsHandler.OnResponseStartAsync))
                .GetCustomAttribute<AsyncStateMachineAttribute>()
                .StateMachineType;
            var stateMachineObject = stateMachine.IsValueType ? 0 : ObjectBytes(stateMachine);

            TestContext.Out.WriteLine(
                "metrics_buffered_response managed_bytes=" + (observed - direct) + " handler_bytes=" + handlerObject +
                " debug_state_machine_bytes=" + stateMachineObject);
            Assert.AreEqual(handlerObject + stateMachineObject, observed - direct);
        }

        [Test]
        public void FailedRequest_AllocatesOnlyTheHandler()
        {
            var request = new UHttpRequest(HttpMethod.GET, Resource);
            var context = new RequestContext(request);
            var error = new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "boom"));
            DispatchFunc transport = (_, handler, ctx, _) =>
            {
                handler.OnResponseError(error, ctx);
                return Task.CompletedTask;
            };

            var direct = MeasureDispatch(transport, request, context);
            var observed = MeasureDispatch(new MetricsInterceptor().Wrap(transport), request, context);
            var handlerObject = ObjectBytes(typeof(MetricsHandler));

            TestContext.Out.WriteLine(
                "metrics_failed_request managed_bytes=" + (observed - direct) + " handler_bytes=" + handlerObject);
            Assert.AreEqual(handlerObject, observed - direct);
        }

        // One instance without running its constructor, so nothing a constructor allocates is counted.
        private static long ObjectBytes(Type type)
        {
            return ThreadAllocations.PerRun(() => GC.KeepAlive(RuntimeHelpers.GetUninitializedObject(type)));
        }

        private static long MeasureDispatch(DispatchFunc dispatch, UHttpRequest request, RequestContext context)
        {
            var consumer = new DiscardingHandler();
            return ThreadAllocations.PerRun(() =>
            {
                var response = dispatch(request, consumer, context, CancellationToken.None);
                if (!response.IsCompletedSuccessfully)
                    throw new AssertionException("The dispatch did not complete synchronously: " + response.Exception);
            });
        }
#endif

        private static MockResponseBodySource Body(bool buffered)
        {
            return new MockResponseBodySource(
                new[] { (ReadOnlyMemory<byte>)new byte[4], new byte[4] },
                8,
                HttpHeaders.Empty,
                exposeBufferedData: buffered);
        }

        private class DiscardingHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public virtual ValueTask OnResponseStartAsync(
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

        private sealed class ConsumingHandler : DiscardingHandler
        {
            public override async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                await body.DrainAsync(CancellationToken.None);
                await body.DisposeAsync();
            }
        }
    }
}
