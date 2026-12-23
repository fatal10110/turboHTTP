using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The request-start path of <see cref="HandlerCallbackSafetyWrapper"/> (#535): it allocates nothing, and a
    /// throwing handler still ends in exactly one terminal error.
    /// </summary>
    [TestFixture]
    public sealed class HandlerCallbackSafetyWrapperRequestStartTests
    {
        private static UHttpRequest Request() => new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/start"));

        [Test]
        public void OnRequestStart_PassesTheRequest_AndFallsBackToTheWrapperContext()
        {
            var request = Request();
            var own = new RequestContext(request);
            var other = new RequestContext(request);
            var inner = new RecordingHandler();
            var wrapper = HandlerCallbackSafetyWrapper.Wrap(inner, own);

            wrapper.OnRequestStart(request, other);
            Assert.AreSame(request, inner.LastRequest);
            Assert.AreSame(other, inner.LastContext);

            wrapper.OnRequestStart(request, null);
            Assert.AreSame(own, inner.LastContext);
            Assert.AreEqual(2, inner.StartCount);
            Assert.AreEqual(0, inner.ErrorCount);
        }

        [Test]
        public void OnRequestStart_ThrowingHandler_ReportsOneError_AndTerminates()
        {
            var request = Request();
            var context = new RequestContext(request);
            var failure = new InvalidOperationException("start failed");
            var inner = new RecordingHandler { StartFailure = failure };
            var wrapper = HandlerCallbackSafetyWrapper.Wrap(inner, context);

            Assert.DoesNotThrow(() => wrapper.OnRequestStart(request, context));

            Assert.AreEqual(1, inner.ErrorCount);
            Assert.AreEqual(UHttpErrorType.Unknown, inner.LastError.HttpError.Type);
            Assert.AreSame(failure, inner.LastError.HttpError.InnerException);
            Assert.AreSame(context, inner.LastContext);

            wrapper.OnRequestStart(request, context);
            wrapper.OnResponseError(new UHttpException(new UHttpError(UHttpErrorType.Unknown, "late")), context);
            Assert.AreEqual(1, inner.StartCount, "No callback is delivered after the terminal error.");
            Assert.AreEqual(1, inner.ErrorCount);
        }

        [Test]
        public void OnRequestStart_ThrowingHandler_WhoseErrorCallbackThrows_SurfacesTheSecondFailure()
        {
            var request = Request();
            var context = new RequestContext(request);
            var second = new InvalidOperationException("error callback failed");
            var inner = new RecordingHandler
            {
                StartFailure = new InvalidOperationException("start failed"),
                ErrorFailure = second
            };
            var wrapper = HandlerCallbackSafetyWrapper.Wrap(inner, context);

            var thrown = Assert.Throws<HandlerCallbackException>(() => wrapper.OnRequestStart(request, context));

            Assert.AreSame(second, thrown.InnerException);
        }

#if NETCOREAPP
        [Test]
        public void OnRequestStart_AllocatesNothing()
        {
            var request = Request();
            var context = new RequestContext(request);
            var inner = new RecordingHandler();
            var wrapper = HandlerCallbackSafetyWrapper.Wrap(inner, context);

            var bytes = ThreadAllocations.PerRun(() => wrapper.OnRequestStart(request, context));

            TestContext.Out.WriteLine("handler_wrapper_request_start managed_bytes=" + bytes);
            Assert.AreEqual(0, bytes);
            Assert.Greater(inner.StartCount, 0);
        }
#endif

        private sealed class RecordingHandler : IHttpHandler
        {
            internal Exception StartFailure;
            internal Exception ErrorFailure;
            internal int StartCount;
            internal int ErrorCount;
            internal UHttpRequest LastRequest;
            internal RequestContext LastContext;
            internal UHttpException LastError;

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                StartCount++;
                LastRequest = request;
                LastContext = context;
                if (StartFailure != null)
                    throw StartFailure;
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
                ErrorCount++;
                LastError = error;
                LastContext = context;
                if (ErrorFailure != null)
                    throw ErrorFailure;
            }
        }
    }
}
