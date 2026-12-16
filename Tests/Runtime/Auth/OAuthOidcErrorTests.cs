using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// Regression tests for #742 (UseOidcDiscovery resolves missing endpoints lazily from the
    /// issuer), #747 (token endpoint errors are a typed <see cref="OAuthException"/> parsed from the
    /// RFC 6749 section 5.2 object; only invalid_grant removes the stored token) and #1389 (a refreshed
    /// ID token is validated and keeps iss/sub/aud, OpenID Connect Core 1.0 section 12.2).
    /// </summary>
    [TestFixture]
    public class OAuthOidcErrorTests
    {
        private const string Key = "provider|client|scope";
        private const string Issuer = "https://id.example.com";
        private const string DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration";
        private const string DiscoveredAuthorize = "https://id.example.com/authorize";
        private const string DiscoveredToken = "https://id.example.com/token";
        private const string ConfiguredToken = "https://auth.example.com/token";

        private static readonly DateTime Now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly long NowSeconds =
            (long)(Now - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

        // --- #742: UseOidcDiscovery ---

        [Test]
        public void Validate_DiscoveryWithIssuer_AcceptsMissingEndpoints()
        {
            Assert.DoesNotThrow(() => DiscoveryConfig().Validate());
        }

        [Test]
        public void Validate_DiscoveryWithoutIssuer_StillRequiresEndpoints()
        {
            var config = DiscoveryConfig();
            config.Issuer = null;

            Assert.Throws<ArgumentNullException>(() => config.Validate());
        }

        [TestCase("http://id.example.com")]
        [TestCase("https://id.example.com?tenant=1")]
        [TestCase("https://user:secret@id.example.com")]
        [TestCase("not a url")]
        public void Validate_DiscoveryIssuerInvalid_IsRejected(string issuer)
        {
            var config = DiscoveryConfig();
            config.Issuer = issuer;

            var ex = Assert.Throws<ArgumentException>(() => config.Validate());
            StringAssert.DoesNotContain("secret", ex.Message);
        }

        [Test]
        public void DiscoveryConfig_FlowsResolveMissingEndpoints_AndFetchTheDocumentOnce()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new DiscoveryIdp("{\"issuer\":\"" + Issuer + "\",\"authorization_endpoint\":\"" +
                                           DiscoveredAuthorize + "\",\"token_endpoint\":\"" + DiscoveredToken + "\"}");
                using var oauth = idp.CreateClient();
                var config = DiscoveryConfig();

                var authorization = await oauth.CreateAuthorizationRequestAsync(config, CancellationToken.None);
                StringAssert.StartsWith(DiscoveredAuthorize + "?", authorization.AuthorizationUri.AbsoluteUri);

                var exchanged = await oauth.ExchangeCodeAsync(new OAuthCodeExchangeRequest
                {
                    Config = config,
                    AuthorizationCode = "code-1",
                    CodeVerifier = authorization.CodeVerifier
                }, CancellationToken.None);
                Assert.AreEqual("access-1", exchanged.AccessToken);

                var refreshed = await oauth.RefreshTokenAsync(
                    new OAuthRefreshRequest { Config = config, RefreshToken = "refresh-1", TokenStoreKey = Key },
                    CancellationToken.None);
                Assert.AreEqual("access-2", refreshed.AccessToken);

                Assert.AreEqual(1, idp.DiscoveryRequests, "the discovery document is fetched once per issuer");
                CollectionAssert.AreEqual(new[] { DiscoveredToken, DiscoveredToken }, idp.TokenRequestUris);
                Assert.IsNull(config.TokenEndpoint, "the caller's config is not changed");
                Assert.IsNull(config.AuthorizationEndpoint, "the caller's config is not changed");
            });
        }

        [Test]
        public void DiscoveryConfig_ConfiguredEndpoint_IsKept()
        {
            AssertAsync.Run(async () =>
            {
                var idp = new DiscoveryIdp("{\"issuer\":\"" + Issuer + "\",\"authorization_endpoint\":\"" +
                                           DiscoveredAuthorize + "\",\"token_endpoint\":\"" + DiscoveredToken + "\"}");
                using var oauth = idp.CreateClient();
                var config = DiscoveryConfig();
                config.TokenEndpoint = new Uri(ConfiguredToken);

                await oauth.ExchangeCodeAsync(
                    new OAuthCodeExchangeRequest { Config = config, AuthorizationCode = "code-1", CodeVerifier = "v" },
                    CancellationToken.None);

                Assert.AreEqual(1, idp.DiscoveryRequests);
                CollectionAssert.AreEqual(new[] { ConfiguredToken }, idp.TokenRequestUris);
            });
        }

        [Test]
        public void DiscoveryConfig_IssuerMismatch_IsRejectedBeforeAnyTokenRequest()
        {
            AssertAsync.Run(async () =>
            {
                // DiscoverAsync accepts the URL's issuer with a terminating "/", but the configured
                // issuer must be identical to the document's.
                var idp = new DiscoveryIdp("{\"issuer\":\"" + Issuer + "/\",\"token_endpoint\":\"" + DiscoveredToken +
                                           "\",\"authorization_endpoint\":\"" + DiscoveredAuthorize + "\"}");
                using var oauth = idp.CreateClient();
                var request = new OAuthCodeExchangeRequest
                {
                    Config = DiscoveryConfig(),
                    AuthorizationCode = "code-1",
                    CodeVerifier = "v"
                };

                await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => oauth.ExchangeCodeAsync(request, CancellationToken.None));
                await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => oauth.ExchangeCodeAsync(request, CancellationToken.None));

                Assert.AreEqual(2, idp.DiscoveryRequests, "a rejected document is not kept");
                Assert.AreEqual(0, idp.TokenRequestUris.Count);
            });
        }

        // --- #747: typed OAuth errors (RFC 6749 section 5.2) ---

        [Test]
        public void Refresh_InvalidGrant_ThrowsTypedErrorAndRemovesStoredToken()
        {
            AssertAsync.Run(async () =>
            {
                var store = await StoreWithExpiredToken(idToken: null);
                using var oauth = CreateClient(HttpStatusCode.BadRequest,
                    "{\"error\":\"invalid_grant\",\"error_description\":\"Grant revoked\",\"error_uri\":\"https://id.example.com/e/1\"}",
                    store);

                var ex = await TestHelpers.AssertThrowsAsync<OAuthException>(
                    () => oauth.GetValidTokenAsync(Key, RefreshRequest(), CancellationToken.None));

                Assert.AreEqual("invalid_grant", ex.Error);
                Assert.AreEqual("Grant revoked", ex.ErrorDescription);
                Assert.AreEqual("https://id.example.com/e/1", ex.ErrorUri);
                Assert.IsTrue(ex.ReauthorizationRequired);
                Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
                Assert.AreEqual(HttpStatusCode.BadRequest, ex.HttpError.StatusCode);
                Assert.IsFalse(ex.HttpError.IsRetryable());
                StringAssert.DoesNotContain("refresh-1", ex.Message);
                StringAssert.DoesNotContain("Grant revoked", ex.Message);
                Assert.IsNull(await store.GetAsync(Key, CancellationToken.None));
            });
        }

        [TestCase(400, "{\"error\":\"invalid_request\",\"error_description\":\"invalid_grant is not the problem\"}", "invalid_request", TestName = "Refresh_InvalidRequestMentioningInvalidGrant_KeepsToken")]
        [TestCase(401, "{\"error\":\"invalid_client\"}", "invalid_client", TestName = "Refresh_InvalidClient401_KeepsToken")]
        [TestCase(400, "invalid_grant", null, TestName = "Refresh_NonJsonBodyMentioningInvalidGrant_KeepsToken")]
        [TestCase(400, "{\"error\":\"INVALID_GRANT\"}", "INVALID_GRANT", TestName = "Refresh_InvalidGrantWrongCase_KeepsToken")]
        [TestCase(400, "{\"error\":\"invalid_grant\\n\"}", null, TestName = "Refresh_ErrorOutsideRfcCharset_KeepsToken")]
        [TestCase(500, "{\"error\":\"invalid_grant\"}", "invalid_grant", TestName = "Refresh_InvalidGrantOn5xx_KeepsToken")]
        public void Refresh_OtherErrorResponses_ThrowTypedErrorAndKeepStoredToken(int status, string body, string expectedError)
        {
            AssertAsync.Run(async () =>
            {
                var store = await StoreWithExpiredToken(idToken: null);
                using var oauth = CreateClient((HttpStatusCode)status, body, store);

                var ex = await TestHelpers.AssertThrowsAsync<OAuthException>(
                    () => oauth.GetValidTokenAsync(Key, RefreshRequest(), CancellationToken.None));

                Assert.AreEqual(expectedError, ex.Error);
                Assert.IsFalse(ex.ReauthorizationRequired);
                Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
                Assert.AreEqual((HttpStatusCode)status, ex.HttpError.StatusCode);
                Assert.AreEqual(status >= 500, ex.HttpError.IsRetryable());
                var stored = await store.GetAsync(Key, CancellationToken.None);
                Assert.IsNotNull(stored, "only invalid_grant removes the stored token");
                Assert.AreEqual("refresh-1", stored.RefreshToken);
            });
        }

        [Test]
        public void Refresh_ErrorParametersOutsideRfcCharset_AreDropped()
        {
            AssertAsync.Run(async () =>
            {
                var store = await StoreWithExpiredToken(idToken: null);
                using var oauth = CreateClient(HttpStatusCode.BadRequest,
                    "{\"error\":\"invalid_scope\",\"error_description\":\"line\\nbreak\",\"error_uri\":\"https://x.example/a b\"}",
                    store);

                var ex = await TestHelpers.AssertThrowsAsync<OAuthException>(
                    () => oauth.GetValidTokenAsync(Key, RefreshRequest(), CancellationToken.None));

                Assert.AreEqual("invalid_scope", ex.Error);
                Assert.IsNull(ex.ErrorDescription);
                Assert.IsNull(ex.ErrorUri);
            });
        }

        [Test]
        public void Refresh_NoRefreshToken_ThrowsTypedReauthorizationError()
        {
            AssertAsync.Run(async () =>
            {
                var store = new InMemoryTokenStore();
                await store.SetAsync(Key, new OAuthToken("stale", Now.AddMinutes(-10)), CancellationToken.None);
                var tokenRequests = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    Interlocked.Increment(ref tokenRequests);
                    return Task.FromResult(Response(req, ctx, HttpStatusCode.OK, "{}"));
                });
                using var oauth = new OAuthClient(
                    new UHttpClient(new UHttpClientOptions { Transport = transport, DisposeTransport = true }), store, () => Now);

                var ex = await TestHelpers.AssertThrowsAsync<OAuthException>(
                    () => oauth.ForceRefreshTokenAsync(Key, RefreshRequest(), null, CancellationToken.None));

                Assert.IsTrue(ex.ReauthorizationRequired);
                Assert.IsNull(ex.Error);
                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                Assert.AreEqual(0, tokenRequests);
            });
        }

        [Test]
        public void Exchange_ErrorResponse_ThrowsTypedErrorAndStoresNothing()
        {
            AssertAsync.Run(async () =>
            {
                var store = new InMemoryTokenStore();
                using var oauth = CreateClient(HttpStatusCode.BadRequest,
                    "{\"error\":\"invalid_grant\",\"error_description\":\"code used\"}", store);

                var ex = await TestHelpers.AssertThrowsAsync<OAuthException>(() => oauth.ExchangeCodeAsync(
                    new OAuthCodeExchangeRequest
                    {
                        Config = Config(),
                        AuthorizationCode = "code-1",
                        CodeVerifier = "v",
                        TokenStoreKey = Key
                    },
                    CancellationToken.None));

                Assert.AreEqual("invalid_grant", ex.Error);
                Assert.AreEqual("code used", ex.ErrorDescription);
                Assert.IsTrue(ex.ReauthorizationRequired);
                Assert.AreEqual(HttpStatusCode.BadRequest, ex.HttpError.StatusCode);
                StringAssert.DoesNotContain("code-1", ex.Message);
                Assert.IsNull(await store.GetAsync(Key, CancellationToken.None));
            });
        }

        [Test]
        public void Refresh_InvalidGrantInsidePipeline_SurfacesTypedError()
        {
            AssertAsync.Run(async () =>
            {
                var store = await StoreWithExpiredToken(idToken: null);
                using var oauth = CreateClient(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}", store);
                var apiRequests = 0;
                var apiTransport = new MockTransport((req, ctx, ct) =>
                {
                    Interlocked.Increment(ref apiRequests);
                    return Task.FromResult(Response(req, ctx, HttpStatusCode.OK, "{}"));
                });
                using var api = new UHttpClient(new UHttpClientOptions
                {
                    Transport = apiTransport,
                    DisposeTransport = true,
                    Interceptors = new List<IHttpInterceptor>
                    {
                        new AuthInterceptor(new OAuthTokenProvider(oauth, Key, RefreshRequest()))
                    }
                });

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(
                    () => api.Get("https://api.example.com/data").SendBufferedAsync(CancellationToken.None).AsTask());

                Assert.IsInstanceOf<OAuthException>(ex, "the typed error crosses the pipeline unwrapped");
                Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
                Assert.IsTrue(((OAuthException)ex).ReauthorizationRequired);
                Assert.AreEqual(0, apiRequests);
            });
        }

        // --- #1389: refreshed ID token (OpenID Connect Core 1.0 section 12.2) ---

        [Test]
        public void Refresh_ValidIdToken_IsStored()
        {
            AssertAsync.Run(async () =>
            {
                var refreshedIdToken = IdToken("\"iss\":\"" + Issuer + "\",\"sub\":\"user-1\",\"aud\":\"client-1\"," +
                                               "\"exp\":" + (NowSeconds + 3600) + ",\"iat\":" + NowSeconds +
                                               ",\"auth_time\":" + (NowSeconds - 7200));
                var store = await StoreWithExpiredToken(OriginalIdToken());
                using var oauth = CreateClient(HttpStatusCode.OK, RefreshResponse(refreshedIdToken), store);

                var token = await oauth.GetValidTokenAsync(Key, RefreshRequest(Issuer), CancellationToken.None);

                Assert.AreEqual(refreshedIdToken, token.IdToken);
                Assert.AreEqual(refreshedIdToken, (await store.GetAsync(Key, CancellationToken.None)).IdToken);
            });
        }

        [TestCase("\"iss\":\"https://other.example.com\",\"sub\":\"user-1\",\"aud\":\"client-1\",\"exp\":FUTURE", "iss", TestName = "Refresh_IdTokenIssuerChanged_IsRejected")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-2\",\"aud\":\"client-1\",\"exp\":FUTURE", "sub", TestName = "Refresh_IdTokenSubjectChanged_IsRejected")]
        [TestCase("\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"exp\":FUTURE", "sub", TestName = "Refresh_IdTokenSubjectMissing_IsRejected")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-1\",\"aud\":[\"client-1\",\"other\"],\"exp\":FUTURE", "aud", TestName = "Refresh_IdTokenAudienceChanged_IsRejected")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-1\",\"aud\":\"client-1\",\"exp\":PAST", "expired", TestName = "Refresh_IdTokenExpired_IsRejected")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-1\",\"aud\":\"client-1\",\"exp\":FUTURE,\"nonce\":\"n-2\"", "nonce", TestName = "Refresh_IdTokenNonceChanged_IsRejected")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-1\",\"aud\":\"client-1\",\"exp\":FUTURE,\"auth_time\":1", "auth_time", TestName = "Refresh_IdTokenAuthTimeChanged_IsRejected")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-1\",\"aud\":\"client-1\",\"exp\":FUTURE,\"iat\":1", "iat", TestName = "Refresh_IdTokenOlderIat_IsRejected")]
        public void Refresh_InvalidIdToken_IsRejectedAndStoredTokenKept(string claims, string expectedInMessage)
        {
            AssertAsync.Run(async () =>
            {
                var store = await StoreWithExpiredToken(OriginalIdToken());
                var before = await store.GetAsync(Key, CancellationToken.None);
                using var oauth = CreateClient(HttpStatusCode.OK, RefreshResponse(IdToken(Expand(claims))), store);

                // No configured issuer: the base check accepts any iss, so the comparison with the
                // stored ID token is what rejects a changed one.
                var ex = await TestHelpers.AssertThrowsAsync<OAuthException>(
                    () => oauth.GetValidTokenAsync(Key, RefreshRequest(), CancellationToken.None));

                StringAssert.StartsWith("id_token", ex.Message);
                StringAssert.Contains(expectedInMessage, ex.Message);
                Assert.IsFalse(ex.ReauthorizationRequired);
                Assert.AreSame(before, await store.GetAsync(Key, CancellationToken.None), "the stored token is unchanged");
            });
        }

        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-9\",\"aud\":\"client-1\",\"exp\":FUTURE", true, TestName = "Refresh_NoStoredIdToken_ValidIdTokenIsStored")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-9\",\"aud\":\"client-1\",\"exp\":PAST", false, TestName = "Refresh_NoStoredIdToken_ExpiredIdTokenIsRejected")]
        [TestCase("\"iss\":\"https://other.example.com\",\"sub\":\"user-9\",\"aud\":\"client-1\",\"exp\":FUTURE", false, TestName = "Refresh_NoStoredIdToken_ConfiguredIssuerIsEnforced")]
        [TestCase("\"iss\":\"https://id.example.com\",\"sub\":\"user-9\",\"aud\":\"client-2\",\"exp\":FUTURE", false, TestName = "Refresh_NoStoredIdToken_AudienceIsEnforced")]
        public void Refresh_WithoutStoredIdToken_AppliesBaseChecks(string claims, bool accepted)
        {
            AssertAsync.Run(async () =>
            {
                var idToken = IdToken(Expand(claims));
                var store = await StoreWithExpiredToken(idToken: null);
                var before = await store.GetAsync(Key, CancellationToken.None);
                using var oauth = CreateClient(HttpStatusCode.OK, RefreshResponse(idToken), store);

                if (accepted)
                {
                    var token = await oauth.GetValidTokenAsync(Key, RefreshRequest(Issuer), CancellationToken.None);
                    Assert.AreEqual(idToken, (await store.GetAsync(Key, CancellationToken.None)).IdToken);
                    Assert.AreEqual("fresh", token.AccessToken);
                    return;
                }

                await TestHelpers.AssertThrowsAsync<OAuthException>(
                    () => oauth.GetValidTokenAsync(Key, RefreshRequest(Issuer), CancellationToken.None));
                Assert.AreSame(before, await store.GetAsync(Key, CancellationToken.None));
            });
        }

        [Test]
        public void Refresh_WithoutIdToken_KeepsStoredIdTokenForTheNextComparison()
        {
            AssertAsync.Run(async () =>
            {
                var original = OriginalIdToken();
                var store = await StoreWithExpiredToken(original);
                var bodies = new Queue<string>(new[]
                {
                    "{\"access_token\":\"fresh\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"refresh-2\"}",
                    RefreshResponse(IdToken(Expand(
                        "\"iss\":\"https://id.example.com\",\"sub\":\"user-2\",\"aud\":\"client-1\",\"exp\":FUTURE")))
                });
                var transport = new MockTransport((req, ctx, ct) =>
                    Task.FromResult(Response(req, ctx, HttpStatusCode.OK, bodies.Dequeue())));
                using var oauth = new OAuthClient(
                    new UHttpClient(new UHttpClientOptions { Transport = transport, DisposeTransport = true }),
                    store,
                    () => Now);

                // OpenID Connect Core 1.0 section 12.2: this response carries no id_token.
                var first = await oauth.ForceRefreshTokenAsync(Key, RefreshRequest(), null, CancellationToken.None);
                Assert.AreEqual(original, first.IdToken);
                Assert.AreEqual("refresh-2", first.RefreshToken);
                var afterFirst = await store.GetAsync(Key, CancellationToken.None);
                Assert.AreEqual(original, afterFirst.IdToken);

                // The next ID token names another subject: still compared with the original one.
                var ex = await TestHelpers.AssertThrowsAsync<OAuthException>(
                    () => oauth.ForceRefreshTokenAsync(Key, RefreshRequest(), null, CancellationToken.None));

                StringAssert.Contains("sub", ex.Message);
                Assert.AreSame(afterFirst, await store.GetAsync(Key, CancellationToken.None), "the stored token is unchanged");
                Assert.AreEqual(0, bodies.Count);
            });
        }

        // --- helpers ---

        private static string OriginalIdToken()
        {
            return IdToken("\"iss\":\"" + Issuer + "\",\"sub\":\"user-1\",\"aud\":\"client-1\",\"exp\":" +
                           (NowSeconds - 60) + ",\"iat\":" + (NowSeconds - 7200) + ",\"auth_time\":" +
                           (NowSeconds - 7200) + ",\"nonce\":\"n-1\"");
        }

        private static string IdToken(string claims)
        {
            return OAuthClientHardeningTests.Jwt("{" + claims + "}");
        }

        private static string Expand(string claims)
        {
            return claims
                .Replace("FUTURE", (NowSeconds + 3600).ToString(CultureInfo.InvariantCulture))
                .Replace("PAST", (NowSeconds - 3600).ToString(CultureInfo.InvariantCulture));
        }

        private static string RefreshResponse(string idToken)
        {
            return "{\"access_token\":\"fresh\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"id_token\":\"" + idToken + "\"}";
        }

        private static async Task<InMemoryTokenStore> StoreWithExpiredToken(string idToken)
        {
            var store = new InMemoryTokenStore();
            await store.SetAsync(
                Key,
                new OAuthToken("stale", Now.AddMinutes(-10), "refresh-1", "Bearer", idToken),
                CancellationToken.None);
            return store;
        }

        private static OAuthClient CreateClient(HttpStatusCode status, string body, ITokenStore store)
        {
            var transport = new MockTransport((req, ctx, ct) => Task.FromResult(Response(req, ctx, status, body)));
            return new OAuthClient(
                new UHttpClient(new UHttpClientOptions { Transport = transport, DisposeTransport = true }),
                store,
                () => Now);
        }

        private static UHttpResponse Response(UHttpRequest request, RequestContext context, HttpStatusCode status, string body)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "application/json");
            return new UHttpResponse(status, headers, Encoding.UTF8.GetBytes(body), context.Elapsed, request);
        }

        private static OAuthConfig Config(string issuer = null)
        {
            return new OAuthConfig
            {
                ClientId = "client-1",
                AuthorizationEndpoint = new Uri("https://auth.example.com/authorize"),
                TokenEndpoint = new Uri(ConfiguredToken),
                RedirectUri = new Uri("myapp://oauth/callback"),
                Scopes = new[] { "openid", "profile" },
                Issuer = issuer
            };
        }

        private static OAuthRefreshRequest RefreshRequest(string issuer = null)
        {
            return new OAuthRefreshRequest { Config = Config(issuer), Scope = "openid profile" };
        }

        // Endpoints left to discovery; "profile" only, so the code exchange needs no ID token.
        private static OAuthConfig DiscoveryConfig()
        {
            return new OAuthConfig
            {
                ClientId = "client-1",
                RedirectUri = new Uri("myapp://oauth/callback"),
                Scopes = new[] { "profile" },
                UseOidcDiscovery = true,
                Issuer = Issuer
            };
        }

        // Serves the discovery document and numbered token responses; records what was requested.
        private sealed class DiscoveryIdp
        {
            private readonly string _document;
            private readonly object _gate = new object();
            private int _discoveryRequests;
            private int _tokenResponses;

            public DiscoveryIdp(string document)
            {
                _document = document;
            }

            public int DiscoveryRequests => Volatile.Read(ref _discoveryRequests);

            public List<string> TokenRequestUris { get; } = new List<string>();

            public OAuthClient CreateClient()
            {
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    if (req.Uri.AbsoluteUri == DiscoveryUrl)
                    {
                        Interlocked.Increment(ref _discoveryRequests);
                        return Task.FromResult(Response(req, ctx, HttpStatusCode.OK, _document));
                    }

                    int n;
                    lock (_gate)
                    {
                        TokenRequestUris.Add(req.Uri.AbsoluteUri);
                        n = ++_tokenResponses;
                    }

                    return Task.FromResult(Response(req, ctx, HttpStatusCode.OK,
                        "{\"access_token\":\"access-" + n + "\",\"refresh_token\":\"refresh-" + n +
                        "\",\"token_type\":\"Bearer\",\"expires_in\":3600}"));
                });

                return new OAuthClient(
                    new UHttpClient(new UHttpClientOptions { Transport = transport, DisposeTransport = true }),
                    utcNow: () => Now);
            }
        }
    }
}
