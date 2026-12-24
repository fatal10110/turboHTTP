using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The members <see cref="UHttpStreamingResponse"/> shares with <see cref="UHttpResponse"/> (#556):
    /// IsSuccessStatusCode, EnsureSuccessStatusCode, Request and ElapsedTime.
    /// </summary>
    [TestFixture]
    public class UHttpStreamingResponseSharedSurfaceTests
    {
        private const string Secret = "s3cret-token";
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        [TestCase(199)]
        [TestCase(200)]
        [TestCase(204)]
        [TestCase(299)]
        [TestCase(300)]
        [TestCase(304)]
        [TestCase(404)]
        [TestCase(499)]
        [TestCase(503)]
        public void StatusMembers_MatchBufferedResponse(int status)
        {
            var request = SecretRequest();
            using var buffered = new UHttpResponse(
                (HttpStatusCode)status, new HttpHeaders(), ReadOnlyMemory<byte>.Empty, TimeSpan.Zero, request);
            using var streaming = new UHttpStreamingResponse(
                (HttpStatusCode)status, new HttpHeaders(), Body("x"), request, new RequestContext(request));

            Assert.AreEqual(status >= 200 && status < 300, streaming.IsSuccessStatusCode);
            Assert.AreEqual(buffered.IsSuccessStatusCode, streaming.IsSuccessStatusCode);

            if (buffered.IsSuccessStatusCode)
            {
                Assert.DoesNotThrow(() => streaming.EnsureSuccessStatusCode());
                return;
            }

            var expected = Assert.Throws<UHttpException>(() => buffered.EnsureSuccessStatusCode());
            var actual = Assert.Throws<UHttpException>(() => streaming.EnsureSuccessStatusCode());
            Assert.AreEqual(UHttpErrorType.HttpError, actual.HttpError.Type);
            Assert.AreEqual((HttpStatusCode)status, actual.HttpError.StatusCode);
            Assert.AreEqual(expected.HttpError.Message, actual.HttpError.Message);
            Assert.AreEqual(expected.Message, actual.Message);
        }

        [Test]
        public void EnsureSuccessStatusCode_Failure_LeavesBodyToCaller_AndKeepsTheErrorRedacted()
        {
            AssertAsync.Run(async () =>
            {
                var request = SecretRequest();
                var headers = new HttpHeaders();
                headers.Set("Set-Cookie", "session=" + Secret);
                var source = Body("error body " + Secret);
                var response = new UHttpStreamingResponse(
                    HttpStatusCode.Unauthorized, headers, source, request, new RequestContext(request));

                var ex = Assert.Throws<UHttpException>(() => response.EnsureSuccessStatusCode());

                StringAssert.DoesNotContain(Secret, ex.ToString());
                StringAssert.DoesNotContain(Secret, ex.HttpError.ToString());
                Assert.IsFalse(response.IsDisposed);
                Assert.AreEqual(0, source.AbortCount);
                Assert.AreEqual(0, source.DisposeAsyncCount);

                using (var reader = new StreamReader(response.Body, Encoding.UTF8, false, 256, leaveOpen: true))
                    Assert.AreEqual("error body " + Secret, await reader.ReadToEndAsync());

                await response.DisposeAsync();
                Assert.AreEqual(1, source.DisposeAsyncCount);
            });
        }

        [Test]
        public void Request_IsTheDispatchedRequest_UntilTheResponseIsDisposed()
        {
            AssertAsync.Run(async () =>
            {
                UHttpRequest dispatched = null;
                using var client = CreateClient((request, handler, context) =>
                {
                    dispatched = request;
                    handler.OnRequestStart(request, context);
                    return handler.OnResponseStartAsync(200, new HttpHeaders(), Body("x"), context).AsTask();
                });

                var response = await client.Get("https://example.test/first").SendStreamingAsync();
                Assert.IsNotNull(dispatched);
                Assert.AreSame(dispatched, response.Request);
                Assert.AreEqual("https://example.test/first", response.Request.Uri.AbsoluteUri);

                await response.DisposeAsync();
                Assert.Throws<ObjectDisposedException>(() => _ = response.Request);
            });
        }

        [Test]
        public void Request_IsTheLastOneTheDispatchStarted()
        {
            AssertAsync.Run(async () =>
            {
                var lastHop = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/second"));
                using var client = CreateClient((request, handler, context) =>
                {
                    handler.OnRequestStart(request, context);
                    handler.OnRequestStart(lastHop, context);
                    return handler.OnResponseStartAsync(200, new HttpHeaders(), Body("x"), context).AsTask();
                });

                await using var response = await client.Get("https://example.test/first").SendStreamingAsync();
                Assert.AreSame(lastHop, response.Request);
            });
        }

        [Test]
        public void ElapsedTime_OfASend_FollowsItsContext()
        {
            AssertAsync.Run(async () =>
            {
                RequestContext sendContext = null;
                using var client = CreateClient((request, handler, context) =>
                {
                    sendContext = context;
                    handler.OnRequestStart(request, context);
                    return handler.OnResponseStartAsync(200, new HttpHeaders(), Body("x"), context).AsTask();
                });

                await using var response = await client.Get("https://example.test/").SendStreamingAsync();
                var before = sendContext.Elapsed;
                var elapsed = response.ElapsedTime;
                Assert.GreaterOrEqual(elapsed, before);
                Assert.LessOrEqual(elapsed, sendContext.Elapsed);
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ElapsedTime_GrowsUntilTheBodyIsReadToItsEnd(bool knownLength)
        {
            AssertAsync.Run(async () =>
            {
                var request = SecretRequest();
                var context = new RequestContext(request);
                IResponseBodySource source = Body("abcd");
                if (!knownLength)
                    source = new ReportedLengthSource(source, null);
                var response = new UHttpStreamingResponse(
                    HttpStatusCode.OK, new HttpHeaders(), source, request, context);

                var atHeaders = response.ElapsedTime;
                WaitForClock(context, atHeaders);
                Assert.Greater(response.ElapsedTime, atHeaders);

                var buffer = new byte[2];
                Assert.AreEqual(2, await response.Body.ReadAsync(buffer, 0, 2));
                var midBody = response.ElapsedTime;
                WaitForClock(context, midBody);
                Assert.Greater(response.ElapsedTime, midBody, "stopped before the end of the body");

                Assert.AreEqual(2, await response.Body.ReadAsync(buffer, 0, 2));
                if (!knownLength)
                    Assert.AreEqual(0, await response.Body.ReadAsync(buffer, 0, 2));

                await AssertStoppedAsync(response, context);
            });
        }

        [TestCase(HttpMethod.HEAD, 200, 1234L)]
        [TestCase(HttpMethod.HEAD, 200, null)]
        [TestCase(HttpMethod.GET, 101, null)]
        [TestCase(HttpMethod.GET, 204, null)]
        [TestCase(HttpMethod.GET, 304, 1234L)]
        [TestCase(HttpMethod.GET, 200, 0L)]
        public void ElapsedTime_OfAResponseWithoutContent_IsFinalAtTheHeaders(
            HttpMethod method, int status, long? reportedLength)
        {
            AssertAsync.Run(async () =>
            {
                var request = SecretRequest(method);
                var context = new RequestContext(request);
                WaitForClock(context, TimeSpan.Zero);
                var source = new ReportedLengthSource(Body(string.Empty), reportedLength);
                var response = new UHttpStreamingResponse(
                    (HttpStatusCode)status, new HttpHeaders(), source, request, context);

                // Neither read nor disposed.
                await AssertStoppedAsync(response, context);
            });
        }

        [Test]
        public void ElapsedTime_StopsWhenTheBodyIsAbandoned()
        {
            AssertAsync.Run(async () =>
            {
                var request = SecretRequest();
                var context = new RequestContext(request);
                var response = new UHttpStreamingResponse(
                    HttpStatusCode.OK, new HttpHeaders(), Body("abcd"), request, context);

                response.Body.Dispose();

                await AssertStoppedAsync(response, context);
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ElapsedTime_StopsWhenTheResponseIsDisposed(bool synchronously)
        {
            AssertAsync.Run(async () =>
            {
                var request = SecretRequest();
                var context = new RequestContext(request);
                var response = new UHttpStreamingResponse(
                    HttpStatusCode.OK, new HttpHeaders(), Body("abcd"), request, context);

                if (synchronously)
                    response.Dispose();
                else
                    await response.DisposeAsync();

                await AssertStoppedAsync(response, context);
            });
        }

        [Test]
        public void PublicConstructor_HasNoRequestAndNoElapsedTime()
        {
            using var response = new UHttpStreamingResponse(HttpStatusCode.OK, new HttpHeaders(), Body("x"));

            Assert.IsNull(response.Request);
            Assert.AreEqual(TimeSpan.Zero, response.ElapsedTime);
            response.Body.Dispose();
            Assert.AreEqual(TimeSpan.Zero, response.ElapsedTime);
        }

        private static async Task AssertStoppedAsync(UHttpStreamingResponse response, RequestContext context)
        {
            var final = response.ElapsedTime;
            Assert.Greater(final, TimeSpan.Zero);
            WaitForClock(context, final);
            Assert.AreEqual(final, response.ElapsedTime);

            await response.DisposeAsync();
            Assert.AreEqual(final, response.ElapsedTime);
        }

        /// <summary>Waits until the (still running) clock of the context has passed <paramref name="time"/>.</summary>
        private static void WaitForClock(RequestContext context, TimeSpan time)
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => context.Elapsed > time, Timeout), "the context clock stopped");
        }

        private static UHttpRequest SecretRequest(HttpMethod method = HttpMethod.GET)
        {
            return new UHttpRequest(method, new Uri("https://example.test/?token=" + Secret));
        }

        private static MockResponseBodySource Body(string text)
        {
            return new MockResponseBodySource(Encoding.UTF8.GetBytes(text));
        }

        private static UHttpClient CreateClient(Func<UHttpRequest, IHttpHandler, RequestContext, Task> dispatch)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = new DelegateTransport(dispatch),
                FollowRedirects = false
            });
        }

        private sealed class DelegateTransport : IHttpTransport
        {
            private readonly Func<UHttpRequest, IHttpHandler, RequestContext, Task> _dispatch;

            internal DelegateTransport(Func<UHttpRequest, IHttpHandler, RequestContext, Task> dispatch)
            {
                _dispatch = dispatch;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                return _dispatch(request, handler, context);
            }

            public void Dispose()
            {
            }
        }

        /// <summary>
        /// Reports another length than its inner source has: null like a chunked body (only a read of 0 marks the end),
        /// or the content-length field of a response without content, as HTTP/2 does.
        /// </summary>
        private sealed class ReportedLengthSource : IResponseBodySource
        {
            private readonly IResponseBodySource _inner;

            internal ReportedLengthSource(IResponseBodySource inner, long? length)
            {
                _inner = inner;
                Length = length;
            }

            public long? Length { get; }

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data) => _inner.TryGetBufferedData(out data);

            public bool TryDetachBufferedBody(out DetachedBufferedBody body) => _inner.TryDetachBufferedBody(out body);

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) =>
                _inner.ReadAsync(destination, ct);

            public ValueTask DrainAsync(CancellationToken ct) => _inner.DrainAsync(ct);

            public void Abort() => _inner.Abort();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _inner.GetTrailersAsync(ct);

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
        }
    }
}
