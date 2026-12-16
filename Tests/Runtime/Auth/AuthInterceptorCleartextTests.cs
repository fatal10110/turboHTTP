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
    /// <summary>
    /// Regression tests for #739: by default the credential is attached only to https requests and
    /// to loopback hosts (RFC 6750 section 5.3, RFC 7617 section 4); AllowCleartext opts out.
    /// </summary>
    [TestFixture]
    public class AuthInterceptorCleartextTests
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

        private static MockTransport CreateTransport(List<string> authorizations, Dictionary<string, string> redirects = null)
        {
            return new MockTransport((req, ctx, ct) =>
            {
                authorizations.Add(req.Headers.Get("Authorization"));

                if (redirects != null && redirects.TryGetValue(req.Uri.AbsoluteUri, out var location))
                {
                    var headers = new HttpHeaders();
                    headers.Set("Location", location);
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.Found, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                }

                return Task.FromResult(new UHttpResponse(
                    HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
            });
        }

        private static async Task<string> SendAsync(AuthInterceptor auth, string uri)
        {
            var authorizations = new List<string>();
            var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { auth }, CreateTransport(authorizations));
            var request = new UHttpRequest(HttpMethod.GET, new Uri(uri));
            var response = await pipeline.ExecuteAsync(request, new RequestContext(request));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual(1, authorizations.Count);
            return authorizations[0];
        }

        [Test]
        public void Default_HttpsRequest_GetsTheToken()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new CountingTokenProvider();
                var auth = new AuthInterceptor(provider);

                Assert.AreEqual("Bearer secret-token", await SendAsync(auth, "https://api.test/v1/me"));
                Assert.AreEqual(1, provider.Calls);
            });
        }

        [Test]
        public void Default_HttpNonLoopback_GetsNoTokenAndTheProviderIsNotAsked()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new CountingTokenProvider();
                var auth = new AuthInterceptor(provider);

                Assert.IsNull(await SendAsync(auth, "http://api.test/v1/me"));
                Assert.IsNull(await SendAsync(auth, "HTTP://10.0.0.5:8080/v1/me"));
                Assert.AreEqual(0, provider.Calls, "the provider is not asked for a cleartext request");
            });
        }

        [Test]
        public void Default_OptionsWithoutAllowCleartext_HttpGetsNoToken()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new CountingTokenProvider();
                var options = new AuthInterceptorOptions();
                Assert.IsFalse(options.AllowCleartext, "secure default");
                var auth = new AuthInterceptor(provider, options);

                Assert.IsNull(await SendAsync(auth, "http://api.test/"));
                Assert.AreEqual(0, provider.Calls);
            });
        }

        [Test]
        public void Default_HttpAllowedOrigin_StillGetsNoToken()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new CountingTokenProvider();
                var options = new AuthInterceptorOptions();
                options.AllowedOrigins.Add(new Uri("http://api.test:8080"));
                var auth = new AuthInterceptor(provider, options);

                Assert.IsNull(await SendAsync(auth, "http://api.test:8080/v1"));
                Assert.AreEqual(0, provider.Calls);
            });
        }

        [TestCase("http://localhost/v1")]
        [TestCase("http://LOCALHOST:5000/v1")]
        [TestCase("http://127.0.0.1:8080/v1")]
        [TestCase("http://127.1.2.3/v1")]
        [TestCase("http://[::1]:8080/v1")]
        public void Default_HttpLoopback_GetsTheToken(string uri)
        {
            AssertAsync.Run(async () =>
            {
                var provider = new CountingTokenProvider();
                var auth = new AuthInterceptor(provider);

                Assert.AreEqual("Bearer secret-token", await SendAsync(auth, uri));
                Assert.AreEqual(1, provider.Calls);
            });
        }

        [Test]
        public void AllowCleartext_HttpNonLoopback_GetsTheToken()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new CountingTokenProvider();
                var auth = new AuthInterceptor(provider, new AuthInterceptorOptions { AllowCleartext = true });

                Assert.AreEqual("Bearer secret-token", await SendAsync(auth, "http://api.test/v1/me"));
                Assert.AreEqual(1, provider.Calls);
            });
        }

        [Test]
        public void AllowCleartext_HttpAllowedOrigin_GetsTheToken()
        {
            AssertAsync.Run(async () =>
            {
                var options = new AuthInterceptorOptions { AllowCleartext = true };
                options.AllowedOrigins.Add(new Uri("http://api.test:8080"));
                var auth = new AuthInterceptor(new CountingTokenProvider(), options);

                Assert.AreEqual("Bearer secret-token", await SendAsync(auth, "http://api.test:8080/v1"));
                Assert.IsNull(await SendAsync(auth, "http://other.test:8080/v1"), "the allow-list still applies");
            });
        }

        [Test]
        public void BasicScheme_FollowsTheSameRule()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new CountingTokenProvider();
                var auth = new AuthInterceptor(provider, "Basic");

                Assert.IsNull(await SendAsync(auth, "http://api.test/"));
                Assert.AreEqual(0, provider.Calls);
                Assert.AreEqual("Basic secret-token", await SendAsync(auth, "https://api.test/"));
                Assert.AreEqual("Basic secret-token", await SendAsync(auth, "http://localhost/"));

                var cleartext = new AuthInterceptor(provider, new AuthInterceptorOptions { Scheme = "Basic", AllowCleartext = true });
                Assert.AreEqual("Basic secret-token", await SendAsync(cleartext, "http://api.test/"));
            });
        }

        [Test]
        public void HttpsToHttpRedirectHop_GetsNoToken()
        {
            AssertAsync.Run(async () =>
            {
                var authorizations = new List<string>();
                var transport = CreateTransport(authorizations, new Dictionary<string, string>
                {
                    ["https://api.test/start"] = "http://api.test/landing"
                });
                var auth = new AuthInterceptor(new CountingTokenProvider());
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[] { new RedirectInterceptor(defaultAllowHttpsToHttpDowngrade: true), auth },
                    transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://api.test/start"));
                var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, authorizations.Count);
                Assert.AreEqual("Bearer secret-token", authorizations[0]);
                Assert.IsNull(authorizations[1], "the cleartext hop carries no credential");
            });
        }

        [Test]
        public void SameOriginHttpRedirect_NoHopGetsTheToken()
        {
            AssertAsync.Run(async () =>
            {
                var authorizations = new List<string>();
                var transport = CreateTransport(authorizations, new Dictionary<string, string>
                {
                    ["http://api.test/start"] = "http://api.test/landing"
                });
                var provider = new CountingTokenProvider();
                var auth = new AuthInterceptor(provider);
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[] { new RedirectInterceptor(), auth }, transport);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("http://api.test/start"));
                var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.AreEqual(2, authorizations.Count);
                Assert.IsNull(authorizations[0]);
                Assert.IsNull(authorizations[1]);
                Assert.AreEqual(0, provider.Calls);
            });
        }
    }
}
