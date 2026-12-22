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

namespace TurboHTTP.Tests.Auth
{
    /// <summary><see cref="RequestMetadataKeys.SkipAuth"/> holds for the redirect hops of the request (#793).</summary>
    [TestFixture]
    public class AuthInterceptorSkipAuthRedirectTests
    {
        private sealed class CountingTokenProvider : IAuthTokenProvider
        {
            private int _calls;

            public int Calls => Volatile.Read(ref _calls);

            public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _calls);
                return Task.FromResult("secret-token");
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SkipAuth_NoHopGetsTheToken_InEitherOrder(bool authInsideRedirect)
        {
            AssertAsync.Run(async () =>
            {
                var authorizations = new List<string>();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    authorizations.Add(req.Headers.Get("Authorization"));
                    var headers = new HttpHeaders();
                    var redirect = req.Uri.AbsolutePath == "/start";
                    if (redirect)
                        headers.Set("Location", "https://api.test/landing");
                    return Task.FromResult(new UHttpResponse(
                        redirect ? HttpStatusCode.Found : HttpStatusCode.OK,
                        headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });
                var provider = new CountingTokenProvider();
                var auth = new AuthInterceptor(provider);
                var redirects = new RedirectInterceptor();
                var pipeline = new TestInterceptorPipeline(
                    authInsideRedirect
                        ? new IHttpInterceptor[] { redirects, auth }
                        : new IHttpInterceptor[] { auth, redirects },
                    transport);
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://api.test/start"))
                    .WithMetadata(RequestMetadataKeys.SkipAuth, true);

                using var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                CollectionAssert.AreEqual(new string[] { null, null }, authorizations);
                Assert.AreEqual(0, provider.Calls);
            });
        }
    }
}
