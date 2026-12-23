using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// A logging interceptor without a sink does no logging work (#1050): it takes the
    /// <see cref="LoggingInterceptor.LogLevel.None"/> path at every level.
    /// </summary>
    [TestFixture]
    public sealed class LoggingNullSinkTests
    {
        private static readonly Uri Resource = new Uri("https://user:pass@test.com/api?token=secret");

        [TestCase(LoggingInterceptor.LogLevel.None)]
        [TestCase(LoggingInterceptor.LogLevel.Minimal)]
        [TestCase(LoggingInterceptor.LogLevel.Standard)]
        [TestCase(LoggingInterceptor.LogLevel.Detailed)]
        public void NullSink_PassesTheCallersHandlerThrough(LoggingInterceptor.LogLevel level)
        {
            var interceptor = new LoggingInterceptor(null, level, logHeaders: true, logBody: true);

            Assert.AreSame(DiscardingHandler.Instance, HandlerSeenByNext(interceptor));
        }

        [Test]
        public void DefaultConstructor_PassesTheCallersHandlerThrough()
        {
            Assert.AreSame(DiscardingHandler.Instance, HandlerSeenByNext(new LoggingInterceptor()));
        }

        [Test]
        public void Sink_StillObservesTheResponse()
        {
            var logs = new List<string>();

            Assert.AreNotSame(DiscardingHandler.Instance, HandlerSeenByNext(new LoggingInterceptor(logs.Add)));
            Assert.AreEqual(1, logs.Count);
            Assert.That(logs[0], Does.Not.Contain("secret").And.Not.Contain("pass@"));
        }

        [Test]
        public void NullSink_LeavesTheResponseUnchanged()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(System.Net.HttpStatusCode.NotFound);
                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { new LoggingInterceptor() }, transport);
                var request = new UHttpRequest(HttpMethod.GET, Resource);

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(System.Net.HttpStatusCode.NotFound, response.StatusCode);
            });
        }

#if NETCOREAPP
        [TestCase(LoggingInterceptor.LogLevel.Standard)]
        [TestCase(LoggingInterceptor.LogLevel.Detailed)]
        public void NullSink_AllocatesNothingPerRequest(LoggingInterceptor.LogLevel level)
        {
            var direct = MeasureDispatch(static next => next);
            var none = MeasureDispatch(
                new LoggingInterceptor(static _ => { }, LoggingInterceptor.LogLevel.None).Wrap);
            var nullSink = MeasureDispatch(new LoggingInterceptor(null, level).Wrap);
            var sink = MeasureDispatch(new LoggingInterceptor(static _ => { }, level).Wrap);

            TestContext.Out.WriteLine(
                "logging_dispatch level=" + level + " direct_bytes=" + direct + " level_none_bytes=" + none +
                " null_sink_bytes=" + nullSink + " discarding_sink_bytes=" + sink);
            Assert.AreEqual(direct, nullSink);
            Assert.AreEqual(direct, none);
            Assert.Greater(sink, direct, "The measurement did not see the logging work of a real sink.");
        }

        private static long MeasureDispatch(Func<DispatchFunc, DispatchFunc> wrap)
        {
            var request = new UHttpRequest(HttpMethod.GET, Resource);
            var context = new RequestContext(request);
            var headers = new HttpHeaders();
            var body = new MockResponseBodySource(new byte[4], 4, HttpHeaders.Empty);
            var dispatch = wrap((_, handler, ctx, _) => handler.OnResponseStartAsync(200, headers, body, ctx).AsTask());

            return ThreadAllocations.PerRun(() =>
            {
                var response = dispatch(request, DiscardingHandler.Instance, context, CancellationToken.None);
                if (!response.IsCompletedSuccessfully)
                    throw new AssertionException("The dispatch did not complete synchronously: " + response.Exception);
            });
        }
#endif

        private static IHttpHandler HandlerSeenByNext(LoggingInterceptor interceptor)
        {
            IHttpHandler seen = null;
            var dispatch = interceptor.Wrap((_, handler, _, _) =>
            {
                seen = handler;
                return Task.CompletedTask;
            });
            var request = new UHttpRequest(HttpMethod.GET, Resource);

            var completed = dispatch(request, DiscardingHandler.Instance, new RequestContext(request), CancellationToken.None);

            Assert.AreEqual(TaskStatus.RanToCompletion, completed.Status);
            return seen;
        }

        private sealed class DiscardingHandler : IHttpHandler
        {
            internal static readonly DiscardingHandler Instance = new DiscardingHandler();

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
                throw error;
            }
        }
    }
}
