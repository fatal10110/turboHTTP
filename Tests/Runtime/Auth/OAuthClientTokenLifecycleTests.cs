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
    /// Token lifecycle of <see cref="OAuthClient"/>: a token whose response has arrived is persisted
    /// even when the operation is cancelled (#748); the default store is reachable, receives the
    /// exchanged token and is cleared with the client (#749); an expired token that cannot be
    /// refreshed is not handed out (#750); the caller's refresh request is never modified and is
    /// read before the first await (#751).
    /// </summary>
    [TestFixture]
    public class OAuthClientTokenLifecycleTests
    {
        private const string Key = "client-1|https://auth.example.com/token|profile";
        private const string ApiOrigin = "https://api.example.com";
        private static readonly DateTime Now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // #748: Dispose cancels the refresh after the token response arrived; the rotated refresh
        // token still reaches a store that honours cancellation.
        [Test]
        public void Refresh_DisposeAfterTokenResponse_RotatedTokenIsStored()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new HoldingTokenStore();
                await store.Inner.SetAsync(Key, new OAuthToken("stale", Now.AddMinutes(-10), "refresh-A"), CancellationToken.None);
                var oauth = idp.CreateClient(store);

                var refresh = oauth.GetValidTokenAsync(Key, NewRefreshRequest(), CancellationToken.None);
                await store.SetEntered;
                oauth.Dispose();
                store.ReleaseSet();

                var token = await refresh;
                Assert.AreEqual("access-for-refresh-A", token.AccessToken);
                var stored = await store.Inner.GetAsync(Key, CancellationToken.None);
                Assert.IsNotNull(stored, "the refreshed token must be stored");
                Assert.AreEqual("refresh-A-next", stored.RefreshToken);
            });
        }

        // #748: the invalid_grant removal is not cancelled by Dispose either.
        [Test]
        public void Refresh_InvalidGrant_DisposeAfterResponse_StillRemovesToken()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint { RejectRefresh = true };
                var store = new HoldingTokenStore();
                await store.Inner.SetAsync(Key, new OAuthToken("stale", Now.AddMinutes(-10), "refresh-A"), CancellationToken.None);
                var oauth = idp.CreateClient(store);

                var refresh = oauth.GetValidTokenAsync(Key, NewRefreshRequest(), CancellationToken.None);
                await store.RemoveEntered;
                oauth.Dispose();
                store.ReleaseRemove();

                await TestHelpers.AssertThrowsAsync<InvalidOperationException>(() => refresh);
                Assert.IsNull(await store.Inner.GetAsync(Key, CancellationToken.None));
            });
        }

        // #748/#749: the caller cancels after the code-exchange response arrived; the token is stored.
        [Test]
        public void ExchangeCode_CancelledAfterResponse_TokenIsStored()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new HoldingTokenStore();
                using var oauth = idp.CreateClient(store);
                using var cts = new CancellationTokenSource();

                var exchange = oauth.ExchangeCodeAsync(NewExchangeRequest(Key), cts.Token);
                Assert.AreSame(store.SetEntered, await Task.WhenAny(store.SetEntered, exchange),
                    "the exchanged token must be written to the store");
                cts.Cancel();
                store.ReleaseSet();

                var token = await exchange;
                var stored = await store.Inner.GetAsync(Key, CancellationToken.None);
                Assert.IsNotNull(stored, "the exchanged token must be stored");
                Assert.AreEqual(token.AccessToken, stored.AccessToken);
            });
        }

        // #749: with the default store, an exchanged token is found by the token provider.
        [Test]
        public void ExchangeCode_DefaultStoreWithKey_TokenProviderReturnsIt()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                using var oauth = idp.CreateClient(store: null);

                var token = await oauth.ExchangeCodeAsync(NewExchangeRequest(Key), CancellationToken.None);

                Assert.AreEqual("access-code", token.AccessToken);
                Assert.AreSame(token, await oauth.TokenStore.GetAsync(Key, CancellationToken.None));
                Assert.AreEqual("access-code", await new OAuthTokenProvider(oauth, Key).GetTokenAsync());
            });
        }

        [Test]
        public void ExchangeCode_WithoutKey_StoresNothing()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                using var oauth = idp.CreateClient(store: null);

                await oauth.ExchangeCodeAsync(NewExchangeRequest(null), CancellationToken.None);

                Assert.IsNull(await oauth.TokenStore.GetAsync(Key, CancellationToken.None));
            });
        }

        // #749: the default store is cleared with the client; a caller's store is left alone.
        [Test]
        public void Dispose_ClearsDefaultStore_KeepsCallerStore()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var token = new OAuthToken("a", Now.AddHours(1), "r");

                var owning = idp.CreateClient(store: null);
                var defaultStore = owning.TokenStore;
                Assert.IsInstanceOf<InMemoryTokenStore>(defaultStore);
                await defaultStore.SetAsync(Key, token, CancellationToken.None);
                owning.Dispose();
                Assert.IsNull(await defaultStore.GetAsync(Key, CancellationToken.None));

                var callerStore = new InMemoryTokenStore();
                var borrowing = idp.CreateClient(callerStore);
                Assert.AreSame(callerStore, borrowing.TokenStore);
                await callerStore.SetAsync(Key, token, CancellationToken.None);
                borrowing.Dispose();
                Assert.AreSame(token, await callerStore.GetAsync(Key, CancellationToken.None));
            });
        }

        // #750: an expired token without a refresh token is not returned.
        [Test]
        public void GetValidToken_ExpiredWithoutRefreshToken_ReturnsNull()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new InMemoryTokenStore();
                await store.SetAsync(Key, new OAuthToken("stale", Now.AddMinutes(-10)), CancellationToken.None);
                using var oauth = idp.CreateClient(store);

                Assert.IsNull(await oauth.GetValidTokenAsync(Key, NewRefreshRequest(), CancellationToken.None));
                Assert.AreEqual(0, idp.RefreshTokensSeen.Count);
            });
        }

        // #750: an expired token without a refresh request is not returned.
        [Test]
        public void GetValidToken_ExpiredWithoutRefreshRequest_ReturnsNull()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new InMemoryTokenStore();
                await store.SetAsync(Key, new OAuthToken("stale", Now.AddMinutes(-10), "refresh-A"), CancellationToken.None);
                using var oauth = idp.CreateClient(store);

                Assert.IsNull(await oauth.GetValidTokenAsync(Key, null, CancellationToken.None));
            });
        }

        // #750: within the refresh skew but not yet expired, an unrefreshable token is still valid.
        [Test]
        public void GetValidToken_WithinSkewNotRefreshable_ReturnsToken()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new InMemoryTokenStore();
                var token = new OAuthToken("soon", Now.AddSeconds(30));
                await store.SetAsync(Key, token, CancellationToken.None);
                using var oauth = idp.CreateClient(store);

                Assert.IsTrue(oauth.IsTokenExpired(token), "inside the 1 minute default skew");
                Assert.AreSame(token, await oauth.GetValidTokenAsync(Key, null, CancellationToken.None));
            });
        }

        // #750: the interceptor does not send an expired access token it cannot refresh.
        [Test]
        public void Interceptor_ExpiredUnrefreshableToken_SendsNoAuthorization()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new InMemoryTokenStore();
                await store.SetAsync(Key, new OAuthToken("stale", Now.AddMinutes(-10)), CancellationToken.None);
                using var oauth = idp.CreateClient(store);

                var authorizations = new List<string>();
                var options = new AuthInterceptorOptions();
                options.AllowedOrigins.Add(new Uri(ApiOrigin));
                using var api = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport((req, ctx, ct) =>
                    {
                        lock (authorizations)
                            authorizations.Add(req.Headers.Get("Authorization"));
                        return Task.FromResult(new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(),
                            Encoding.UTF8.GetBytes("ok"), ctx.Elapsed, req));
                    }),
                    DisposeTransport = true,
                    Interceptors = new List<IHttpInterceptor>
                    {
                        new AuthInterceptor(new OAuthTokenProvider(oauth, Key), options)
                    }
                });

                using var response = await api.Get(ApiOrigin + "/me").SendBufferedAsync();

                Assert.AreEqual(1, authorizations.Count);
                Assert.IsNull(authorizations[0], "an expired access token must not be sent");
            });
        }

        // #751: two users refresh concurrently with one shared request object; each presents its own
        // refresh token, stores under its own key, and the shared object is not modified.
        [Test]
        public void GetValidToken_ConcurrentUsersSharedRequest_EachUsesOwnRefreshToken()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new InMemoryTokenStore();
                await store.SetAsync("userA", new OAuthToken("stale-A", Now.AddMinutes(-10), "refresh-A"), CancellationToken.None);
                await store.SetAsync("userB", new OAuthToken("stale-B", Now.AddMinutes(-10), "refresh-B"), CancellationToken.None);
                using var oauth = idp.CreateClient(store);
                var shared = NewRefreshRequest();
                var config = shared.Config;

                var bothArrived = idp.Hold(2);
                var a = oauth.GetValidTokenAsync("userA", shared, CancellationToken.None);
                var b = oauth.GetValidTokenAsync("userB", shared, CancellationToken.None);
                await bothArrived;
                idp.Release();
                var tokenA = await a;
                var tokenB = await b;

                Assert.AreEqual("access-for-refresh-A", tokenA.AccessToken);
                Assert.AreEqual("access-for-refresh-B", tokenB.AccessToken);
                Assert.AreEqual("refresh-A-next", (await store.GetAsync("userA", CancellationToken.None)).RefreshToken);
                Assert.AreEqual("refresh-B-next", (await store.GetAsync("userB", CancellationToken.None)).RefreshToken);
                CollectionAssert.AreEquivalent(new[] { "refresh-A", "refresh-B" }, idp.RefreshTokensSeen);

                Assert.IsNull(shared.RefreshToken, "the shared request must not be modified");
                Assert.IsNull(shared.TokenStoreKey, "the shared request must not be modified");
                Assert.AreEqual("profile", shared.Scope);
                Assert.AreSame(config, shared.Config);
            });
        }

        // #751: RefreshTokenAsync reads the request before its first await, so a caller reusing the
        // object for another user while the refresh runs does not redirect it.
        [Test]
        public void RefreshToken_RequestMutatedWhileInFlight_UsesSnapshot()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new TokenEndpoint();
                var store = new InMemoryTokenStore();
                using var oauth = idp.CreateClient(store);
                var request = NewRefreshRequest();
                request.RefreshToken = "refresh-A";
                request.TokenStoreKey = "userA";

                var arrived = idp.Hold(1);
                var refresh = oauth.RefreshTokenAsync(request, CancellationToken.None);
                await arrived;
                request.RefreshToken = "refresh-B";
                request.TokenStoreKey = "userB";
                idp.Release();
                var token = await refresh;

                Assert.AreEqual("access-for-refresh-A", token.AccessToken);
                CollectionAssert.AreEqual(new[] { "refresh-A" }, idp.RefreshTokensSeen);
                Assert.AreSame(token, await store.GetAsync("userA", CancellationToken.None));
                Assert.IsNull(await store.GetAsync("userB", CancellationToken.None));
            });
        }

        private static OAuthConfig NewConfig()
        {
            return new OAuthConfig
            {
                ClientId = "client-1",
                AuthorizationEndpoint = new Uri("https://auth.example.com/authorize"),
                TokenEndpoint = new Uri("https://auth.example.com/token"),
                RedirectUri = new Uri("myapp://oauth/callback"),
                Scopes = new[] { "profile" },
                UsePkce = true
            };
        }

        private static OAuthRefreshRequest NewRefreshRequest()
        {
            return new OAuthRefreshRequest { Config = NewConfig(), Scope = "profile" };
        }

        private static OAuthCodeExchangeRequest NewExchangeRequest(string tokenStoreKey)
        {
            return new OAuthCodeExchangeRequest
            {
                Config = NewConfig(),
                AuthorizationCode = "code-1",
                CodeVerifier = PkceUtility.GenerateCodeVerifier(),
                TokenStoreKey = tokenStoreKey
            };
        }

        // Token endpoint: a code grant answers access-code/refresh-code; a refresh grant answers
        // access-for-<refresh token>/<refresh token>-next (or invalid_grant), optionally held until
        // the test releases it.
        private sealed class TokenEndpoint
        {
            private readonly object _gate = new object();
            private readonly List<string> _refreshTokens = new List<string>();
            private TaskCompletionSource<bool> _release;
            private TaskCompletionSource<bool> _arrived;
            private int _expected;
            private int _held;

            public bool RejectRefresh { get; set; }

            public IReadOnlyList<string> RefreshTokensSeen
            {
                get
                {
                    lock (_gate)
                        return _refreshTokens.ToArray();
                }
            }

            public OAuthClient CreateClient(ITokenStore store)
            {
                // The OAuthClient does not own a client it is given; the mock transport holds no resources.
                var client = new UHttpClient(new UHttpClientOptions
                {
                    Transport = new MockTransport(Handle),
                    DisposeTransport = true
                });
                return new OAuthClient(client, store, utcNow: () => Now);
            }

            // Holds the next token requests; the returned task completes once <paramref name="count"/> arrived.
            public Task Hold(int count)
            {
                lock (_gate)
                {
                    _expected = count;
                    _held = 0;
                    _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return _arrived.Task;
                }
            }

            public void Release()
            {
                lock (_gate)
                    _release?.TrySetResult(true);
            }

            private async Task<UHttpResponse> Handle(UHttpRequest req, RequestContext ctx, CancellationToken ct)
            {
                var form = ParseForm(req.GetBodyAsString());
                Task release = null;
                lock (_gate)
                {
                    if (form.TryGetValue("refresh_token", out var presented))
                        _refreshTokens.Add(presented);
                    if (_release != null)
                    {
                        release = _release.Task;
                        if (++_held == _expected)
                            _arrived.TrySetResult(true);
                    }
                }

                if (release != null)
                    await release.ConfigureAwait(false);

                var headers = new HttpHeaders();
                headers.Set("Content-Type", "application/json");
                string body;
                var status = HttpStatusCode.OK;
                if (form["grant_type"] == "authorization_code")
                {
                    body = "{\"access_token\":\"access-code\",\"refresh_token\":\"refresh-code\",\"token_type\":\"Bearer\",\"expires_in\":3600}";
                }
                else if (RejectRefresh)
                {
                    status = HttpStatusCode.BadRequest;
                    body = "{\"error\":\"invalid_grant\"}";
                }
                else
                {
                    var refresh = form["refresh_token"];
                    body = "{\"access_token\":\"access-for-" + refresh + "\",\"refresh_token\":\"" + refresh +
                           "-next\",\"token_type\":\"Bearer\",\"expires_in\":3600}";
                }

                return new UHttpResponse(status, headers, Encoding.UTF8.GetBytes(body), ctx.Elapsed, req);
            }

            private static Dictionary<string, string> ParseForm(string body)
            {
                var form = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var pair in (body ?? string.Empty).Split('&'))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0)
                        form[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1));
                }

                return form;
            }
        }

        // A store that honours cancellation the way a persistent store would: SetAsync and RemoveAsync
        // wait until the test releases them, then observe the token they were given.
        private sealed class HoldingTokenStore : ITokenStore
        {
            private readonly TaskCompletionSource<bool> _setEntered = NewSignal();
            private readonly TaskCompletionSource<bool> _setRelease = NewSignal();
            private readonly TaskCompletionSource<bool> _removeEntered = NewSignal();
            private readonly TaskCompletionSource<bool> _removeRelease = NewSignal();

            public InMemoryTokenStore Inner { get; } = new InMemoryTokenStore();
            public Task SetEntered => _setEntered.Task;
            public Task RemoveEntered => _removeEntered.Task;

            public void ReleaseSet() => _setRelease.TrySetResult(true);
            public void ReleaseRemove() => _removeRelease.TrySetResult(true);

            public Task<OAuthToken> GetAsync(string key, CancellationToken ct) => Inner.GetAsync(key, ct);

            public async Task SetAsync(string key, OAuthToken token, CancellationToken ct)
            {
                _setEntered.TrySetResult(true);
                await _setRelease.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                await Inner.SetAsync(key, token, ct).ConfigureAwait(false);
            }

            public async Task RemoveAsync(string key, CancellationToken ct)
            {
                _removeEntered.TrySetResult(true);
                await _removeRelease.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                await Inner.RemoveAsync(key, ct).ConfigureAwait(false);
            }

            private static TaskCompletionSource<bool> NewSignal()
            {
                return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }
}
