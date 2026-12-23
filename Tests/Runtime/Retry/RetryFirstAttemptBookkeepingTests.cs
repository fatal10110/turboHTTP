using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Retry;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// The first attempt makes no retry bookkeeping beyond the detector handler (#517): no terminal observer, no
    /// attempt state and no <c>RetryAttempt</c> event. Every later attempt reports its number as before.
    /// </summary>
    [TestFixture]
    public sealed class RetryFirstAttemptBookkeepingTests
    {
        private const string AttemptKey = "RetryAttempt";
        private static readonly Uri Resource = new Uri("https://test.com/retry-bookkeeping");

        [Test]
        public void FirstAttemptSuccess_RecordsNoAttemptStateOrEvent()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, Resource);
                var context = new RequestContext(request);
                var dispatch = Retrying(3).Wrap(
                    (_, handler, ctx, _) => handler.OnResponseStartAsync(200, new HttpHeaders(), null, ctx).AsTask());

                await dispatch(request, new RecordingHandler(), context, CancellationToken.None);

                Assert.IsNull(context.GetState<object>(AttemptKey));
                Assert.IsEmpty(context.Timeline);
            });
        }

        [Test]
        public void Retries_ReportTheirAttemptNumber_InStateAndEvent()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, Resource);
                var context = new RequestContext(request);
                var states = new List<int>();
                var consumer = new RecordingHandler();
                var dispatch = Retrying(2).Wrap((req, handler, ctx, _) =>
                {
                    states.Add(ctx.GetState<int>(AttemptKey));
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(states.Count < 3 ? 503 : 200, new HttpHeaders(), null, ctx).AsTask();
                });

                await dispatch(request, consumer, context, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { 0, 2, 3 }, states);
                CollectionAssert.AreEqual(
                    new object[] { 2, 3 },
                    context.Timeline.Where(e => e.Name == AttemptKey).Select(e => e.Data["attempt"]).ToArray());
                CollectionAssert.AreEqual(
                    new object[] { 1, 2 },
                    context.Timeline.Where(e => e.Name == "RetryScheduled").Select(e => e.Data["attempt"]).ToArray());
                Assert.AreEqual(3, context.Timeline.Single(e => e.Name == "RetrySucceeded").Data["attempts"]);
                Assert.AreEqual(1, consumer.RequestStarts);
                CollectionAssert.AreEqual(new[] { 200 }, consumer.StatusCodes);
            });
        }

        // A redirect hop dispatches through the retry interceptor again with the same context.
        [Test]
        public void FirstAttemptAfterARetriedDispatch_DoesNotReportTheEarlierAttempt()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, Resource);
                var context = new RequestContext(request);
                var states = new List<int>();
                var dispatch = Retrying(3).Wrap((_, handler, ctx, _) =>
                {
                    states.Add(ctx.GetState<int>(AttemptKey));
                    return handler.OnResponseStartAsync(states.Count == 1 ? 503 : 200, new HttpHeaders(), null, ctx).AsTask();
                });

                await dispatch(request, new RecordingHandler(), context, CancellationToken.None);
                await dispatch(request, new RecordingHandler(), context, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { 0, 2, 1 }, states);
            });
        }

#if NETCOREAPP
        [Test]
        public void FirstAttemptSuccess_AllocatesOnlyTheDetectorHandler()
        {
            var request = new UHttpRequest(HttpMethod.GET, Resource);
            var headers = new HttpHeaders();
            DispatchFunc transport =
                (_, handler, ctx, _) => handler.OnResponseStartAsync(200, headers, null, ctx).AsTask();
            var retrying = Retrying(3).Wrap(transport);

            var direct = MeasureDispatch(transport, request);
            var retried = MeasureDispatch(retrying, request);
            var detector = ObjectBytes(typeof(RetryDetectorHandler));
            var stateMachines = StateMachineBytes(retrying.Method) + StateMachineBytes(
                typeof(RetryDetectorHandler).GetMethod(nameof(RetryDetectorHandler.OnResponseStartAsync)));

            TestContext.Out.WriteLine(
                "retry_first_attempt managed_bytes=" + (retried - direct) + " detector_bytes=" + detector +
                " debug_state_machine_bytes=" + stateMachines);
            Assert.AreEqual(detector + stateMachines, retried - direct);
        }

        // A new context per run, as in a real send: a reused one would grow its timeline from run to run.
        private static long MeasureDispatch(DispatchFunc dispatch, UHttpRequest request)
        {
            var consumer = new DiscardingHandler();
            return ThreadAllocations.PerRun(() =>
            {
                var sent = dispatch(request, consumer, new RequestContext(request), CancellationToken.None);
                if (!sent.IsCompletedSuccessfully)
                    throw new AssertionException("The dispatch did not complete synchronously: " + sent.Exception);
            });
        }

        // An unoptimized build compiles an async state machine as a class, a release build as a struct.
        private static long StateMachineBytes(MethodInfo method)
        {
            var type = method.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
            return type.IsValueType ? 0 : ObjectBytes(type);
        }

        // One instance without running its constructor, so nothing a constructor allocates is counted.
        private static long ObjectBytes(Type type)
        {
            return ThreadAllocations.PerRun(() => GC.KeepAlive(RuntimeHelpers.GetUninitializedObject(type)));
        }
#endif

        private static RetryInterceptor Retrying(int maxRetries)
        {
            return new RetryInterceptor(new RetryPolicy
            {
                MaxRetries = maxRetries,
                InitialDelay = TimeSpan.Zero,
                UseJitter = false
            });
        }

        private class DiscardingHandler : IHttpHandler
        {
            public virtual void OnRequestStart(UHttpRequest request, RequestContext context)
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

        private sealed class RecordingHandler : DiscardingHandler
        {
            internal int RequestStarts { get; private set; }

            internal List<int> StatusCodes { get; } = new List<int>();

            public override void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                RequestStarts++;
            }

            public override ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                StatusCodes.Add(statusCode);
                return default;
            }
        }
    }
}
