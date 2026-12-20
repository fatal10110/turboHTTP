using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Auth
{
    /// <summary>
    /// Regression tests for #1550 (a missing TurboHTTP.JSON is reported as a missing module, not as
    /// "not valid JSON") and #753 (the token methods check for it before any request is sent, so the
    /// single-use authorization code and the refresh token are not spent).
    /// </summary>
    [TestFixture]
    public class OAuthJsonBridgeTests
    {
        private const string Key = "provider|client|scope";
        private const string Code = "single-use-code-secret";
        private const string RefreshToken = "refresh-token-secret";
        private const string StaleAccessToken = "stale-access-secret";
        private const string TokenJson =
            "{\"access_token\":\"access-new\",\"token_type\":\"Bearer\",\"expires_in\":1200}";

        private static readonly DateTime Now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [TearDown]
        public void TearDown()
        {
            JsonModuleRegistration.EnsureRegistered();
        }

        [Test]
        public void ExchangeCode_WithoutJson_FailsBeforeThePost_NamingJsonModule()
        {
            AssertAsync.Run(async () =>
            {
                using var harness = new Harness(TokenJson);
                ProjectJsonBridge.Reset();

                var ex = await CatchOAuthAsync(() => harness.OAuth.ExchangeCodeAsync(
                    NewExchangeRequest(Config()), CancellationToken.None));

                Assert.AreEqual(0, harness.Transport.RequestCount, "the authorization code must not be sent");
                AssertMissingModule(ex);
            });
        }

        [Test]
        public void ExchangeCode_DiscoveryConfigWithoutJson_SendsNoRequestAtAll()
        {
            AssertAsync.Run(async () =>
            {
                using var harness = new Harness(TokenJson);
                ProjectJsonBridge.Reset();

                var ex = await CatchOAuthAsync(() => harness.OAuth.ExchangeCodeAsync(
                    NewExchangeRequest(DiscoveryConfig()), CancellationToken.None));

                Assert.AreEqual(0, harness.Transport.RequestCount, "neither discovery nor the token POST may run");
                AssertMissingModule(ex);
            });
        }

        [Test]
        public void RefreshToken_WithoutJson_FailsBeforeThePost_NamingJsonModule()
        {
            AssertAsync.Run(async () =>
            {
                using var harness = new Harness(TokenJson);
                ProjectJsonBridge.Reset();

                var ex = await CatchOAuthAsync(() => harness.OAuth.RefreshTokenAsync(new OAuthRefreshRequest
                {
                    Config = Config(),
                    RefreshToken = RefreshToken,
                    TokenStoreKey = Key
                }, CancellationToken.None));

                Assert.AreEqual(0, harness.Transport.RequestCount, "the refresh token must not be sent");
                AssertMissingModule(ex);
            });
        }

        [Test]
        public void ForceRefresh_WithoutJson_FailsBeforeThePost_NamingJsonModule()
        {
            AssertAsync.Run(async () =>
            {
                using var harness = new Harness(TokenJson);
                await harness.StoreStaleTokenAsync();
                ProjectJsonBridge.Reset();

                var ex = await CatchOAuthAsync(() => harness.OAuth.ForceRefreshTokenAsync(
                    Key, new OAuthRefreshRequest { Config = Config() }, StaleAccessToken, CancellationToken.None));

                Assert.AreEqual(0, harness.Transport.RequestCount);
                AssertMissingModule(ex);
            });
        }

        [Test]
        public void GetValidToken_ExpiredWithoutJson_FailsBeforeThePost_NamingJsonModule()
        {
            AssertAsync.Run(async () =>
            {
                using var harness = new Harness(TokenJson);
                await harness.StoreStaleTokenAsync();
                ProjectJsonBridge.Reset();

                var ex = await CatchOAuthAsync(() => harness.OAuth.GetValidTokenAsync(
                    Key, new OAuthRefreshRequest { Config = Config() }, CancellationToken.None));

                Assert.AreEqual(0, harness.Transport.RequestCount);
                AssertMissingModule(ex);
            });
        }

        [Test]
        public void Discover_WithoutJson_FailsBeforeTheGet_NamingJsonModule()
        {
            AssertAsync.Run(async () =>
            {
                using var harness = new Harness(TokenJson);
                ProjectJsonBridge.Reset();

                try
                {
                    await harness.OAuth.DiscoverAsync(
                        new Uri("https://id.example.com/.well-known/openid-configuration"), CancellationToken.None);
                    Assert.Fail("Discovery without TurboHTTP.JSON must fail.");
                }
                catch (InvalidOperationException ex)
                {
                    Assert.AreEqual(0, harness.Transport.RequestCount);
                    StringAssert.Contains("TurboHTTP.JSON", ex.Message);
                    StringAssert.DoesNotContain("not valid JSON", ex.Message);
                }
            });
        }

        [Test]
        public void TokenResponse_BridgeRemovedDuringRequest_ReportsMissingModule_NotInvalidJson()
        {
            AssertAsync.Run(async () =>
            {
                // The pre-request check passes; the module is gone by the time the response is parsed.
                using var harness = new Harness(TokenJson, onRequest: ProjectJsonBridge.Reset);

                var ex = await CatchOAuthAsync(() => harness.OAuth.ExchangeCodeAsync(
                    NewExchangeRequest(Config()), CancellationToken.None));

                Assert.AreEqual(1, harness.Transport.RequestCount);
                AssertMissingModule(ex);
            });
        }

        [Test]
        public void TokenResponse_InvalidJson_StillFailsAsNotValidJson()
        {
            AssertAsync.Run(async () =>
            {
                using var harness = new Harness("{\"access_token\": not json");

                var ex = await CatchOAuthAsync(() => harness.OAuth.ExchangeCodeAsync(
                    NewExchangeRequest(Config()), CancellationToken.None));

                Assert.AreEqual(1, harness.Transport.RequestCount);
                Assert.AreEqual("Token response is not valid JSON.", ex.Message);
                Assert.AreEqual(UHttpErrorType.Unknown, ex.HttpError.Type);
                Assert.IsInstanceOf<InvalidOperationException>(ex.InnerException);
            });
        }

        private static void AssertMissingModule(OAuthException ex)
        {
            StringAssert.Contains("TurboHTTP.JSON", ex.Message);
            StringAssert.Contains("OAuth token parsing", ex.Message);
            StringAssert.DoesNotContain("not valid JSON", ex.Message);
            StringAssert.DoesNotContain(Code, ex.Message);
            StringAssert.DoesNotContain(RefreshToken, ex.Message);
            StringAssert.DoesNotContain(StaleAccessToken, ex.Message);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
            Assert.IsFalse(ex.HttpError.IsRetryable());
            // The bridge's own error stays the inner exception (#1448, #1513).
            Assert.IsInstanceOf<InvalidOperationException>(ex.InnerException);
            StringAssert.Contains("TurboHTTP.JSON", ex.InnerException.Message);
        }

        private static async Task<OAuthException> CatchOAuthAsync(Func<Task<OAuthToken>> action)
        {
            try
            {
                await action();
            }
            catch (OAuthException ex)
            {
                return ex;
            }

            Assert.Fail("Expected an OAuthException.");
            return null;
        }

        private static OAuthCodeExchangeRequest NewExchangeRequest(OAuthConfig config)
        {
            return new OAuthCodeExchangeRequest
            {
                Config = config,
                AuthorizationCode = Code
            };
        }

        private static OAuthConfig Config()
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

        private static OAuthConfig DiscoveryConfig()
        {
            return new OAuthConfig
            {
                ClientId = "client-1",
                RedirectUri = new Uri("myapp://oauth/callback"),
                Scopes = new[] { "profile" },
                UseOidcDiscovery = true,
                Issuer = "https://id.example.com"
            };
        }

        private sealed class Harness : IDisposable
        {
            private readonly UHttpClient _http;
            private readonly InMemoryTokenStore _store = new InMemoryTokenStore();

            public Harness(string tokenJson, Action onRequest = null)
            {
                Transport = new MockTransport((req, ctx, ct) =>
                {
                    onRequest?.Invoke();
                    var headers = new HttpHeaders();
                    headers.Set("Content-Type", "application/json");
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK, headers, Encoding.UTF8.GetBytes(tokenJson), ctx.Elapsed, req));
                });
                _http = new UHttpClient(new UHttpClientOptions { Transport = Transport, DisposeTransport = true });
                OAuth = new OAuthClient(_http, _store, () => Now);
            }

            public MockTransport Transport { get; }

            public OAuthClient OAuth { get; }

            public Task StoreStaleTokenAsync()
            {
                return _store.SetAsync(
                    Key, new OAuthToken(StaleAccessToken, Now.AddMinutes(-10), RefreshToken), CancellationToken.None);
            }

            public void Dispose()
            {
                OAuth.Dispose();
                _http.Dispose();
                _store.Dispose();
            }
        }
    }
}
