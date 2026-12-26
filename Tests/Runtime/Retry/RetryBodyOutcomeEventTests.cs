using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Retry;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// #1921: <c>RetrySucceeded</c> and <c>RetryAfterExceedsMaxDelay</c> are recorded when the dispatch ends, which
    /// can be after a streamed response was returned, and a buffered response whose body fails records no
    /// <c>RetrySucceeded</c>. Each case runs with the successful attempt as the last allowed one (1 retry) and as
    /// an earlier one (2 retries): different handlers observe the two.
    /// </summary>
    [TestFixture]
    public sealed class RetryBodyOutcomeEventTests
    {
        private const int BodyLength = 3;

        private static readonly string[] None = Array.Empty<string>();
        private static readonly string[] Succeeded = { "RetrySucceeded" };
        private static readonly string[] Capped = { "RetryAfterExceedsMaxDelay" };

        public enum BodyFault
        {
            Detach,
            BufferedData,
            FirstRead,
            SecondRead,
            Trailers,
            Dispose
        }

        [Test]
        public void BufferedBodyFailure_RecordsNoRetrySucceeded(
            [Values] BodyFault fault,
            [Values(1, 2)] int maxRetries)
        {
            var body = new ScriptedBody(fault);

            var run = SendBuffered(maxRetries, body, maxBodyBytes: 0);

            Assert.AreSame(ScriptedBody.Failure, run.Error);
            CollectionAssert.AreEqual(None, OutcomeEvents(run.Context));
        }

        [TestCase(1)]
        [TestCase(2)]
        public void BufferedBodyOverTheSizeLimit_RecordsNoRetrySucceeded(int maxRetries)
        {
            var run = SendBuffered(maxRetries, new ScriptedBody(), maxBodyBytes: BodyLength - 1);

            Assert.IsInstanceOf<UHttpException>(run.Error);
            Assert.AreEqual(UHttpErrorType.LimitExceeded, ((UHttpException)run.Error).HttpError.Type);
            CollectionAssert.AreEqual(None, OutcomeEvents(run.Context));
        }

        [TestCase(1)]
        [TestCase(2)]
        public void BufferedBodyRead_RecordsRetrySucceededBeforeTheResponseIsReturned(int maxRetries)
        {
            var body = new ScriptedBody();

            var run = SendBuffered(maxRetries, body, maxBodyBytes: 0);

            Assert.IsNull(run.Error);
            Assert.AreEqual(BodyLength, run.ReceivedBytes);
            Assert.AreEqual(1, body.Disposals);
            CollectionAssert.AreEqual(Succeeded, run.EventsAtCompletion);
        }

        // How an outer handler (decompression of a corrupt body) drops a body whose bytes arrived intact.
        [TestCase(1)]
        [TestCase(2)]
        public void BodyAbortedInsideResponseStart_RecordsNoRetrySucceeded(int maxRetries)
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var consumer = new SnapshotHandler(new RequestContext(request), abortBody: true);
                var attempts = 0;
                var dispatch = Retrying(maxRetries).Wrap((_, handler, context, _) => handler
                    .OnResponseStartAsync(++attempts == 1 ? 503 : 200, new HttpHeaders(), new ScriptedBody(), context)
                    .AsTask());

                await dispatch(request, consumer, consumer.Context, CancellationToken.None);

                Assert.AreEqual(2, attempts);
                CollectionAssert.AreEqual(None, OutcomeEvents(consumer.Context));
            });
        }

        [TestCase(1, 200)]
        [TestCase(2, 200)]
        [TestCase(1, 503)]
        [TestCase(2, 503)]
        public void ResponseStart_ComesBeforeTheEventsOfTheDispatchEnd(int maxRetries, int status)
        {
            AssertAsync.Run(async () =>
            {
                // A 503 is delivered on the first attempt: its Retry-After is above MaxDelay.
                var capped = status == 503;
                using var request = NewRequest();
                var consumer = new SnapshotHandler(new RequestContext(request));
                var attempts = 0;
                var dispatch = Retrying(maxRetries).Wrap((_, handler, context, _) =>
                {
                    attempts++;
                    return capped
                        ? handler.OnResponseStartAsync(503, AboveCap(), new ScriptedBody(), context).AsTask()
                        : handler.OnResponseStartAsync(attempts == 1 ? 503 : 200, new HttpHeaders(), new ScriptedBody(), context).AsTask();
                });

                await dispatch(request, consumer, consumer.Context, CancellationToken.None);

                Assert.AreEqual(capped ? 1 : 2, attempts);
                CollectionAssert.AreEqual(None, consumer.SeenAtStart);
                CollectionAssert.AreEqual(capped ? Capped : Succeeded, OutcomeEvents(consumer.Context));
            });
        }

        [TestCase(1, 200)]
        [TestCase(2, 200)]
        [TestCase(2, 503)]
        public void StreamedResponse_IsReturnedBeforeTheDispatchEndRecordsItsEvent(int maxRetries, int status)
        {
            AssertAsync.Run(async () =>
            {
                var capped = status == 503;
                using var request = NewRequest();
                var context = new RequestContext(request);
                var uploadEnd = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var attempts = 0;
                var retrying = Retrying(maxRetries).Wrap(async (_, handler, ctx, _) =>
                {
                    if (++attempts == 1 && !capped)
                    {
                        await handler.OnResponseStartAsync(503, new HttpHeaders(), new ScriptedBody(), ctx);
                        return;
                    }

                    await handler.OnResponseStartAsync(status, capped ? AboveCap() : new HttpHeaders(), new ScriptedBody(), ctx);
                    // Like HTTP/2, where the dispatch lasts until the request body is sent.
                    await uploadEnd.Task;
                });
                Task dispatched = null;
                DispatchFunc dispatch = (req, handler, ctx, ct) => dispatched = retrying(req, handler, ctx, ct);

                await using var response = await StreamingDispatchBridge.CollectResponseAsync(
                    dispatch, request, context, CancellationToken.None);
                try
                {
                    CollectionAssert.AreEqual(None, OutcomeEvents(context));

                    var buffer = new byte[BodyLength + 1];
                    Assert.AreEqual(BodyLength, await response.Body.ReadAsync(buffer, 0, buffer.Length));
                    Assert.AreEqual(0, await response.Body.ReadAsync(buffer, 0, buffer.Length));
                }
                finally
                {
                    uploadEnd.TrySetResult(true);
                }

                await dispatched;
                CollectionAssert.AreEqual(capped ? Capped : Succeeded, OutcomeEvents(context));
            });
        }

        private static BufferedRun SendBuffered(int maxRetries, ScriptedBody secondBody, long maxBodyBytes)
        {
            var run = new BufferedRun();
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                run.Context = new RequestContext(request);
                var attempts = 0;
                var dispatch = Retrying(maxRetries).Wrap((_, handler, context, _) =>
                    ++attempts == 1
                        ? handler.OnResponseStartAsync(503, new HttpHeaders(), new ScriptedBody(), context).AsTask()
                        : handler.OnResponseStartAsync(200, new HttpHeaders(), secondBody, context).AsTask());

                Task dispatched = null;
                var pending = BufferedDispatchBridge.CollectResponseAsync(
                    (req, handler, ctx, ct) => dispatched = dispatch(req, handler, ctx, ct),
                    request,
                    run.Context,
                    CancellationToken.None,
                    maxBodyBytes);
                try
                {
                    using var response = await pending;
                    run.EventsAtCompletion = OutcomeEvents(run.Context);
                    run.ReceivedBytes = response.Body.Length;
                }
                catch (UHttpException ex)
                {
                    run.Error = ex;
                }

                // A failed body fails the response at once, before the dispatch ends.
                await dispatched;
                Assert.AreEqual(2, attempts);
            });
            return run;
        }

        private static RetryInterceptor Retrying(int maxRetries)
        {
            return new RetryInterceptor(new RetryPolicy
            {
                MaxRetries = maxRetries,
                InitialDelay = TimeSpan.Zero,
                MaxDelay = TimeSpan.FromSeconds(1),
                UseJitter = false
            });
        }

        private static UHttpRequest NewRequest() =>
            new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/retry-body-outcome"));

        private static HttpHeaders AboveCap()
        {
            var headers = new HttpHeaders();
            headers.Set("Retry-After", "86400");
            return headers;
        }

        private static string[] OutcomeEvents(RequestContext context) =>
            context.Timeline
                .Select(e => e.Name)
                .Where(name => name == "RetrySucceeded" || name == "RetryExhausted" || name == "RetryAfterExceedsMaxDelay")
                .ToArray();

        private sealed class BufferedRun
        {
            internal RequestContext Context { get; set; }

            internal Exception Error { get; set; }

            internal long ReceivedBytes { get; set; }

            internal string[] EventsAtCompletion { get; set; }
        }

        private sealed class SnapshotHandler : IHttpHandler
        {
            private readonly bool _abortBody;

            internal SnapshotHandler(RequestContext context, bool abortBody = false)
            {
                Context = context;
                _abortBody = abortBody;
            }

            internal RequestContext Context { get; }

            internal string[] SeenAtStart { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                SeenAtStart = OutcomeEvents(Context);
                if (_abortBody)
                    body.Abort();
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }

        /// <summary>One chunk, then the end; the chosen step throws <see cref="Failure"/> instead.</summary>
        private sealed class ScriptedBody : IResponseBodySource
        {
            internal static readonly UHttpException Failure =
                new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "Connection reset"));

            private readonly BodyFault? _fault;
            private int _reads;

            internal ScriptedBody(BodyFault? fault = null)
            {
                _fault = fault;
            }

            internal int Disposals { get; private set; }

            public long? Length => null;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                ThrowOn(BodyFault.BufferedData);
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                ThrowOn(BodyFault.Detach);
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                _reads++;
                ThrowOn(_reads == 1 ? BodyFault.FirstRead : BodyFault.SecondRead);
                return new ValueTask<int>(_reads == 1 ? BodyLength : 0);
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                ThrowOn(BodyFault.Trailers);
                return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
            }

            public ValueTask DisposeAsync()
            {
                Disposals++;
                ThrowOn(BodyFault.Dispose);
                return default;
            }

            private void ThrowOn(BodyFault step)
            {
                if (_fault == step)
                    throw Failure;
            }
        }
    }
}
