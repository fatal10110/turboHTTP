using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1465 (the HTTP/2 half of #668): over HTTP/2 through RawSocketTransport, OnResponseError runs at most
    /// once per request and RequestFailed is recorded once, including when the handler's own OnResponseError
    /// throws a UHttpException; an OnResponseStartAsync fault is reported exactly once and the shared
    /// connection stays usable.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        [Test]
        public void ErrorCallbackThrowingUHttpException_AfterStreamReset_IsCalledOnce_AndItsExceptionSurfaces()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = CreateHandlerErrorHarness(cts.Token, out var spareUsed);

                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}:{Port}/rst"));
                var context = new RequestContext(request);
                var handler = new CountingErrorHandler(failResponseStart: false, rethrowError: true);
                var thrown = await DispatchCapturingAsync(harness, request, handler, context, cts.Token);

                Assert.AreEqual(1, handler.ErrorCallbacks, "OnResponseError runs at most once per request");
                Assert.IsNotNull(handler.FirstError);
                StringAssert.Contains("RST_STREAM", handler.FirstError.HttpError.Message);
                Assert.AreSame(handler.FirstError, thrown, "the handler's own exception surfaces unchanged");
                Assert.AreEqual(1, RequestFailedCount(context));
                await AssertConnectionStaysAsync(harness, spareUsed, cts.Token);
            });
        }

        [Test]
        public void ResponseStartFault_IsReportedOnce_AndConnectionStays()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = CreateHandlerErrorHarness(cts.Token, out var spareUsed);

                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}:{Port}/fault"));
                var context = new RequestContext(request);
                var handler = new CountingErrorHandler(failResponseStart: true, rethrowError: false);
                var thrown = await DispatchCapturingAsync(harness, request, handler, context, cts.Token);

                Assert.IsNull(thrown, "the fault is reported through OnResponseError, not thrown");
                Assert.AreEqual(1, handler.ResponseStarts, "OnResponseStart must never run twice");
                Assert.AreEqual(1, handler.ErrorCallbacks, "the start fault is reported exactly once");
                StringAssert.Contains(CountingErrorHandler.StartFailure, handler.FirstError.ToString());
                Assert.AreEqual(1, RequestFailedCount(context));
                await AssertConnectionStaysAsync(harness, spareUsed, cts.Token);
            });
        }

        [TestCase(false, TestName = "ResponseStartFault_ErrorCallbackRethrows_IsCalledOnce_AndItsExceptionSurfaces")]
        [TestCase(true, TestName = "ResponseStartFault_SafetyWrappedErrorCallbackRethrows_IsCalledOnce_AndItsExceptionSurfaces")]
        public void ResponseStartFault_ErrorCallbackRethrows_IsCalledOnce(bool safetyWrapped)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = CreateHandlerErrorHarness(cts.Token, out var spareUsed);

                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}:{Port}/fault"));
                var context = new RequestContext(request);
                var handler = new CountingErrorHandler(failResponseStart: true, rethrowError: true);
                // The core dispatch bridges hand the transport a safety-wrapped handler: the wrapper reports
                // the start fault itself, and its HandlerCallbackException must not be reported again.
                var dispatched = safetyWrapped ? HandlerCallbackSafetyWrapper.Wrap(handler, context) : handler;
                var thrown = await DispatchCapturingAsync(harness, request, dispatched, context, cts.Token);

                Assert.AreEqual(1, handler.ResponseStarts, "OnResponseStart must never run twice");
                Assert.AreEqual(1, handler.ErrorCallbacks, "OnResponseError runs at most once per request");
                Assert.IsNotNull(handler.FirstError);
                StringAssert.Contains(CountingErrorHandler.StartFailure, handler.FirstError.ToString());
                Assert.AreSame(handler.FirstError, thrown, "the handler's own exception surfaces unchanged");
                Assert.AreEqual(1, RequestFailedCount(context));
                await AssertConnectionStaysAsync(harness, spareUsed, cts.Token);
            });
        }

        /// <summary>
        /// One warmed connection that resets "/rst" with INTERNAL_ERROR and answers everything else 200, plus a
        /// spare that a wrong replay would use.
        /// </summary>
        private static Harness CreateHandlerErrorHarness(CancellationToken ct, out StrongBox<bool> spareUsed)
        {
            var harness = new Harness();
            var spare = new StrongBox<bool>();
            spareUsed = spare;
            harness.AddIdleConnection((codec, token) => ServeAsync(codec, async (c, request) =>
            {
                if (request.Path.StartsWith("/rst", StringComparison.Ordinal))
                    await c.WriteFrameAsync(RstStream(request.StreamId, Http2ErrorCode.InternalError), token);
                else
                    await RespondAsync(c, request, token);
            }, token), ct);
            harness.AddIdleConnection((codec, token) =>
            {
                Volatile.Write(ref spare.Value, true);
                return ServeAsync(codec, (c, request) => RespondAsync(c, request, token), token);
            }, ct);
            return harness;
        }

        private static async Task<Exception> DispatchCapturingAsync(
            Harness harness,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct)
        {
            await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, ct));
            try
            {
                await harness.Transport.DispatchAsync(request, handler, context, ct);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static async Task AssertConnectionStaysAsync(Harness harness, StrongBox<bool> spareUsed, CancellationToken ct)
        {
            Assert.IsTrue(harness.Transport.HasHttp2Connection(Host, Port), "a handler fault keeps the shared connection");
            await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/after", null, ct));
            Assert.IsFalse(Volatile.Read(ref spareUsed.Value), "the request is never replayed");
        }

        private static int RequestFailedCount(RequestContext context) =>
            context.Timeline.Count(e => e.Name == "RequestFailed");

        private sealed class StrongBox<T>
        {
            public T Value;
        }

        /// <summary>
        /// Counts OnResponseStart and OnResponseError; optionally fails in OnResponseStartAsync and rethrows the
        /// error it is given from OnResponseError.
        /// </summary>
        private sealed class CountingErrorHandler : IHttpHandler
        {
            public const string StartFailure = "h2-handler-start-failure";
            private readonly bool _failResponseStart;
            private readonly bool _rethrowError;
            private int _responseStarts;
            private int _errorCallbacks;

            public CountingErrorHandler(bool failResponseStart, bool rethrowError)
            {
                _failResponseStart = failResponseStart;
                _rethrowError = rethrowError;
            }

            public UHttpException FirstError { get; private set; }
            public int ResponseStarts => Volatile.Read(ref _responseStarts);
            public int ErrorCallbacks => Volatile.Read(ref _errorCallbacks);

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Interlocked.Increment(ref _responseStarts);
                if (_failResponseStart)
                    throw new InvalidOperationException(StartFailure);

                body?.Abort();
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                if (Interlocked.Increment(ref _errorCallbacks) == 1)
                    FirstError = error;
                if (_rethrowError)
                    throw error;
            }
        }
    }
}
