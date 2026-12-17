# Migration Guide

Migrating from other HTTP libraries to TurboHTTP.

## From UnityWebRequest

### Making a Request

**UnityWebRequest:**
<!-- snippet: skip the UnityWebRequest side of the comparison is not TurboHTTP API -->
```csharp
IEnumerator GetRequest()
{
    using (UnityWebRequest webRequest = UnityWebRequest.Get("https://api.example.com"))
    {
        yield return webRequest.SendWebRequest();
        // ... Check .result, .error, etc.
    }
}
```

**TurboHTTP:**
<!-- snippet: with UHttpClient client = null; -->
```csharp
// Re-use one 'client' instance in production!
using var response = await client.Get("https://api.example.com").SendBufferedAsync();
// ... Check response.IsSuccessStatusCode
```

### Key Differences
*   **Async/Await:** TurboHTTP uses `async/await` natively. Coroutine wrappers exist for code that still needs them (`SendCoroutine`, `GetJsonCoroutine`; see [Unity Integration](Modules/Unity.md)).
*   **Headers:** Use fluent `.WithHeader()` instead of `SetRequestHeader`.
*   **JSON:** Built-in JSON serialization helpers.
*   **Keep-Alive:** TurboHTTP pools connections by default; UnityWebRequest behavior varies by version.

### Behavior differences: what a default client does not do
A `new UHttpClient()` has no interceptors. `UnityWebRequest` follows redirects, negotiates compression and (on some platforms) keeps cookies on its own; TurboHTTP does none of that until you add the interceptors from `TurboHTTP.Middleware`:

| Behavior | Default client | To get it |
| :--- | :--- | :--- |
| Redirects | A 3xx response is returned as is (`FollowRedirects` is `true` but only `RedirectInterceptor` acts on it; construction logs a one-time warning without it) | `RedirectInterceptor`, or `FollowRedirects = false` to silence the warning |
| Compression | No `Accept-Encoding` is sent and a `Content-Encoding` body is not decoded | `DecompressionInterceptor` |
| Cookies | `Set-Cookie` is ignored, no `Cookie` header is sent | `CookieInterceptor` |
| Relative URLs | `BaseUrl` is a prefix: `/users` and `users` are appended to `https://host/api` | include the version segment in `BaseUrl` |

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Middleware;

