# Auth Module

The `TurboHTTP.Auth` module attaches credentials to requests, from a simple static token to OAuth 2.0 / OpenID Connect with automatic refresh.

## AuthInterceptor

`AuthInterceptor` asks an `IAuthTokenProvider` for a token and sets `Authorization: <scheme> <token>` on each request (`Bearer` unless you pass another scheme). A provider that returns `null` or an empty string skips authentication for that request. A request that already carries an `Authorization` header, such as one set with `WithBearerToken`, is sent unchanged and the provider is not asked.

<!-- snippet: with IAuthTokenProvider myTokenProvider = null; -->
```csharp
using TurboHTTP.Auth;

var options = new UHttpClientOptions();
options.Interceptors.Add(new AuthInterceptor(myTokenProvider));
var client = new UHttpClient(options);
```

> **Warning:** without an allow-list, the interceptor attaches the token to every origin the client is used for. A `client.Get("https://cdn.example.net/...")` through the same client sends your API token to the CDN. Use a dedicated client per authenticated origin, or restrict the interceptor with `AllowedOrigins`.

By default the interceptor attaches the token only to `https` requests and to loopback hosts (`localhost`, `127.0.0.0/8`, `::1`). A request to any other `http` URL passes through without an `Authorization` header from the interceptor, and the token provider is not asked (RFC 6750 section 5.3, RFC 7617 section 4). The check applies to every hop, so an `https` request redirected to an `http` URL does not carry the token on that hop. This is independent of `UHttpClientOptions.AllowCleartext`, which decides only whether an `http` request may be sent at all. To send the token over cleartext to a non-loopback host, for example a development server on a trusted LAN, set `AuthInterceptorOptions.AllowCleartext = true`:

<!-- snippet: with IAuthTokenProvider myTokenProvider = null; UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Auth;

// Trusted networks only: the token travels unencrypted.
var lanOptions = new AuthInterceptorOptions { AllowCleartext = true };
options.Interceptors.Add(new AuthInterceptor(myTokenProvider, lanOptions));
```

Restrict the token to the origins (scheme, host and port) that should receive it with `AuthInterceptorOptions.AllowedOrigins`. A request to any other origin passes through without an `Authorization` header from the interceptor, and the token provider is not asked:

<!-- snippet: with IAuthTokenProvider myTokenProvider = null; UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using System;
using TurboHTTP.Auth;

var authOptions = new AuthInterceptorOptions();
authOptions.AllowedOrigins.Add(new Uri("https://api.example.com"));
options.Interceptors.Add(new AuthInterceptor(myTokenProvider, authOptions));
```

Entries are origins only: an absolute `http` or `https` URI without a path, query or fragment. The port is compared too, so `https://api.example.com` does not match `http://api.example.com` or `https://api.example.com:8443`. An `http` entry still receives no token unless it is a loopback host or `AllowCleartext` is `true`. `AuthInterceptorOptions` also carries `Scheme` and `OverrideExistingAuthorization`; the interceptor copies the options when it is constructed.

Within one call the credential also stays with the original request's origin: the interceptor binds to the scheme, host and port of the first request it sees for that call and never attaches the token to a hop for another origin, such as a cross-origin redirect target, even when that origin is in `AllowedOrigins`, as browsers do. A hop back to the original origin (A to B to A) carries the token again, with the interceptor on either side of `RedirectInterceptor`; an `Authorization` header you set yourself is not restored after a hop to another origin removed it. Place it below `CookieInterceptor` and above `CacheInterceptor`; see [Interceptors](Interceptors.md) for the order. The token never appears in logs or exceptions.

**Credential interceptors sit outside the cache.** `UHttpClient` rejects a `CacheInterceptor` placed before `AuthInterceptor`. A custom interceptor that adds credentials (its own `Authorization` scheme, an API-key header, a per-user header) must also sit above `CacheInterceptor`; implement `TurboHTTP.Core.IInterceptorRole` and return `InterceptorRole.Auth` so the client enforces that position. A cache placed outside such an interceptor refuses to store responses whose request it added `Authorization` to, or changed a header the response names in `Vary`, but it can never give those responses a per-user entry.

To authenticate a single request, use `WithBearerToken`. `AuthInterceptor` leaves that header in place; set `AuthInterceptorOptions.OverrideExistingAuthorization = true` if the interceptor should replace it:

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Auth;

using var response = await client.Get("https://api.example.com/me")
    .WithBearerToken("token123")
    .SendBufferedAsync();
```

`WithMetadata(RequestMetadataKeys.SkipAuth, true)` sends a request without a credential from the interceptor: the token provider is not asked and no `Authorization` header is added. An `Authorization` header already on the request is sent unchanged, and redirect hops of the request keep the setting.

## Token providers

`IAuthTokenProvider` has one method, `Task<string> GetTokenAsync(CancellationToken)`. Implement it to fetch or refresh tokens your own way.

A provider that calls its token endpoint through the same client must set `RequestMetadataKeys.SkipAuth` on that request. Otherwise the request carries the access token or asks the provider again, which can deadlock a refresh:

<!-- snippet: with UHttpClient client = null; CancellationToken ct = default; -->
```csharp
using TurboHTTP.Core;

