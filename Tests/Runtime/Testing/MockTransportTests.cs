using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Tests;

namespace TurboHTTP.Tests.Testing
{
    [TestFixture]
    public class MockTransportTests
    {
        [Test]
        public void DispatchAsync_QueuedResponse_CallsRequestStartBeforeResponseCallbacks()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                transport.EnqueueResponse(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("ok"));

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/mock"));
                var context = new RequestContext(request);
                var handler = new CallbackRecorder();

                await transport.DispatchAsync(request, handler, context, CancellationToken.None);

                CollectionAssert.AreEqual(
                    new[] { "request", "start:200", "data:2", "end" },
                    handler.Events);
                Assert.AreEqual("ok", handler.GetBodyAsString());
                Assert.AreEqual(1, transport.RequestCount);
                Assert.AreEqual("https://example.test/mock", transport.CapturedRequests[0].Uri.ToString());
            });
        }

        [Test]
        public void DispatchAsync_QueuedError_CallsRequestStartThenResponseError()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                transport.EnqueueError(
                    new UHttpError(UHttpErrorType.NetworkError, "boom"),
                    statusCode: HttpStatusCode.ServiceUnavailable);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/error"));
                var context = new RequestContext(request);
                var handler = new CallbackRecorder();

                await transport.DispatchAsync(request, handler, context, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "request", "error" }, handler.Events);
                Assert.IsNotNull(handler.Error);
                Assert.AreEqual(UHttpErrorType.NetworkError, handler.Error.HttpError.Type);
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, handler.Error.HttpError.StatusCode);
            });
        }

        [Test]
        public void DispatchAsync_DelayedResponse_HonorsCancellationAfterRequestStart()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                transport.EnqueueResponse(
                    HttpStatusCode.OK,
                    delay: TimeSpan.FromSeconds(5));

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/slow"));
                var context = new RequestContext(request);
                var handler = new CallbackRecorder();
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                {
                    await transport.DispatchAsync(request, handler, context, cts.Token);
                });

                CollectionAssert.AreEqual(new[] { "request" }, handler.Events);
                Assert.IsNull(handler.Error);
            });
        }

        [Test]
        public void DispatchAsync_WithoutQueuedResponse_ReportsNetworkErrorAfterRequestStart()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(useDefaultFallback: false);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/empty"));
                var context = new RequestContext(request);
                var handler = new CallbackRecorder();

                await transport.DispatchAsync(request, handler, context, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "request", "error" }, handler.Events);
                Assert.IsNotNull(handler.Error);
                Assert.AreEqual(UHttpErrorType.NetworkError, handler.Error.HttpError.Type);
                Assert.AreEqual("MockTransport: no queued response", handler.Error.HttpError.Message);
            });
        }

        [Test]
        public void DispatchAsync_NullFallbackResponse_IsConvertedIntoOnResponseError()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(
                    (Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>>)((req, ctx, ct) =>
                        Task.FromResult<UHttpResponse>(null)));
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/null"));
                var context = new RequestContext(request);
                var handler = new CallbackRecorder();

                await transport.DispatchAsync(request, handler, context, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "request", "error" }, handler.Events);
                Assert.IsNotNull(handler.Error);
                Assert.AreEqual(UHttpErrorType.Unknown, handler.Error.HttpError.Type);
                Assert.That(handler.Error.HttpError.Message, Does.Contain("null response"));
            });
        }

        private sealed class CallbackRecorder : IHttpHandler
        {
            private readonly List<byte> _body = new List<byte>();

            public List<string> Events { get; } = new List<string>();
            public UHttpException Error { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                Events.Add("request");
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Events.Add("start:" + statusCode);
                if (body != null && body.TryGetBufferedData(out var buffered) && !buffered.IsEmpty)
                {
                    Events.Add("data:" + buffered.Length);
                    _body.AddRange(buffered.ToArray());
                }

                Events.Add("end");
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
                Events.Add("error");
            }

            public string GetBodyAsString()
            {
                return _body.Count == 0 ? null : Encoding.UTF8.GetString(_body.ToArray());
            }
        }
    }
}
