using System;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;

namespace TurboHTTP.Tests.Transport.Http1
{
    public partial class RawSocketTransportTests
    {
        // #824: the public entry points reject these values (#570); a request whose timeout was set
        // past them (an interceptor's SetTimeoutInternal, a caller of the internal API) used to fail in
        // CancelAfter with a raw ArgumentOutOfRangeException that surfaced as UHttpErrorType.Unknown.
        // Above the timer range the transport now applies no timeout.
        private static readonly TimeSpan[] AboveTimerRangeTimeouts =
        {
            TimeSpan.MaxValue,
            TimeSpan.FromDays(30),
        };

        [TestCaseSource(nameof(AboveTimerRangeTimeouts))]
        public void DispatchAsync_TimeoutAboveTimerRange_IsTreatedAsInfinite(TimeSpan timeout)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new HttpServer(async (client, _) =>
                {
                    using var stream = client.GetStream();
                    await ReadRequestHeadersAsync(stream);
                    await WriteResponseAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
                    client.Close();
                });

                using var client = new UHttpClient(new UHttpClientOptions
                {
                    AllowCleartext = true,
                    Transport = new RawSocketTransport(),
                    DisposeTransport = true
                });

                var request = client.Get($"http://127.0.0.1:{server.Port}/");
                request.SetTimeoutInternal(timeout);
                using var response = await request.SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            });
        }

        [Test]
        public void DispatchAsync_NegativeTimeout_FailsAsInvalidRequestThroughOnResponseError()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new RawSocketTransport();
                // Never dialled: the timeout is checked before the connection is opened.
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://127.0.0.1:9/"));
                request.SetTimeoutInternal(TimeSpan.FromMilliseconds(-5));
                var handler = new ErrorRecordingHandler();

                await transport.DispatchAsync(request, handler, new RequestContext(request));

                Assert.IsNotNull(handler.Error, "OnResponseError must be invoked");
                Assert.AreEqual(UHttpErrorType.InvalidRequest, handler.Error.HttpError.Type, handler.Error.ToString());
            });
        }

        [Test]
        public void DispatchAsync_DisposedTransport_FailsAsInvalidRequestThroughOnResponseError()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new RawSocketTransport();
                transport.Dispose();
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("http://127.0.0.1:9/"));
                var handler = new ErrorRecordingHandler();

                await transport.DispatchAsync(request, handler, new RequestContext(request));

                Assert.IsNotNull(handler.Error, "OnResponseError must be invoked");
                Assert.AreEqual(UHttpErrorType.InvalidRequest, handler.Error.HttpError.Type, handler.Error.ToString());
                Assert.IsInstanceOf<ObjectDisposedException>(handler.Error.HttpError.InnerException);
            });
        }

        private sealed class ErrorRecordingHandler : IHttpHandler
        {
            public UHttpException Error { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Assert.Fail($"Unexpected response {statusCode}");
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }
    }
}
