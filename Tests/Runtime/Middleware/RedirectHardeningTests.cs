using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for the redirect hardening of #799 (first dispatch without a terminal
    /// callback), #803 (loop key includes the follow-up method) and #804 (body-dropping hop drops
    /// Expect and content-specific header fields, RFC 9110 15.4 step 5 and 10.1.1).
    /// </summary>
    [TestFixture]
    public class RedirectHardeningTests
    {
        private static readonly string[] ContentSpecificHeaders =
        {
            "Content-Type",
            "Content-Encoding",
            "Content-Language",
            "Content-Location",
            "Content-Range",
            "Content-MD5",
            "Content-Digest",
            "Repr-Digest",
            "Digest",
            "Last-Modified",
        };

        [Test]
        public void FirstDispatch_ReturnsWithoutTerminalCallback_FailsInsteadOfHanging()
        {
            AssertAsync.Run(async () =>
            {
                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    callCount++;
                    handler.OnRequestStart(req, ctx);
                    // Neither OnResponseStart nor OnResponseError: the dispatch just returns.
                    return Task.CompletedTask;
                });

                var pipeline = new TestInterceptorPipeline(new[] { new RedirectInterceptor() }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/start"));
                var context = new RequestContext(request);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                {
                    using var _ = await pipeline.ExecuteAsync(request, context);
                });

                Assert.That(ex.HttpError.Message, Does.Contain("terminal callback"));
                Assert.AreEqual(1, callCount);
            });
        }

        [Test]
        public void FirstDispatch_ReturnsWithoutAnyCallback_FailsInsteadOfHanging()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new CallbackTransport((req, handler, ctx, ct) => Task.CompletedTask);

                var pipeline = new TestInterceptorPipeline(new[] { new RedirectInterceptor() }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/start"));
                var context = new RequestContext(request);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                {
                    using var _ = await pipeline.ExecuteAsync(request, context);
                });

                Assert.That(ex.HttpError.Message, Does.Contain("terminal callback"));
            });
        }

        [Test]
        public void PostRedirected307Then303ToSameUri_IsNotALoop()
        {
            AssertAsync.Run(async () =>
            {
                var seen = new List<string>();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    seen.Add(req.Method.ToUpperString() + " " + req.Uri.AbsolutePath);

                    if (req.Uri.AbsolutePath == "/old")
                        return Task.FromResult(Redirect(HttpStatusCode.TemporaryRedirect, "/form", req, ctx));

                    if (req.Method == HttpMethod.POST)
                        return Task.FromResult(Redirect(HttpStatusCode.SeeOther, "/form", req, ctx));

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Encoding.UTF8.GetBytes("result"),
                        ctx.Elapsed,
                        req));
                });

                var pipeline = new TestInterceptorPipeline(new[] { new RedirectInterceptor() }, transport);
                var request = new UHttpRequest(
                    HttpMethod.POST,
                    new Uri("https://example.test/old"),
                    body: Encoding.UTF8.GetBytes("payload"));

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("result", response.GetBodyAsString());
                CollectionAssert.AreEqual(new[] { "POST /old", "POST /form", "GET /form" }, seen);
            });
        }

        [Test]
        public void SameMethodLoop_IsStillDetected()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport((req, ctx, ct) =>
                    Task.FromResult(Redirect(
                        HttpStatusCode.TemporaryRedirect,
                        req.Uri.AbsolutePath == "/a" ? "/b" : "/a",
                        req,
                        ctx)));

                var pipeline = new TestInterceptorPipeline(
                    new[] { new RedirectInterceptor(defaultFollowRedirects: true, defaultMaxRedirects: 10) },
                    transport);
                var request = new UHttpRequest(
                    HttpMethod.POST,
                    new Uri("https://example.test/a"),
                    body: Encoding.UTF8.GetBytes("payload"));

                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                    await pipeline.ExecuteAsync(request, new RequestContext(request)));

                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                StringAssert.Contains("Redirect loop detected", ex.Message);
                Assert.AreEqual(3, transport.RequestCount);
            });
        }

        [Test]
        public void BuildLoopKey_DiffersByFollowUpMethodOnly()
        {
            var uri = new Uri("https://Example.test:8443/form?x=1");

            Assert.AreNotEqual(
                RedirectInterceptor.BuildLoopKey(HttpMethod.POST, uri),
                RedirectInterceptor.BuildLoopKey(HttpMethod.GET, uri));
            Assert.AreEqual(
                RedirectInterceptor.BuildLoopKey(HttpMethod.GET, uri),
                RedirectInterceptor.BuildLoopKey(HttpMethod.GET, new Uri("https://example.test:8443/form?x=1")));
        }

        [Test]
        public void Post303_DropsExpectAndContentSpecificHeaders()
        {
            AssertAsync.Run(async () =>
            {
                var followUpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                HttpMethod? followUpMethod = null;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    if (req.Uri.AbsolutePath == "/submit")
                        return Task.FromResult(Redirect(HttpStatusCode.SeeOther, "/result", req, ctx));

                    followUpMethod = req.Method;
                    foreach (var name in req.Headers.Names)
                        followUpHeaders[name] = req.Headers.Get(name);

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var pipeline = new TestInterceptorPipeline(new[] { new RedirectInterceptor() }, transport);
                var request = CreatePostWithContentHeaders();

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(HttpMethod.GET, followUpMethod);
                Assert.IsFalse(followUpHeaders.ContainsKey("Expect"), "Expect must not survive a body-dropping hop");
                foreach (var name in ContentSpecificHeaders)
                    Assert.IsFalse(followUpHeaders.ContainsKey(name), name + " must not survive a body-dropping hop");
                Assert.AreEqual("kept", followUpHeaders["X-Custom"]);
            });
        }

        [Test]
        public void Post307_KeepsExpectAndContentHeaders()
        {
            AssertAsync.Run(async () =>
            {
                string expect = null;
                string contentEncoding = null;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    if (req.Uri.AbsolutePath == "/submit")
                        return Task.FromResult(Redirect(HttpStatusCode.TemporaryRedirect, "/result", req, ctx));

                    expect = req.Headers.Get("Expect");
                    contentEncoding = req.Headers.Get("Content-Encoding");
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        new HttpHeaders(),
                        Array.Empty<byte>(),
                        ctx.Elapsed,
                        req));
                });

                var pipeline = new TestInterceptorPipeline(new[] { new RedirectInterceptor() }, transport);
                var request = CreatePostWithContentHeaders();

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual("100-continue", expect);
                Assert.AreEqual("gzip", contentEncoding);
            });
        }

        private static UHttpRequest CreatePostWithContentHeaders()
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "application/json");
            headers.Set("Content-Encoding", "gzip");
            headers.Set("content-language", "en");
            headers.Set("Content-Location", "/drafts/1");
            headers.Set("Content-Range", "bytes 0-6/7");
            headers.Set("Content-MD5", "Q2hlY2sgSW50ZWdyaXR5IQ==");
            headers.Set("Content-Digest", "sha-256=:AAAA:");
            headers.Set("Repr-Digest", "sha-256=:AAAA:");
            headers.Set("Digest", "SHA-256=AAAA");
            headers.Set("Last-Modified", "Tue, 15 Nov 1994 12:45:26 GMT");
            headers.Set("X-Custom", "kept");

            return new UHttpRequest(
                    HttpMethod.POST,
                    new Uri("https://example.test/submit"),
                    headers,
                    Encoding.UTF8.GetBytes("payload"))
                .WithExpectContinue();
        }

        private static UHttpResponse Redirect(HttpStatusCode status, string location, UHttpRequest req, RequestContext ctx)
        {
            var headers = new HttpHeaders();
            headers.Set("Location", location);
            return new UHttpResponse(status, headers, Array.Empty<byte>(), ctx.Elapsed, req);
        }

        private sealed class CallbackTransport : IHttpTransport
        {
            private readonly Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> _dispatch;

            internal CallbackTransport(Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> dispatch)
            {
                _dispatch = dispatch;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                return _dispatch(request, handler, context, cancellationToken);
            }

            public ValueTask<UHttpResponse> SendAsync(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
            }
        }
    }
}
