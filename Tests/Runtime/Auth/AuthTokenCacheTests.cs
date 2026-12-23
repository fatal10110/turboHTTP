using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Auth
{
    /// <summary>
    /// #756: the auth types keep the completed task and the header value of an unchanged token, and drop them
    /// with the token.
    /// </summary>
    [TestFixture]
    public class AuthTokenCacheTests
    {
        private const string Key = "user-1";
        private static readonly DateTime Now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [TestCase("token-1")]
        [TestCase(null)]
        public void StaticTokenProvider_ReturnsOneCompletedTask(string token)
        {
            AssertAsync.Run(async () =>
            {
                var provider = new StaticTokenProvider(token);

                var first = provider.GetTokenAsync();

                Assert.AreEqual(TaskStatus.RanToCompletion, first.Status);
                Assert.AreSame(first, provider.GetTokenAsync());
                Assert.AreEqual(token, await first);
            });
        }

        [Test]
        public void OAuthTokenProvider_FollowsTheStore()
        {
            AssertAsync.Run(async () =>
            {
                var store = new InMemoryTokenStore();
                var provider = new OAuthTokenProvider(CreateOAuthClient(store), Key);
                Assert.IsNull(await provider.GetTokenAsync());

                await store.SetAsync(Key, Token("access-1"), CancellationToken.None);
                var first = provider.GetTokenAsync();
                Assert.AreSame(first, provider.GetTokenAsync());
                Assert.AreEqual("access-1", await first);

                await store.SetAsync(Key, Token("access-2"), CancellationToken.None);
                Assert.AreEqual("access-2", await provider.GetTokenAsync());

                await store.RemoveAsync(Key, CancellationToken.None);
                Assert.IsNull(await provider.GetTokenAsync());

                await store.SetAsync(Key, Token("access-3"), CancellationToken.None);
                Assert.AreEqual("access-3", await provider.GetTokenAsync());
                store.Clear();
                Assert.IsNull(await provider.GetTokenAsync());
            });
        }

        // The store is asked first; the refresh is built from the template only after the token turned out expired.
        [Test]
        public void OAuthTokenProvider_ReadsTheTemplate_OnlyAfterTheStoreReturnedAnExpiredToken()
        {
            AssertAsync.Run(async () =>
            {
                var template = new OAuthRefreshRequest
                {
                    Config = new OAuthConfig
                    {
                        ClientId = "client",
                        AuthorizationEndpoint = new Uri("https://auth.test/authorize"),
                        TokenEndpoint = new Uri("https://auth.test/token"),
                        RedirectUri = new Uri("https://app.test/callback"),
                        Scopes = new[] { "profile" }
                    },
                    Scope = "before-the-read"
                };
                var store = new ObservedTokenStore();
                await store.SetAsync(
                    Key, new OAuthToken("access-1", Now.AddMinutes(-1), "refresh-1"), CancellationToken.None);
                store.OnRead = () => template.Scope = "after-the-read";
                var forms = new List<string>();
                var transport = new MockTransport((request, context, ct) =>
                {
                    forms.Add(request.GetBodyAsString());
                    var headers = new HttpHeaders();
                    headers.Set("Content-Type", "application/json");
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK,
                        headers,
                        Encoding.UTF8.GetBytes("{\"access_token\":\"access-2\",\"token_type\":\"Bearer\",\"expires_in\":3600}"),
                        context.Elapsed,
                        request));
                });
                var provider = new OAuthTokenProvider(CreateOAuthClient(store, transport), Key, template);

                Assert.AreEqual("access-2", await provider.GetTokenAsync());

                Assert.AreEqual(1, forms.Count);
                StringAssert.Contains("scope=after-the-read", forms[0]);
                Assert.AreEqual("access-2", await provider.GetTokenAsync());
                Assert.AreEqual(1, forms.Count, "the refreshed token is served from the store");
            });
        }

        // The failure stays in the returned task, with the status an async method gives it.
        [Test]
        public void OAuthTokenProvider_FailedLookup_IsReportedByTheTask()
        {
            AssertAsync.Run(async () =>
            {
                var store = new InMemoryTokenStore();
                await store.SetAsync(Key, Token("access-1"), CancellationToken.None);
                var oauth = CreateOAuthClient(store);
                var provider = new OAuthTokenProvider(oauth, Key);
                Assert.AreEqual("access-1", await provider.GetTokenAsync());

                Assert.AreEqual(TaskStatus.Canceled, provider.GetTokenAsync(new CancellationToken(true)).Status);

                oauth.Dispose();
                var afterDispose = provider.GetTokenAsync();
                Assert.AreEqual(TaskStatus.Faulted, afterDispose.Status);
                Assert.IsInstanceOf<ObjectDisposedException>(afterDispose.Exception.InnerException);
            });
        }

        [Test]
        public void AuthInterceptor_ReusesTheHeaderValue_UntilTheTokenChanges()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new SettableTokenProvider { Token = "token-1" };
                var bearer = new AuthInterceptor(provider);
                var other = new AuthInterceptor(provider, "Token");

                var first = await SendAsync(bearer);
                Assert.AreEqual("Bearer token-1", first);
                Assert.AreSame(first, await SendAsync(bearer));
                Assert.AreEqual("Token token-1", await SendAsync(other));

                // An equal token in another string instance is the same token.
                provider.Token = new string("token-1".ToCharArray());
                Assert.AreSame(first, await SendAsync(bearer));

                provider.Token = "token-2";
                Assert.AreEqual("Bearer token-2", await SendAsync(bearer));
                Assert.AreEqual("Token token-2", await SendAsync(other));
            });
        }

        [TestCase(null)]
        [TestCase("")]
        public void AuthInterceptor_NoTokenAnyMore_DropsTheHeaderValue(string noToken)
        {
            AssertAsync.Run(async () =>
            {
                var provider = new SettableTokenProvider { Token = "token-1" };
                var auth = new AuthInterceptor(provider);
                var first = await SendAsync(auth);

                provider.Token = noToken;
                Assert.IsNull(await SendAsync(auth));

                provider.Token = "token-1";
                var again = await SendAsync(auth);
                Assert.AreEqual("Bearer token-1", again);
                Assert.AreNotSame(first, again, "the value must go when its token goes");
            });
        }

        [Test]
        public void AuthInterceptor_RejectedToken_DropsTheHeaderValue_AlsoWhenTheReplacementFails()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new SettableTokenProvider
                {
                    Token = "token-1",
                    InvalidateError = new InvalidOperationException("no replacement")
                };
                var auth = new AuthInterceptor(provider, new AuthInterceptorOptions { RetryOnUnauthorized = true });
                var first = await SendAsync(auth);
                Assert.AreSame(first, await SendAsync(auth));

                Exception thrown = null;
                try
                {
                    await SendAsync(auth, HttpStatusCode.Unauthorized);
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.IsNotNull(thrown);
                StringAssert.DoesNotContain("token-1", thrown.ToString());
                var again = await SendAsync(auth);
                Assert.AreEqual("Bearer token-1", again);
                Assert.AreNotSame(first, again, "a rejected token's value must not be kept");
            });
        }

        private static OAuthToken Token(string accessToken)
        {
            return new OAuthToken(accessToken, Now.AddHours(1), "refresh-1");
        }

        private static OAuthClient CreateOAuthClient(ITokenStore store, MockTransport transport = null)
        {
            var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = transport ?? new MockTransport(),
                DisposeTransport = true
            });
            return new OAuthClient(client, store, utcNow: () => Now);
        }

        // Sends one request and returns the Authorization value of the last attempt.
        private static async Task<string> SendAsync(AuthInterceptor auth, HttpStatusCode status = HttpStatusCode.OK)
        {
            var sent = new List<string>();
            var transport = new MockTransport((request, context, ct) =>
            {
                sent.Add(request.Headers.Get("Authorization"));
                return Task.FromResult(new UHttpResponse(
                    status, new HttpHeaders(), Array.Empty<byte>(), context.Elapsed, request));
            });
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://a.test/"));
            using var response = await new TestInterceptorPipeline(new IHttpInterceptor[] { auth }, transport)
                .ExecuteAsync(request, new RequestContext(request));
            return sent[sent.Count - 1];
        }

        private sealed class ObservedTokenStore : ITokenStore
        {
            private readonly InMemoryTokenStore _inner = new InMemoryTokenStore();

            public Action OnRead { get; set; }

            public Task<OAuthToken> GetAsync(string key, CancellationToken ct)
            {
                OnRead?.Invoke();
                return _inner.GetAsync(key, ct);
            }

            public Task SetAsync(string key, OAuthToken token, CancellationToken ct) => _inner.SetAsync(key, token, ct);

            public Task RemoveAsync(string key, CancellationToken ct) => _inner.RemoveAsync(key, ct);
        }

        private sealed class SettableTokenProvider : IAuthTokenProvider, IAuthTokenInvalidator
        {
            public string Token { get; set; }
            public Exception InvalidateError { get; set; }

            public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
            {
                return Task.FromResult(Token);
            }

            public Task<string> InvalidateTokenAsync(string rejectedToken, CancellationToken cancellationToken = default)
            {
                return Task.FromException<string>(InvalidateError);
            }
        }
    }
}
