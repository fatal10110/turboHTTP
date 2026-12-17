using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for #758: interceptors that send a rewritten copy of the request keep the copy
    /// on <see cref="RequestContext.Request"/> only while it is dispatched, put the caller's request
    /// back on success, failure and cancellation (also when next() completes asynchronously), and
    /// dispose the copy when next() fails. The redirect interceptor restores the request it received
    /// once its chain ends.
    /// </summary>
    [TestFixture]
    public class InterceptorRewriteContractTests
    {
        public enum Rewriter
        {
            Cookie,
            DefaultHeaders,
            Auth,
            Decompression
        }

        public enum Outcome
        {
            Success,
            Fault,
            Canceled
        }

        private static readonly Uri Target = new Uri("https://example.test/resource");

        [TestCase(Rewriter.Cookie, Outcome.Success)]
        [TestCase(Rewriter.Cookie, Outcome.Fault)]
        [TestCase(Rewriter.Cookie, Outcome.Canceled)]
        [TestCase(Rewriter.DefaultHeaders, Outcome.Success)]
        [TestCase(Rewriter.DefaultHeaders, Outcome.Fault)]
        [TestCase(Rewriter.DefaultHeaders, Outcome.Canceled)]
        [TestCase(Rewriter.Auth, Outcome.Success)]
        [TestCase(Rewriter.Auth, Outcome.Fault)]
        [TestCase(Rewriter.Auth, Outcome.Canceled)]
        [TestCase(Rewriter.Decompression, Outcome.Success)]
        [TestCase(Rewriter.Decompression, Outcome.Fault)]
        [TestCase(Rewriter.Decompression, Outcome.Canceled)]
        public void AsyncNext_RestoresCallerRequest_AndDisposesCopyOnFailure(Rewriter rewriter, Outcome outcome)
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = CreateRewriter(rewriter);
                using var request = new UHttpRequest(HttpMethod.GET, Target);
                var context = new RequestContext(request);

                UHttpRequest dispatched = null;
                UHttpRequest onContextDuringDispatch = null;
                DispatchFunc next = async (req, handler, ctx, ct) =>
                {
                    dispatched = req;
                    onContextDuringDispatch = ctx.Request;

                    // Complete asynchronously: the restore must not depend on a synchronous throw.
                    await Task.Yield();

                    if (outcome == Outcome.Fault)
                        throw new InvalidOperationException("transport failed");
                    if (outcome == Outcome.Canceled)
                        throw new OperationCanceledException();
                };

                Exception thrown = null;
                try
                {
                    await interceptor.Wrap(next)(request, new NullHandler(), context, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.IsNotNull(dispatched);
                Assert.AreNotSame(request, dispatched, "the interceptor must have rewritten a copy");
                Assert.AreSame(dispatched, onContextDuringDispatch, "the copy is on the context while dispatched");
                Assert.AreSame(request, context.Request, "the caller's request is restored after dispatch");

                switch (outcome)
                {
                    case Outcome.Success:
                        Assert.IsNull(thrown);
                        break;
                    case Outcome.Fault:
                        Assert.IsInstanceOf<InvalidOperationException>(thrown);
                        Assert.Throws<ObjectDisposedException>(() => dispatched.ThrowIfDisposed(),
                            "the copy must be disposed when next() faults");
                        break;
                    default:
                        Assert.IsInstanceOf<OperationCanceledException>(thrown);
                        Assert.Throws<ObjectDisposedException>(() => dispatched.ThrowIfDisposed(),
                            "the copy must be disposed when next() is canceled");
                        break;
                }

                Assert.DoesNotThrow(() => request.ThrowIfDisposed(), "the caller's request is never disposed");
            });
        }

        [Test]
        public void AuthUnauthorizedRetry_RestoresCallerRequestAfterBothAttempts()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new RotatingTokenProvider();
                var interceptor = new AuthInterceptor(provider, new AuthInterceptorOptions { RetryOnUnauthorized = true });
                using var request = new UHttpRequest(HttpMethod.GET, Target);
                var context = new RequestContext(request);

                var seen = new List<string>();
                DispatchFunc next = async (req, handler, ctx, ct) =>
                {
                    await Task.Yield();
                    seen.Add(req.Headers.Get("Authorization"));
                    Assert.AreSame(req, ctx.Request);
                    handler.OnRequestStart(req, ctx);
                    await handler.OnResponseStartAsync(
                        seen.Count == 1 ? 401 : 200, new HttpHeaders(), null, ctx);
                };

                await interceptor.Wrap(next)(request, new NullHandler(), context, CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "Bearer token-1", "Bearer token-2" }, seen);
                Assert.AreSame(request, context.Request);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RedirectChain_RestoresReceivedRequestWhenChainEnds(bool lastHopFails)
        {
            AssertAsync.Run(async () =>
            {
                var hopsOnContext = new List<UHttpRequest>();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    hopsOnContext.Add(ctx.Request);
                    if (req.Uri.AbsolutePath == "/start")
                    {
                        var headers = new HttpHeaders();
                        headers.Set("Location", "https://example.test/final");
                        return Task.FromResult(new UHttpResponse(
                            HttpStatusCode.Found, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                    }

                    if (lastHopFails)
                        throw new InvalidOperationException("hop failed");

                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
                });

                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { new RedirectInterceptor() }, transport);
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/start"));
                var context = new RequestContext(request);

                Exception thrown = null;
                try
                {
                    using var response = await pipeline.ExecuteAsync(request, context);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.AreEqual(lastHopFails, thrown != null);
                Assert.AreEqual(2, hopsOnContext.Count);
                Assert.AreSame(request, hopsOnContext[0]);
                Assert.AreEqual("/final", hopsOnContext[1].Uri.AbsolutePath, "the hop is on the context while dispatched");
                Assert.AreSame(request, context.Request, "the received request is restored when the chain ends");
            });
        }

        private static IHttpInterceptor CreateRewriter(Rewriter rewriter)
        {
            switch (rewriter)
            {
                case Rewriter.Cookie:
                    var jar = new CookieJar();
                    jar.StoreFromSetCookieHeaders(Target, new[] { "session=1; Path=/" });
                    return new CookieInterceptor(jar);
                case Rewriter.DefaultHeaders:
                    var defaults = new HttpHeaders();
                    defaults.Set("X-Default", "1");
                    return new DefaultHeadersInterceptor(defaults);
                case Rewriter.Auth:
                    return new AuthInterceptor(new StaticTokenProvider("secret-token"));
                default:
                    return new DecompressionInterceptor();
            }
        }

        private sealed class RotatingTokenProvider : IAuthTokenProvider, IAuthTokenInvalidator
        {
            public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
            {
                return Task.FromResult("token-1");
            }

            public Task<string> InvalidateTokenAsync(string rejectedToken, CancellationToken cancellationToken = default)
            {
                return Task.FromResult("token-2");
            }
        }

        private sealed class NullHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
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
            }
        }
    }
}