using var response = await client.Post("https://auth.example.com/token")
    .WithMetadata(RequestMetadataKeys.SkipAuth, true)
    .WithHeader("Content-Type", "application/x-www-form-urlencoded")
    .WithBody("grant_type=client_credentials")
    .SendBufferedAsync(ct);
```

A provider looks like this:

```csharp
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Auth;

public sealed class MyTokenProvider : IAuthTokenProvider
{
    public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult("token-from-my-login-flow");
    }
}
```

### StaticTokenProvider

A constant token: simple API keys or long-lived personal access tokens.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Auth;

options.Interceptors.Add(new AuthInterceptor(new StaticTokenProvider("your-api-key")));
```

### OAuthTokenProvider

The OAuth token methods parse the token response with the JSON module. When `TurboHTTP.JSON` is not registered, they fail fast with `OAuthException` (`UHttpErrorType.InvalidRequest`) before any token request is sent, and the message names the module (see [Modules and manual registration](ModulesAndRegistration.md)).

`OAuthTokenProvider` returns the stored access token and refreshes it through `OAuthClient` when it is about to expire. The application obtains the first token itself (authorization code with PKCE, which opens a browser or a system web view), stores it in an `ITokenStore` (`OAuthCodeExchangeRequest.TokenStoreKey` makes `ExchangeCodeAsync` do that), and hands the store key to the provider. A token that has expired and cannot be refreshed (no refresh token, or no refresh request configured) yields `null` from `GetTokenAsync` and `GetValidTokenAsync`, so the request is sent without an `Authorization` header instead of with the dead token. A refresh that is attempted and fails throws `OAuthException` (see Errors).

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Auth;
using TurboHTTP.Core;

public static class OAuthSetup
{
    static readonly OAuthConfig Config = new OAuthConfig
    {
        ClientId = "my-client",
        AuthorizationEndpoint = new Uri("https://auth.example.com/oauth/authorize"),
        TokenEndpoint = new Uri("https://auth.example.com/oauth/token"),
        RedirectUri = new Uri("com.example.game://callback"),
        Scopes = new[] { "api.read", "api.write" }
    };

    static readonly InMemoryTokenStore Store = new InMemoryTokenStore();
    static readonly OAuthClient OAuth = new OAuthClient(tokenStore: Store);

    // Keep the request until the redirect arrives: it holds the state and the PKCE verifier.
    static OAuthAuthorizationRequest pending;

    // Step 1: send the user to the authorization endpoint (state and PKCE challenge are in the URI).
    public static async Task<Uri> BeginAsync(CancellationToken ct)
    {
        pending = await OAuth.CreateAuthorizationRequestAsync(Config, ct);
        return pending.AuthorizationUri; // open it in a browser or system web view
    }

    // Step 2: the redirect (com.example.game://callback?code=...&state=...) arrived.
    public static async Task<AuthInterceptor> CompleteAsync(string returnedCode, string returnedState, CancellationToken ct)
    {
        // Reject a redirect whose state does not match the request (RFC 6749 section 10.12).
        OAuthClient.ValidateState(pending.State, returnedState);

        // TokenStoreKey makes ExchangeCodeAsync store the token, so OAuthTokenProvider finds it.
        string key = OAuthClient.BuildTokenStoreKey(Config, "api");
        await OAuth.ExchangeCodeAsync(new OAuthCodeExchangeRequest
        {
            Config = Config,
            AuthorizationCode = returnedCode,
            CodeVerifier = pending.CodeVerifier, // proves this client started the flow (RFC 7636)
            Nonce = pending.Nonce,               // null unless the scopes contain "openid"; see below
            TokenStoreKey = key
        }, ct);

        // The provider refreshes the token from the store when it expires.
        var provider = new OAuthTokenProvider(OAuth, key, new OAuthRefreshRequest { Config = Config, TokenStoreKey = key });
        return new AuthInterceptor(provider);
    }
}
```

Set `OAuthConfig.UseOidcDiscovery` together with `OAuthConfig.Issuer` and you may leave `AuthorizationEndpoint` and `TokenEndpoint` empty: the `OAuthClient` flows fetch `{Issuer}/.well-known/openid-configuration` on first use (once per issuer per client), require its `issuer` to equal `Issuer` exactly, and fill in the missing endpoints (endpoints you set are kept). Without `Issuer`, set the endpoints yourself or call `ResolveEndpointsAsync` with the discovery URL (it does nothing unless `UseOidcDiscovery` is set). Endpoints must use HTTPS; `AllowInsecureEndpointsForDevelopment` relaxes that for local test servers only.

<!-- snippet: with OAuthClient oauth = null; OAuthConfig config = new OAuthConfig(); CancellationToken ct = default; -->
```csharp
using System;
using TurboHTTP.Auth;

