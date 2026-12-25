using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Retry;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// #1723: the handler callback of the last attempt can resume the caller on another thread, so
    /// <c>RetryExhausted</c> must already be in the timeline when that callback runs. The handler here takes
    /// the snapshot inside the callback, where the order does not depend on scheduling.
    /// </summary>
    [TestFixture]
    public sealed class RetryTerminalEventOrderTests
    {
        private static readonly UHttpException Reset =
            new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "Connection reset"));

        private static readonly UHttpException Invalid =
            new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, "Not retryable"));

        [Test]
        public void TerminalError_RetryExhaustedIsRecordedBeforeDelivery()
        {
            var run = Dispatch((_, handler, context) => handler.OnResponseError(Reset, context));

            CollectionAssert.AreEqual(new[] { "RetryExhausted" }, run.SeenAtError);
            AssertRecordedOnce(run.Context, "RetryExhausted");
        }

        [Test]
        public void TerminalRetryableStatus_RetryExhaustedIsRecordedBeforeDelivery()
        {
            var run = Dispatch((_, handler, context) => Start(handler, 503, context));

            CollectionAssert.AreEqual(new[] { "RetryExhausted" }, run.SeenAtStart);
            AssertRecordedOnce(run.Context, "RetryExhausted");
        }

        [Test]
        public void TerminalRetryableStatus_ThenBodyError_RecordsRetryExhaustedOnce()
        {
            var run = Dispatch((attempt, handler, context) =>
            {
                Start(handler, 503, context);
                if (attempt == 2)
                    handler.OnResponseError(Reset, context);
            });

            CollectionAssert.AreEqual(new[] { "RetryExhausted" }, run.SeenAtError);
            AssertRecordedOnce(run.Context, "RetryExhausted");
        }

        [Test]
        public void TerminalSuccess_RecordsRetrySucceededOnlyAfterTheWholeDispatch()
        {
            var run = Dispatch((attempt, handler, context) => Start(handler, attempt == 1 ? 503 : 200, context));

            // The body can still fail after the response start, so success is not claimed there.
            Assert.IsEmpty(run.SeenAtStart);
            AssertRecordedOnce(run.Context, "RetrySucceeded");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TerminalSuccessStatus_ThenBodyError_NeverRecordsRetrySucceeded(bool retryable)
        {
            var run = Dispatch((attempt, handler, context) =>
            {
                Start(handler, attempt == 1 ? 503 : 200, context);
                if (attempt == 2)
                    handler.OnResponseError(retryable ? Reset : Invalid, context);
            });

            var expected = retryable ? new[] { "RetryExhausted" } : Array.Empty<string>();
            CollectionAssert.AreEqual(expected, run.SeenAtError);
            CollectionAssert.AreEqual(expected, TerminalEvents(run.Context));
        }

        private static SnapshotHandler Dispatch(Action<int, IHttpHandler, RequestContext> transport)
        {
            var retry = new RetryInterceptor(new RetryPolicy
            {
                MaxRetries = 1,
                InitialDelay = TimeSpan.Zero,
                UseJitter = false
            });
            var attempts = 0;
            var dispatch = retry.Wrap((_, handler, context, _) =>
            {
                transport(++attempts, handler, context);
                return Task.CompletedTask;
            });

            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/retry-order"));
            var consumer = new SnapshotHandler(new RequestContext(request));
            AssertAsync.Run(() => dispatch(request, consumer, consumer.Context, CancellationToken.None));

            Assert.AreEqual(2, attempts);
            return consumer;
        }

        private static void Start(IHttpHandler handler, int statusCode, RequestContext context)
        {
            var started = handler.OnResponseStartAsync(statusCode, new HttpHeaders(), null, context);
            Assert.IsTrue(started.IsCompletedSuccessfully);
        }

        private static void AssertRecordedOnce(RequestContext context, string name)
        {
            CollectionAssert.AreEqual(new[] { name }, TerminalEvents(context));
            var data = context.Timeline.Single(e => e.Name == name).Data;
            Assert.AreEqual(1, data.Count);
            Assert.AreEqual(2, data["attempts"]);
        }

        private static string[] TerminalEvents(RequestContext context) =>
            context.Timeline
                .Select(e => e.Name)
                .Where(name => name == "RetryExhausted" || name == "RetrySucceeded")
                .ToArray();

        private sealed class SnapshotHandler : IHttpHandler
        {
            internal SnapshotHandler(RequestContext context)
            {
                Context = context;
            }

            internal RequestContext Context { get; }

            internal IReadOnlyList<string> SeenAtStart { get; private set; }

            internal IReadOnlyList<string> SeenAtError { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                SeenAtStart = TerminalEvents(Context);
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                SeenAtError = TerminalEvents(Context);
            }
        }
    }
}
