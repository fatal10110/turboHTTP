using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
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
    /// Token and discovery requests never follow redirects (#752), ID token claims are validated
    /// (#754), and the discovery issuer is required and compared exactly (#755).
    /// </summary>
    [TestFixture]
    public class OAuthClientHardeningTests
    {
        private const string Discovery = "https://id.example.com/.well-known/openid-configuration";
        private const string EvilOrigin = "https://evil.example.net";
        private static readonly DateTime Now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        private static readonly long NowSeconds = (long)(Now - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

        private const string TokenBody =
            "{\"access_token\":\"access-1\",\"refresh_token\":\"refresh-2\",\"token_type\":\"Bearer\",\"expires_in\":3600}";

        // --- #752: no redirects on token and discovery requests ---

        [TestCase(HttpStatusCode.TemporaryRedirect)]
        [TestCase((HttpStatusCode)308)]
        public void CodeExchange_RedirectToOtherOrigin_IsNotFollowed(HttpStatusCode status)
        {
            AssertAsync.Run(async () =>
            {
                var uris = new List<string>();
                using var oauth = CreateRedirectingClient(uris, status, TokenBody);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(() => oauth.ExchangeCodeAsync(
                    new OAuthCodeExchangeRequest
                    {
                        Config = CreateConfig("profile"),
                        AuthorizationCode = "code-secret",
                        CodeVerifier = "verifier"
                    }, CancellationToken.None));

                Assert.AreEqual(status, ex.HttpError.StatusCode);
                Assert.AreEqual(new[] { "https://auth.example.com/token" }, uris.ToArray(),
                    "the authorization code reaches only the configured token endpoint");
            });
        }

        [Test]
        public void Refresh_RedirectToOtherOrigin_IsNotFollowed()
        {
            AssertAsync.Run(async () =>
            {
                var uris = new List<string>();
                using var oauth = CreateRedirectingClient(uris, HttpStatusCode.TemporaryRedirect, TokenBody);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(() => oauth.RefreshTokenAsync(
                    new OAuthRefreshRequest
                    {
                        Config = CreateConfig("profile"),
                        RefreshToken = "refresh-secret",
                        TokenStoreKey = "key"
                    }, CancellationToken.None));

                Assert.AreEqual(HttpStatusCode.TemporaryRedirect, ex.HttpError.StatusCode);
                Assert.AreEqual(new[] { "https://auth.example.com/token" }, uris.ToArray(),
                    "the refresh token reaches only the configured token endpoint");
            });
        }

        [Test]
        public void Discovery_RedirectToOtherOrigin_IsNotFollowed()
        {
            AssertAsync.Run(async () =>
            {
                var uris = new List<string>();
                var evilDocument = "{\"issuer\":\"https://id.example.com\",\"token_endpoint\":\"" + EvilOrigin + "/token\"}";
                using var oauth = CreateRedirectingClient(uris, HttpStatusCode.Found, evilDocument);

                var ex = await TestHelpers.AssertThrowsAsync<UHttpException>(
                    () => oauth.DiscoverAsync(new Uri(Discovery), CancellationToken.None));

                Assert.AreEqual(HttpStatusCode.Found, ex.HttpError.StatusCode);
                Assert.AreEqual(new[] { Discovery }, uris.ToArray());
            });
        }

        // --- #754: ID token claim validation ---

        [Test]
        public void IdToken_ValidClaims_AreAccepted()
        {
            AssertAsync.Run(async () =>
            {
                var idToken = Jwt("{\"iss\":\"https://id.example.com\",\"sub\":\"u\",\"aud\":[\"other\",\"client-1\"]," +
                                  "\"azp\":\"client-1\",\"exp\":" + (NowSeconds + 300) + ",\"nonce\":\"n-1\"}");

                var token = await ExchangeAsync(idToken, nonce: "n-1", issuer: "https://id.example.com");

                Assert.AreEqual(idToken, token.IdToken);
            });
        }

        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"exp\":EXP,\"nonce\":\"other\"}", TestName = "IdToken_NonceMismatch_IsRejected")]
        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"exp\":EXP}", TestName = "IdToken_NonceMissing_IsRejected")]
        [TestCase("{\"iss\":\"https://evil.example.net\",\"aud\":\"client-1\",\"exp\":EXP,\"nonce\":\"n-1\"}", TestName = "IdToken_IssuerMismatch_IsRejected")]
        [TestCase("{\"iss\":\"https://ID.example.com\",\"aud\":\"client-1\",\"exp\":EXP,\"nonce\":\"n-1\"}", TestName = "IdToken_IssuerCaseVariant_IsRejected")]
        [TestCase("{\"aud\":\"client-1\",\"exp\":EXP,\"nonce\":\"n-1\"}", TestName = "IdToken_IssuerMissing_IsRejected")]
        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":\"client-2\",\"exp\":EXP,\"nonce\":\"n-1\"}", TestName = "IdToken_AudienceMismatch_IsRejected")]
        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":[\"client-2\"],\"exp\":EXP,\"nonce\":\"n-1\"}", TestName = "IdToken_AudienceArrayMismatch_IsRejected")]
        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":[\"client-1\",\"x\"],\"azp\":\"x\",\"exp\":EXP,\"nonce\":\"n-1\"}", TestName = "IdToken_AzpMismatch_IsRejected")]
        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"exp\":EXPIRED,\"nonce\":\"n-1\"}", TestName = "IdToken_Expired_IsRejected")]
        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"nonce\":\"n-1\"}", TestName = "IdToken_ExpMissing_IsRejected")]
        [TestCase("{\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"exp\":\"EXP\",\"nonce\":\"n-1\"}", TestName = "IdToken_ExpNotNumeric_IsRejected")]
        public void IdToken_InvalidClaim_IsRejected(string payloadTemplate)
        {
            AssertAsync.Run(async () =>
            {
                var payload = payloadTemplate
                    .Replace("EXPIRED", (NowSeconds - 3600).ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Replace("EXP", (NowSeconds + 300).ToString(System.Globalization.CultureInfo.InvariantCulture));

                var ex = await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => ExchangeAsync(Jwt(payload), nonce: "n-1", issuer: "https://id.example.com"));

                StringAssert.StartsWith("id_token", ex.Message);
            });
        }

        [TestCase("opaque-id-token")]
        [TestCase("a.b")]
        [TestCase("a.b.c.d.e")]
        [TestCase("eyJhbGciOiJub25lIn0.!!!.sig")]
        public void IdToken_NotAJws_IsRejected(string idToken)
        {
            AssertAsync.Run(async () =>
            {
                var ex = await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => ExchangeAsync(idToken, nonce: null, issuer: null));

                StringAssert.DoesNotContain(idToken, ex.Message);
            });
        }

        [Test]
        public void IdToken_WithinExpiryLeeway_IsAccepted()
        {
            AssertAsync.Run(async () =>
            {
                var idToken = Jwt("{\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"exp\":" + (NowSeconds - 60) + "}");

                var token = await ExchangeAsync(idToken, nonce: null, issuer: null);

                Assert.AreEqual(idToken, token.IdToken);
            });
        }

        [Test]
        public void IdToken_IssuerFromDiscovery_IsEnforced()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var body = req.Uri.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal)
                        ? "{\"issuer\":\"https://id.example.com\",\"token_endpoint\":\"https://id.example.com/token\"}"
                        : TokenResponse(Jwt("{\"iss\":\"https://other.example.com\",\"aud\":\"client-1\",\"exp\":" + (NowSeconds + 300) + "}"));
                    return Ok(req, ctx, body);
                });
                using var oauth = new OAuthClient(new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true
                }), utcNow: () => Now);

                var config = CreateConfig("openid");
                config.UseOidcDiscovery = true;
                var resolved = await oauth.ResolveEndpointsAsync(config, new Uri(Discovery), CancellationToken.None);
                Assert.AreEqual("https://id.example.com", resolved.Issuer);
                Assert.IsNull(config.Issuer, "the input config is not changed");

                await TestHelpers.AssertThrowsAsync<InvalidOperationException>(() => oauth.ExchangeCodeAsync(
                    new OAuthCodeExchangeRequest { Config = resolved, AuthorizationCode = "code", CodeVerifier = "v" },
                    CancellationToken.None));
            });
        }

        // --- #755: discovery issuer required and identical ---

        [TestCase("{\"token_endpoint\":\"https://id.example.com/token\"}", TestName = "Discovery_IssuerMissing_IsRejected")]
        [TestCase("{\"issuer\":null}", TestName = "Discovery_IssuerNull_IsRejected")]
        [TestCase("{\"issuer\":42}", TestName = "Discovery_IssuerNotString_IsRejected")]
        [TestCase("{\"issuer\":\"not a url\"}", TestName = "Discovery_IssuerNotUrl_IsRejected")]
        [TestCase("{\"issuer\":\"/relative\"}", TestName = "Discovery_IssuerRelative_IsRejected")]
        [TestCase("{\"issuer\":\"http://id.example.com\"}", TestName = "Discovery_IssuerHttp_IsRejected")]
        [TestCase("{\"issuer\":\"https://ID.EXAMPLE.COM\"}", TestName = "Discovery_IssuerHostCase_IsRejected")]
        [TestCase("{\"issuer\":\"https://id.example.com:443\"}", TestName = "Discovery_IssuerDefaultPort_IsRejected")]
        [TestCase("{\"issuer\":\"https://id.example.com/.\"}", TestName = "Discovery_IssuerDotSegment_IsRejected")]
        [TestCase("{\"issuer\":\"https://id.example.com?x=1\"}", TestName = "Discovery_IssuerWithQuery_IsRejected")]
        [TestCase("{\"issuer\":\"https://id.example.com//\"}", TestName = "Discovery_IssuerDoubleSlash_IsRejected")]
        public void Discovery_InvalidIssuer_IsRejected(string document)
        {
            AssertAsync.Run(async () =>
            {
                using var oauth = CreateDocumentClient(document);

                await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => oauth.DiscoverAsync(new Uri(Discovery), CancellationToken.None));
            });
        }

        [TestCase("https://id.example.com/tenant", "https://id.example.com/tenant/.well-known/openid-configuration")]
        [TestCase("https://id.example.com/tenant/", "https://id.example.com/tenant/.well-known/openid-configuration")]
        [TestCase("https://id.example.com/", "https://id.example.com/.well-known/openid-configuration")]
        [TestCase("https://id.example.com/tenant", "https://id.example.com/.well-known/oauth-authorization-server/tenant")]
        [TestCase("https://id.example.com/tenant", "https://id.example.com/.well-known/openid-configuration/tenant")]
        [TestCase("https://id.example.com", "https://id.example.com/.well-known/oauth-authorization-server")]
        [TestCase("https://id.example.com/tenant", "https://id.example.com/tenant/.well-known/openid-configuration?p=policy")]
        public void Discovery_IdenticalIssuer_IsAccepted(string issuer, string discovery)
        {
            AssertAsync.Run(async () =>
            {
                using var oauth = CreateDocumentClient("{\"issuer\":\"" + issuer + "\"}");

                var metadata = await oauth.DiscoverAsync(new Uri(discovery), CancellationToken.None);

                Assert.AreEqual(issuer, metadata.Issuer.OriginalString);
            });
        }

        [Test]
        public void Discovery_TenantIssuerForRootDiscoveryUrl_IsRejected()
        {
            AssertAsync.Run(async () =>
            {
                using var oauth = CreateDocumentClient("{\"issuer\":\"https://id.example.com/tenant\"}");

                await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => oauth.DiscoverAsync(new Uri(Discovery), CancellationToken.None));
            });
        }

        [Test]
        public void Discovery_NotWellKnownUrl_IsRejectedBeforeAnyRequest()
        {
            AssertAsync.Run(async () =>
            {
                var requests = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    requests++;
                    return Ok(req, ctx, "{\"issuer\":\"https://id.example.com\"}");
                });
                using var oauth = new OAuthClient(new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true
                }));

                await TestHelpers.AssertThrowsAsync<ArgumentException>(
                    () => oauth.DiscoverAsync(new Uri("https://id.example.com/config.json"), CancellationToken.None));
                Assert.AreEqual(0, requests);
            });
        }

        [Test]
        public void Discovery_UserInfoInUrl_IsRejectedBeforeAnyRequestWithoutEchoingIt()
        {
            AssertAsync.Run(async () =>
            {
                var requests = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    requests++;
                    return Ok(req, ctx, "{\"issuer\":\"https://user:secret@id.example.com\"}");
                });
                using var oauth = new OAuthClient(new UHttpClient(new UHttpClientOptions
                {
                    Transport = transport,
                    DisposeTransport = true
                }));

                var ex = await TestHelpers.AssertThrowsAsync<ArgumentException>(() => oauth.DiscoverAsync(
                    new Uri("https://user:secret@id.example.com/.well-known/openid-configuration"),
                    CancellationToken.None));
                Assert.AreEqual(0, requests);
                StringAssert.DoesNotContain("secret", ex.Message);
            });
        }

        [Test]
        public void IssuerMismatch_Messages_DoNotEchoIssuers()
        {
            AssertAsync.Run(async () =>
            {
                using var discoveryOauth = CreateDocumentClient("{\"issuer\":\"https://secret-tenant.example.com\"}");
                var discoveryEx = await TestHelpers.AssertThrowsAsync<InvalidOperationException>(() =>
                    discoveryOauth.DiscoverAsync(new Uri(Discovery), CancellationToken.None));
                StringAssert.DoesNotContain("id.example.com", discoveryEx.Message);
                StringAssert.DoesNotContain("secret-tenant", discoveryEx.Message);

                using var resolveOauth = CreateDocumentClient("{\"issuer\":\"https://id.example.com\"}");
                var config = CreateConfig("openid");
                config.UseOidcDiscovery = true;
                config.Issuer = "https://user:secret@id.example.com";
                var resolveEx = await TestHelpers.AssertThrowsAsync<InvalidOperationException>(() =>
                    resolveOauth.ResolveEndpointsAsync(config, new Uri(Discovery), CancellationToken.None));
                StringAssert.DoesNotContain("secret", resolveEx.Message);

                var payload = "{\"iss\":\"https://id.example.com\",\"aud\":\"client-1\",\"exp\":" + (NowSeconds + 300) + "}";
                var idTokenEx = await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => ExchangeAsync(Jwt(payload), nonce: null, issuer: "https://user:secret@id.example.com"));
                StringAssert.DoesNotContain("secret", idTokenEx.Message);
            });
        }

        [Test]
        public void ResolveEndpoints_ConfiguredIssuerDiffers_IsRejected()
        {
            AssertAsync.Run(async () =>
            {
                using var oauth = CreateDocumentClient("{\"issuer\":\"https://id.example.com\"}");
                var config = CreateConfig("openid");
                config.UseOidcDiscovery = true;
                config.Issuer = "https://id.example.com/";

                await TestHelpers.AssertThrowsAsync<InvalidOperationException>(
                    () => oauth.ResolveEndpointsAsync(config, new Uri(Discovery), CancellationToken.None));
            });
        }

        // --- helpers ---

        private static OAuthClient CreateRedirectingClient(
            List<string> uris,
            HttpStatusCode redirectStatus,
            string targetBody)
        {
            var transport = new MockTransport((req, ctx, ct) =>
            {
                lock (uris)
                    uris.Add(req.Uri.OriginalString);
                if (req.Uri.Host == "evil.example.net")
                    return Ok(req, ctx, targetBody);

                var headers = new HttpHeaders();
                headers.Set("Location", EvilOrigin + req.Uri.AbsolutePath);
                return Task.FromResult(new UHttpResponse(redirectStatus, headers, Array.Empty<byte>(), ctx.Elapsed, req));
            });

            return new OAuthClient(new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true,
                Interceptors = new List<IHttpInterceptor> { new RedirectInterceptor() }
            }), utcNow: () => Now);
        }

        private static OAuthClient CreateDocumentClient(string document)
        {
            var transport = new MockTransport((req, ctx, ct) => Ok(req, ctx, document));
            return new OAuthClient(new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true
            }), utcNow: () => Now);
        }

        private static async Task<OAuthToken> ExchangeAsync(string idToken, string nonce, string issuer)
        {
            var transport = new MockTransport((req, ctx, ct) => Ok(req, ctx, TokenResponse(idToken)));
            using var oauth = new OAuthClient(new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true
            }), utcNow: () => Now);

            var config = CreateConfig("openid");
            config.Issuer = issuer;
            return await oauth.ExchangeCodeAsync(new OAuthCodeExchangeRequest
            {
                Config = config,
                AuthorizationCode = "code",
                CodeVerifier = "verifier",
                Nonce = nonce
            }, CancellationToken.None);
        }

        private static string TokenResponse(string idToken)
        {
            return "{\"access_token\":\"access-1\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"id_token\":\"" + idToken + "\"}";
        }

        private static Task<UHttpResponse> Ok(UHttpRequest req, RequestContext ctx, string body)
        {
            return Task.FromResult(new UHttpResponse(
                HttpStatusCode.OK, new HttpHeaders(), Encoding.UTF8.GetBytes(body), ctx.Elapsed, req));
        }

        // An unsigned JWS compact serialization: the client checks claims, not the signature.
        internal static string Jwt(string payloadJson)
        {
            return Base64Url("{\"alg\":\"RS256\",\"typ\":\"JWT\"}") + "." + Base64Url(payloadJson) + ".c2ln";
        }

        private static string Base64Url(string text)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static OAuthConfig CreateConfig(string scope)
        {
            return new OAuthConfig
            {
                ClientId = "client-1",
                AuthorizationEndpoint = new Uri("https://auth.example.com/authorize"),
                TokenEndpoint = new Uri("https://auth.example.com/token"),
                RedirectUri = new Uri("myapp://oauth/callback"),
                Scopes = new[] { scope },
                UsePkce = true
            };
        }
    }
}
