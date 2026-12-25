using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Middleware;
using TurboHTTP.RateLimit;
using TurboHTTP.Testing;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// Everything that enforces or reports the request timeout uses the override on the context (#979). Requests ask
    /// for 5 minutes and the override is 50 ms, so a reader of the request's own timeout hangs the test.
    /// </summary>
    [TestFixture]
    public sealed class TimeoutOverrideTests
    {
        private static readonly TimeSpan Own = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan Overridden = TimeSpan.FromMilliseconds(50);

        [Test]
        public void CopyThatKeepsTheTimeout_KeepsTheOverride()
        {
            using var request = NewRequest();
            var context = Override(request);

            Assert.AreEqual(Overridden, context.GetEffectiveTimeout(request));
            using var derived = request.CreateDerived().WithHeader("X-Test", "1");
            Assert.AreEqual(Overridden, context.GetEffectiveTimeout(derived));
            using var clone = derived.Clone();
            Assert.AreEqual(Overridden, context.GetEffectiveTimeout(clone));
        }

        [Test]
        public void TimeoutSetBehindTheOverride_Wins_EvenWithTheSameLength()
        {
            using var request = NewRequest();
            var context = Override(request);

            foreach (var timeout in new[] { TimeSpan.FromSeconds(3), Own })
            {
                using var chosen = request.CreateDerived(timeout);
                Assert.AreEqual(timeout, context.GetEffectiveTimeout(chosen), "CreateDerived(timeout)");
                using var copy = chosen.CreateDerived();
                Assert.AreEqual(timeout, context.GetEffectiveTimeout(copy), "a copy of it");
                using var changed = request.CreateDerived().WithTimeout(timeout);
                Assert.AreEqual(timeout, context.GetEffectiveTimeout(changed), "WithTimeout");
            }
        }

        [Test]
        public void OverrideOfARequestWithALoweredTimeout_Applies()
        {
            using var hop = NewRequest();
            hop.SetTimeoutInternal(TimeSpan.FromSeconds(7));

            Assert.AreEqual(Overridden, Override(hop).GetEffectiveTimeout(hop));
        }

        [TestCase("", TestName = "RawSocketTransport_WaitingForTheHead_EnforcesAndReportsTheOverride")]
        [TestCase("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nabc",
            TestName = "RawSocketTransport_WaitingForTheBody_EnforcesAndReportsTheOverride")]
        public void RawSocketTransport_EnforcesAndReportsTheOverride(string response)
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    // Not awaited before the send ends: on a slow machine the deadline can pass before the connect.
                    _ = RespondOnceAsync(listener, response, finished.Task);
                    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    using var transport = new RawSocketTransport();
                    using var request = new UHttpRequest(
                        HttpMethod.GET, new Uri("http://127.0.0.1:" + port + "/hang"), timeout: Own);
                    TestHelpers.AllowLoopbackCleartext(request);

                    await AssertTimedOutAsync(Send(transport, request), "Request timed out after 0.05s");
                }
                finally
                {
                    finished.TrySetResult(true);
                    listener.Stop();
                }
            });
        }

        [Test]
        public void Http2Stream_ReportsTheOverride_AfterTheDispatchRemovedIt()
        {
            AssertAsync.Run(async () =>
            {
                using var request = NewRequest();
                var context = Override(request);
                using var connection = new Http2Connection(Stream.Null, new Http2Options(), new StreamingOptions());
                var stream = new Http2Stream();
                stream.Initialize(1, request, new BodyKeepingHandler(), context, 65535, 65535, connection);
                Assert.IsTrue(stream.TryStartResponse(200, new HttpHeaders(), 5, endStream: false));
                var source = stream.ResponseBodySource;
                context.TimeoutOverride = null;

                stream.Cancel(new CancellationToken(canceled: true));
                await stream.CompletionTask;

                var error = await TestHelpers.AssertThrowsAsync<UHttpException>(
                    async () => await source.ReadAsync(new byte[8], CancellationToken.None));
                Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                Assert.AreEqual("Request timed out after 0.05s", error.HttpError.Message);
                await source.DisposeAsync();
            });
        }

        [Test]
        public void MockTransport_EnforcesReportsAndCapturesTheOverride()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new MockTransport();
                transport.EnqueueResponse(delay: Own);
                using var request = NewRequest();

                await AssertTimedOutAsync(Send(transport, request), "Request timed out after 0.05s");

                Assert.AreEqual(Overridden, transport.LastRequest.Timeout);
            });
        }

        [Test]
        public void AuthInterceptor_BoundsTheTokenProviderByTheOverride()
        {
            AssertAsync.Run(async () =>
            {
                using var transport = new MockTransport();
                using var request = NewRequest();

                await AssertTimedOutAsync(
                    Send(transport, request, new AuthInterceptor(new HungProvider())), "within the request timeout (0.05 s)");
            });
        }

        [Test]
        public void ConcurrencyInterceptor_BoundsThePermitWaitByTheOverride()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(1, 1, maxQueueLength: 0, maxWait: Own);
                using var permit = await limiter.AcquireLeaseAsync("example.test");
                using var transport = new MockTransport();
                using var request = NewRequest();

                await AssertTimedOutAsync(Send(transport, request, new ConcurrencyInterceptor(limiter)), string.Empty);

                Assert.AreEqual(0, transport.RequestCount);
            });
        }

        [Test]
        public void RedirectBudget_ComparesWithTheOverride_AndTheRemainderWins()
        {
            using var request = NewRequest();
            var context = new RequestContext(request) { TimeoutOverride = new TimeoutOverride(request, TimeSpan.FromHours(2)) };

            // Above the hop's own timeout and below the override: the remainder is what the hop may use.
            using var hop = request.CreateDerived();
            RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(hop, context, TimeSpan.FromHours(1));
            Assert.That(context.GetEffectiveTimeout(hop), Is.GreaterThan(Own).And.LessThanOrEqualTo(TimeSpan.FromHours(1)));

            // Above both: the hop keeps the override.
            using var second = request.CreateDerived();
            RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(second, context, TimeSpan.FromHours(3));
            Assert.AreEqual(TimeSpan.FromHours(2), context.GetEffectiveTimeout(second));
        }

        [Test]
        public void RedirectChain_UsesTheOverrideAsItsBudget()
        {
            AssertAsync.Run(async () =>
            {
                var location = new HttpHeaders();
                location.Set("Location", "https://example.test/next");
                using var transport = new MockTransport();
                transport.EnqueueResponse(HttpStatusCode.Found, location);
                transport.EnqueueResponse();
                using var request = NewRequest();
                var context = new RequestContext(request) { TimeoutOverride = new TimeoutOverride(request, TimeSpan.FromHours(1)) };

                using var response = await new TestInterceptorPipeline(new IHttpInterceptor[] { new RedirectInterceptor() }, transport)
                    .ExecuteAsync(request, context);

                Assert.AreEqual(2, transport.RequestCount);
                Assert.That(
                    transport.LastRequest.Timeout,
                    Is.GreaterThan(Own).And.LessThanOrEqualTo(TimeSpan.FromHours(1)),
                    "the second hop gets the rest of the override");
            });
        }

        private static UHttpRequest NewRequest() =>
            new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/override"), timeout: Own);

        private static RequestContext Override(UHttpRequest request) =>
            new RequestContext(request) { TimeoutOverride = new TimeoutOverride(request, Overridden) };

        private static Task<UHttpResponse> Send(
            IHttpTransport transport, UHttpRequest request, params IHttpInterceptor[] interceptors) =>
            new TestInterceptorPipeline(interceptors, transport).ExecuteAsync(request, Override(request));

        /// <summary>Writes <paramref name="response"/> to one connection and keeps it open until the test ends.</summary>
        private static async Task RespondOnceAsync(TcpListener listener, string response, Task finished)
        {
            try
            {
                using var server = await listener.AcceptTcpClientAsync();
                var bytes = Encoding.ASCII.GetBytes(response);
                await server.GetStream().WriteAsync(bytes, 0, bytes.Length);
                await finished;
            }
            catch (Exception ex) when (ex is ObjectDisposedException || ex is SocketException || ex is IOException)
            {
                // The test ended first.
            }
        }

        private static async Task AssertTimedOutAsync(Task<UHttpResponse> send, string message)
        {
            var error = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
            {
                using var response = await send;
            });
            Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type, error.ToString());
            StringAssert.Contains(message, error.HttpError.Message);
        }

        /// <summary>Leaves the response body to the test.</summary>
        private sealed class BodyKeepingHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context) => default;

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }

        private sealed class HungProvider : IAuthTokenProvider
        {
            private readonly TaskCompletionSource<string> _never = new TaskCompletionSource<string>();

            public Task<string> GetTokenAsync(CancellationToken cancellationToken = default) => _never.Task;
        }
    }
}