// The URL must be a well-known discovery URL; the config is not changed, a resolved copy is returned.
OAuthConfig resolved = await oauth.ResolveEndpointsAsync(
    config, new Uri("https://auth.example.com/.well-known/openid-configuration"), ct);
```

Discovery and ID token checks:

*   The discovery URL must be a well-known URL: `{issuer}/.well-known/openid-configuration` (OpenID Connect Discovery 1.0 section 4.1) or the RFC 8414 form `https://host/.well-known/{suffix}{issuer path}`. Any other URL is rejected with `ArgumentException`, because the issuer could not be validated.
*   The `issuer` in the discovery document must be an absolute `https` URL identical to the issuer the discovery URL implies (RFC 8414 section 3.3), otherwise `ResolveEndpointsAsync` throws `InvalidOperationException`. If you set `OAuthConfig.Issuer` yourself, the discovered issuer must equal it.
*   `ResolveEndpointsAsync` returns a copy of the config whose `OAuthConfig.Issuer` is the discovered issuer. Use that copy for `CreateAuthorizationRequestAsync` and `ExchangeCodeAsync`.
*   When the token response carries an ID token, `ExchangeCodeAsync` checks its `iss` (against `OAuthConfig.Issuer`), `aud`/`azp` (your `ClientId`), `exp` and, when you pass `OAuthCodeExchangeRequest.Nonce`, `nonce` claims (OpenID Connect Core 1.0 section 3.1.3.7). **The signature is not verified**: TurboHTTP does not fetch the provider's keys, so do not treat the ID token as proof of identity without verifying it yourself. A nonce is generated only when the scopes contain `openid`; pass `pending.Nonce` as shown above, or the nonce check is skipped.
*   A refreshed ID token is checked like the first one and must keep the `iss`, `sub` and `aud` of the stored ID token (OpenID Connect Core 1.0 section 12.2); a present `auth_time` or `nonce` must be unchanged and `iat` must not be older. A rejected one fails the refresh with `OAuthException` and leaves the stored token unchanged. A refresh response without an `id_token` keeps the stored one.
*   The discovery request and the token endpoint requests never follow redirects; a redirect answer fails the call.

### Errors

Token-endpoint failures throw `OAuthException` (a `UHttpException`). `Error`, `ErrorDescription` and `ErrorUri` come from the RFC 6749 section 5.2 error response, and `ReauthorizationRequired` is `true` for `invalid_grant` (the stored token is removed) or a missing refresh token: start a new authorization then. Token-response and ID-token validation failures are also `OAuthException` (they were `InvalidOperationException` before, so a `catch (InvalidOperationException)` for them must change). Discovery-document failures stay `InvalidOperationException`.

<!-- snippet: with OAuthClient oauth = null; OAuthRefreshRequest refresh = null; CancellationToken ct = default; -->
```csharp
using TurboHTTP.Auth;

try
{
    await oauth.RefreshTokenAsync(refresh, ct);
}
catch (OAuthException ex) when (ex.ReauthorizationRequired)
{
    // The refresh token is no longer usable: send the user through the authorization flow again.
}
```

### Rejected tokens and refresh

The provider refreshes on the local clock, so a token the server revokes early still looks valid. Set `AuthInterceptorOptions.RetryOnUnauthorized` to recover from that: when a request that carried the interceptor's token gets `401 Unauthorized` from the same origin, the interceptor asks the provider for a replacement and sends the request once more (RFC 6750 section 3.1). The second response is returned as is, including a second `401`. Requests whose body cannot be sent twice (a non-seekable stream) are not retried.

```csharp
using TurboHTTP.Auth;

public static class RetryingAuth
{
    public static AuthInterceptor Create(OAuthTokenProvider provider)
    {
        var options = new AuthInterceptorOptions { RetryOnUnauthorized = true };
        options.AllowedOrigins.Add(new System.Uri("https://api.example.com"));
        return new AuthInterceptor(provider, options);
    }
}
```

The provider must implement `IAuthTokenInvalidator` (`Task<string> InvalidateTokenAsync(string rejectedToken, CancellationToken)`), or the constructor throws `ArgumentException`. `OAuthTokenProvider` implements it with `OAuthClient.ForceRefreshTokenAsync(key, refreshRequest, rejectedAccessToken, ct)`, which refreshes through the token endpoint unless another request has already replaced the rejected token. `OAuthClient.RefreshTokenAsync` also always calls the token endpoint. Concurrent refreshes for one key share one token request, and its failure reaches every waiter without a retry per waiter. The interceptor waits for the provider at most the request's `Timeout`, then fails the request with `UHttpErrorType.Timeout`.

## Token stores

*   `InMemoryTokenStore`: keeps tokens for the lifetime of the process.
*   Sign-out: call `oauth.TokenStore.RemoveAsync(key, ct)` to forget a token. Disposing an `OAuthClient` that was created without a token store clears the default in-memory store it created.
*   Your own `ITokenStore` (`GetAsync`, `SetAsync`, `RemoveAsync`): persist tokens somewhere safe, for example the iOS Keychain or the Android Keystore. TurboHTTP does not ship a persistent store.