options.Interceptors.Add(new RedirectInterceptor());
options.Interceptors.Add(new CookieInterceptor());
options.Interceptors.Add(new DecompressionInterceptor());
```

## From BestHTTP

### Making a Request

**BestHTTP:**
<!-- snippet: skip BestHTTP API, not TurboHTTP -->
```csharp
var request = new HTTPRequest(new Uri("https://api.example.com"), HTTPMethods.Get, (req, resp) =>
{
    // Callback
});
request.Send();
```

**TurboHTTP:**
<!-- snippet: with UHttpClient client = null; -->
```csharp
using var response = await client.Get("https://api.example.com").SendBufferedAsync();
```

### Key Differences
*   **Client Instance:** BestHTTP uses stand-alone `HTTPRequest` objects. TurboHTTP uses a centralized `UHttpClient` (similar to .NET `HttpClient`) to manage connection pooling and configurations.
*   **Modularity:** Features like Caching and Retries are added as **interceptors** in TurboHTTP, rather than being built-in flags on the request.

## Upgrading TurboHTTP

Behavior changes that can affect code written for an earlier TurboHTTP version:

*   **Bearer tokens over plain `http`.** `AuthInterceptor` now sends its token only over `https` or to a loopback host. If you relied on a token reaching a non-loopback `http://` host (for example a LAN development server), set `AuthInterceptorOptions.AllowCleartext = true`; see [Auth](Modules/Auth.md).
*   **Request headers are validated.** `WithHeader`, `WithHeaders`, `Headers.Set`/`Add` and `UHttpClientOptions.DefaultHeaders` throw `ArgumentException` for invalid names or values (control characters, leading or trailing whitespace) instead of failing later in the transport; see [Core](Modules/Core.md#request-headers).
*   **Cache.** Persistent `ICacheStorage` instances written by an earlier version may hold entries keyed by raw `Vary` values. They are no longer looked up: call `ICacheStorage.ClearAsync` once after upgrading. If one cache serves several users, set `CachePolicy.PartitionKeyProvider` ([Interceptors](Modules/Interceptors.md#cacheinterceptor)).
*   **Proxy from the environment.** `user:password@` in `HTTP_PROXY`/`HTTPS_PROXY` is used as proxy credentials only with `ProxySettings.AllowPlaintextProxyAuth = true`; otherwise the request fails with `InvalidRequest`. A client reads `HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY` once, when its first request is created: later changes to the variables need a new client, and an unusable value fails the send, not the builder. `NO_PROXY` also accepts a lone `*` and bare domains that match their subdomains. `RequestMetadataKeys.ProxySettings` no longer exposes the client's resolved proxy ([Transport](Modules/Transport.md#proxies)).
*   **Redirects.** Headers that carry credentials but are not `Authorization`, `Proxy-Authorization` or `Cookie` (for example `X-Api-Key`) are still forwarded to other origins unless you name them with `new RedirectInterceptor(new[] { "X-Api-Key" })` ([Interceptors](Modules/Interceptors.md#redirects)).
*   **Redaction and recordings.** More header names are redacted by default (names containing `auth`, `token`, `secret`, `session`, `signature` or `password`, or ending in `-key`), and recordings redact multipart form fields and match query parameter names ignoring case and separators. Record existing recordings again ([Testing](Modules/Testing.md#record--replay)).
*   **Background replay keys.** The default replay key is a SHA-256 hash of the method and URL instead of the URL itself; a key persisted by an earlier version is not equal to the new default.
*   **Error types.** A buffered response over `MaxBufferedResponseBodySize` is `UHttpErrorType.LimitExceeded` (it was `NetworkError`). A failed proxy CONNECT is `HttpError` with the proxy's `StatusCode` (or `InvalidRequest` with 407 when the client cannot answer the challenge), also instead of `NetworkError`; `UHttpError.ResponseHeaders` carries the proxy's reply headers. A missing TLS backend, or BouncyCastle on Linux, is a non-retryable `InvalidRequest` before connecting, and TLS negotiation and platform failures are a non-retryable `Unknown`; only certificate verdicts are `CertificateError` ([Transport](Modules/Transport.md#tls-failures)). `UHttpException.ToString()` now includes the inner exception and the stack trace.
*   **Option validation.** Request and default timeouts must be positive up to `Int32.MaxValue` ms, or `Timeout.InfiniteTimeSpan` (zero or larger values throw `ArgumentOutOfRangeException`). The `UHttpClient` constructor validates `BaseUrl`, `Proxy` and `PluginShutdownTimeout`. `Http2.InitialWindowSize` must be at least 1, and `Http2.EnablePush` now defaults to `false`.
*   **Retry.** `RetryPolicy.RetryableStatusCodes` defaults to 500, 502, 503 and 504: 501, 505 and 511 are no longer retried ([Interceptors](Modules/Interceptors.md#retryinterceptor)).
*   **OAuth.** Refresh, token-response and ID-token failures throw `OAuthException` instead of `InvalidOperationException`; an expired token that cannot be refreshed is no longer sent. After `ExchangeCodeAsync`, set `OAuthCodeExchangeRequest.TokenStoreKey` so the token is stored for `OAuthTokenProvider` ([Auth](Modules/Auth.md#errors)).
*   **Request disposal.** A request or body that is dropped without being sent or disposed is no longer released by a finalizer; dispose it ([Core](Modules/Core.md#request-bodies)).
*   **WebSocket.** `CustomHeaders` with a reserved name or an invalid name or value now fail `ConnectAsync` ([WebSocket](Modules/WebSocket.md#custom-upgrade-request-headers)).

## Checklist for Migration

1.  [ ] **Instantiation**: Create a single `UHttpClient` instance for your game/service lifetime.
2.  [ ] **Disposal**: Ensure you call `client.Dispose()` when the application quits or the service is destroyed. This stops plugins and disposes what the client owns; with default options the shared transport stays open and idle sockets close after the pool idle timeout, and in-flight requests stop only through their `CancellationToken`.
3.  [ ] **Error Handling**: Switch from checking `.isNetworkError` strings to checking `response.IsSuccessStatusCode` or catching `UHttpException` for network and protocol failures (and for HTTP errors if you call `EnsureSuccessStatusCode`).
4.  [ ] **Response disposal**: dispose every `UHttpResponse` (`using var`), like a `UnityWebRequest`.
