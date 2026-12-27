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
| Redirects | A 3xx response is returned as is (`FollowRedirects` is `true` but only `RedirectInterceptor` acts on it; construction logs a one-time warning only when `FollowRedirects = true` is set explicitly without it, a default client logs nothing) | `RedirectInterceptor`, or `FollowRedirects = false` to return 3xx on purpose |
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

*   **Breaking: Android and iOS types.** The types in `TurboHTTP.Unity.Mobile.Android` and `TurboHTTP.Unity.Mobile.iOS` now exist only on their own platform and in the Editor. Code shared with other platforms needs a platform check; see [below](#android-and-ios-types-exist-only-on-their-platform-breaking).
*   **Larger HTTP/2 window and HTTP/1.1 upload writes.** `Http2.InitialWindowSize` defaults to 1 MiB (it was 65535), so a slow or unread HTTP/2 response can hold 1 MiB, and about nine such responses use up the buffer budget of their connection. Read or dispose every streamed response, or lower the value. HTTP/1.1 uploads write up to 256 KiB at a time (it was 32 KiB; `SslStream` keeps 32 KiB); assign `Streaming.DefaultStreamingSendBufferBytes` to lower it. See [Transport](Modules/Transport.md#http2) and [Upload write size](Modules/Transport.md#upload-write-size).
*   **Bearer tokens over plain `http`.** `AuthInterceptor` now sends its token only over `https` or to a loopback host. If you relied on a token reaching a non-loopback `http://` host (for example a LAN development server), set `AuthInterceptorOptions.AllowCleartext = true`; see [Auth](Modules/Auth.md).
*   **Request headers are validated.** `WithHeader`, `WithHeaders`, `Headers.Set`/`Add` and `UHttpClientOptions.DefaultHeaders` throw `ArgumentException` for invalid names or values (control characters, leading or trailing whitespace) instead of failing later in the transport; see [Core](Modules/Core.md#request-headers).
*   **Cache.** Persistent `ICacheStorage` instances written by an earlier version may hold entries keyed by raw `Vary` values. They are no longer looked up: call `ICacheStorage.ClearAsync` once after upgrading (`CacheInterceptor.ClearAsync` where an interceptor uses the storage). If one cache serves several users, set `CachePolicy.PartitionKeyProvider` ([Interceptors](Modules/Interceptors.md#cacheinterceptor)).
*   **Proxy from the environment.** `user:password@` in `HTTP_PROXY`/`HTTPS_PROXY` is used as proxy credentials only with `ProxySettings.AllowPlaintextProxyAuth = true`; otherwise the request fails with `InvalidRequest`. A client reads `HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY` once, when its first request is created: later changes to the variables need a new client, and an unusable value fails the send, not the builder. `NO_PROXY` also accepts a lone `*` and bare domains that match their subdomains. `RequestMetadataKeys.ProxySettings` no longer exposes the client's resolved proxy ([Transport](Modules/Transport.md#proxies)).
*   **Redirects.** Headers that carry credentials but are not `Authorization`, `Proxy-Authorization` or `Cookie` (for example `X-Api-Key`) are still forwarded to other origins unless you name them with `new RedirectInterceptor(new[] { "X-Api-Key" })` ([Interceptors](Modules/Interceptors.md#redirects)).
*   **Redaction and recordings.** More header names are redacted by default (names containing `auth`, `token`, `secret`, `session`, `signature` or `password`, or ending in `-key`), and recordings redact multipart form fields and match query parameter names ignoring case and separators. Record existing recordings again ([Testing](Modules/Testing.md#record--replay)).
*   **Background replay keys.** The default replay key is a SHA-256 hash of the method and URL instead of the URL itself; a key persisted by an earlier version is not equal to the new default.
*   **Error types.** A buffered response over `MaxBufferedResponseBodySize` is `UHttpErrorType.LimitExceeded` (it was `NetworkError`). A failed proxy CONNECT is `HttpError` with the proxy's `StatusCode` (or `InvalidRequest` with 407 when the client cannot answer the challenge), also instead of `NetworkError`; `UHttpError.ResponseHeaders` carries the proxy's reply headers. A missing TLS backend, or BouncyCastle on Linux, is a non-retryable `InvalidRequest` before connecting, and TLS negotiation and platform failures are a non-retryable `TlsError` (next item); only certificate verdicts are `CertificateError` ([Transport](Modules/Transport.md#tls-failures)). `UHttpException.ToString()` now includes the inner exception and the stack trace.
*   **`TlsError`.** TLS negotiation and platform failures are the new, non-retryable `UHttpErrorType.TlsError`. In 1.1.1 a negotiation failure (protocol version, cipher suite, fatal alert) was `UHttpErrorType.CertificateError` over HTTP and `WebSocketError.CertificateError` over `wss://`: handle it as `TlsError` now, and for `wss://` as `WebSocketError.HandshakeFailed`, with `HttpError.Type` `TlsError`. A runtime that cannot run the handshake was `CertificateError`, `NetworkError` or `Unknown` over HTTP, depending on what the runtime threw, and `CertificateError` or `ConnectionClosed` over WebSocket. A missing TLS backend was `Unknown` over HTTP and `ConnectionClosed` over WebSocket, and BouncyCastle on Linux failed as `CertificateError`; both are `InvalidRequest` now. Certificate verdicts stay `CertificateError`. If you built from `main` after 1.1.1, negotiation and platform failures were `Unknown` over HTTP and `HandshakeFailed` with `HttpError.Type` `InvalidRequest` over WebSocket: match `TlsError` instead. A `switch` over `UHttpErrorType` without a `default` case needs one for the new value.
*   **Obsolete members.** They still compile, with a warning:

    | Obsolete | Replacement |
    | --- | --- |
    | `CookieJar.StoreFromSetCookieHeaders` with `utcNowOverride` (removed in v1.2) | `StoreFromSetCookieHeaders(requestUri, setCookieHeaders)` |
    | `CookieJar.GetCookieHeader` with `utcNowOverride` (removed in v1.2) | `GetCookieHeader(requestUri, method, isCrossSiteRequest)` |
    | `LoggingInterceptor` constructor with `redactSensitiveHeaders` (removed in v1.2) | The constructor without it: omit `redactSensitiveHeaders: true`, and replace `redactSensitiveHeaders: false` with `redactionPolicy: new RedactionPolicy(Array.Empty<string>())` |
    | `ConcurrencyLimiter.AcquireAsync` and `Release(string)` | `AcquireLeaseAsync`, and dispose the lease |
    | `BackgroundNetworkingPolicy.RequireReplayableBodyForQueue` | None: it has no effect. Remove the assignment |
    | `AndroidBackgroundWorkConfig.GuardGraceMilliseconds` | None: it has no effect. Remove the assignment; `BackgroundBudgetMilliseconds` sets when a paused app's requests expire |
    | `UHttpResponse.GetContentEncoding()` | `GetCharsetEncoding()` or `TryGetCharsetEncoding(out encoding)`, which tell an unsupported charset from UTF-8 |
    | `TextureOptions.MaxSourceBytes` | `MaxBodyBytes` |
    | `TextureOptions.MaxConcurrentDecodes` and `MaxQueuedDecodes` | `TextureDecodeScheduler.Shared.Configure(...)` at startup |
    | `PluginLifecycleState.Created` and `Initializing` (removed in v1.2) | None: they are never reported |

    One `LoggingInterceptor` call changes meaning without a new name: a bare `default` literal as the fifth and last positional argument, `(sink, level, true, true, default)`, meant `false` and is now a null policy, so headers are redacted.
*   **Unity download integrity.** `DownloadToPersistentDataAsync` and `DownloadToTempCacheAsync` report a failed integrity check as a `UHttpException` (`UHttpChecksumException` for a SHA-256 mismatch), not as `InvalidOperationException` as in 1.1.1; change `catch` blocks that relied on it. `PathSafety.WriteAtomicAsync` still throws `InvalidOperationException`.
*   **WebSocket bridge.** `(UnityWebSocketBridge)await client.WebSocket(url)` can be written `await client.WebSocketBridge(url)`; `WebSocket(...)` is unchanged.
*   **Option validation.** Request and default timeouts must be positive up to `Int32.MaxValue` ms, or `Timeout.InfiniteTimeSpan` (zero or larger values throw `ArgumentOutOfRangeException`). The `UHttpClient` constructor validates `BaseUrl`, `Proxy` and `PluginShutdownTimeout`. `Http2.InitialWindowSize` must be at least 1, and `Http2.EnablePush` now defaults to `false`.
*   **Retry.** `RetryPolicy.RetryableStatusCodes` defaults to 500, 502, 503 and 504: 501, 505 and 511 are no longer retried ([Interceptors](Modules/Interceptors.md#retryinterceptor)).
*   **OAuth.** Refresh, token-response and ID-token failures throw `OAuthException` instead of `InvalidOperationException`; an expired token that cannot be refreshed is no longer sent. After `ExchangeCodeAsync`, set `OAuthCodeExchangeRequest.TokenStoreKey` so the token is stored for `OAuthTokenProvider` ([Auth](Modules/Auth.md#errors)).
*   **Request disposal.** A request or body that is dropped without being sent or disposed is no longer released by a finalizer; dispose it ([Core](Modules/Core.md#request-bodies)).
*   **Client construction failure.** If `new UHttpClient(options)` throws, it now disposes `options.Transport` when `DisposeTransport` is set and the `IDisposable` entries of `options.Interceptors` when `DisposeInterceptors` is set. Do not reuse them after a failed construction ([API Reference](APIReference.md#uhttpclientoptions)). Plugins: `PluginContext.RegisterInterceptor` works only during `InitializeAsync` and throws `InvalidOperationException` afterwards (the overload `RegisterInterceptor(interceptor, InterceptorPlacement)` places the interceptor outside or inside the configured ones); `UnregisterPluginAsync` of a plugin that is still initializing throws `PluginException` ([API Reference](APIReference.md#plugins)).
*   **Cookies and the Public Suffix List.** The default `CookieJar` uses the bundled Public Suffix List. Domain cookies that the old built-in list accepted on public suffixes (`s3.amazonaws.com`, `nsw.edu.au`) are now rejected, `Domain=amazonaws.com` is accepted, and `blogspot.de` is not on the list, so it is accepted. A predicate passed to `new CookieJar(..., isPublicSuffix)` now replaces the bundled and built-in lists; it used to be checked in addition. Hosts with non-ASCII names are stored under their A-label (punycode), and `GetDomainCount` and `Remove` accept either spelling. Define `TURBOHTTP_NO_PUBLIC_SUFFIX_LIST` to leave the list (about 45 KB compressed) out of the build and return to the built-in list ([PlatformNotes](PlatformNotes.md#cookie-public-suffix-list)).
*   **Cache.** `CachePolicy.EnableHeuristicFreshness` now works on its own: a response without explicit freshness but with `Last-Modified` is fresh for 10% of `Date - Last-Modified`, and `HeuristicFreshnessLifetime` (default one minute) is the upper bound of that lifetime, not the lifetime. `DoNotCacheWithoutFreshness` applies to responses with neither explicit nor heuristic freshness. Request `Cache-Control` directives are honored (`no-cache`, `no-store`, `max-age`, `min-fresh`, `only-if-cached` with a `504` on a miss; `max-stale` is not supported), and a request whose `Host` differs from its URI authority bypasses the cache. `CacheInterceptor` implements `IAsyncDisposable`: `await DisposeAsync()` waits for background work, and storage you passed in should be disposed after it completes and the unsafe requests in flight have finished, because `Dispose()` does not cancel their invalidations in such a storage ([Interceptors](Modules/Interceptors.md#cacheinterceptor)).
*   **Header collections are validated.** A plain `new HttpHeaders()`, `UHttpClientOptions.DefaultHeaders`, `WebSocketConnectionOptions.CustomHeaders` and `Clone()` now throw `ArgumentException` from `Set`/`Add`/the indexer for a name that is not a token or a value with CR, LF or NUL; before, they accepted anything. `HttpHeaders.GetValues` and `Names` return read-only snapshots ([API Reference](APIReference.md#uhttpresponse)).
*   **Synchronous I/O on leased connections.** With `SocketIoMode.Saea` or `SocketIoMode.PollSelect`, the synchronous `Read` and `Write` of a connection that you lease from `TcpConnectionPool` throw `NotSupportedException` (before, they blocked a thread on the asynchronous operation). Use `ReadAsync` and `WriteAsync`. Requests, `WebSocketClient` and the default `NetworkStream` mode are not affected. A stream taken directly from `RawSocketWebSocketTransport.ConnectAsync` with `WebSocketConnectionOptions.SocketIoMode` set to `Saea` or `PollSelect` refuses the synchronous calls too.
*   **Idle HTTP/2 connections.** A connection without open streams closes with GOAWAY after `ConnectionPoolOptions.ConnectionIdleTimeout`, and on iOS and Android players the PING before reusing an idle connection is on by default ([Transport](Modules/Transport.md#http2)).
*   **Decompression errors.** A truncated or corrupt `gzip` or `deflate` body is `UHttpErrorType.NetworkError` (retryable), and a decompressed size over the limit, or a bound derived from it, is `LimitExceeded` (not retryable); both were `Unknown`. A body over the HTTP/2 `Http2.MaxResponseBodySize` cap is also `LimitExceeded` now, not `NetworkError`. A raw-DEFLATE body cut before its final block now fails.
*   **Multipart uploads stream.** `AddFileFromDisk` no longer reads the file when it is called: keep the file in place and unchanged until the request completes. `ApplyTo` streams a body with a file from disk, or larger than 1 MiB, so `TryGetBufferedContent` returns `false` for it, and a `RecordReplayTransport` recording made earlier for a disk-file request with a fixed boundary has to be recorded again. The 64 MiB cap of `ApplyTo` and `BuildAsOwner` is gone ([API Reference](APIReference.md#multipart-uploads)).
*   **HTTP/1.1 response limits.** A response over a limit fails with `LimitExceeded` (not retryable), not `NetworkError`; the limits are now properties of `UHttpClientOptions.Streaming` ([Transport](Modules/Transport.md#http11-response-limits)).
*   **Multipart.** In `MultipartFormDataBuilder`, a `"` in a field name or filename is sent as `%22` and a backslash unchanged (before: `\"` and `\\`). `AddField`, `AddFile` and `AddFileFromDisk` throw `ArgumentException` for any control character (U+0000 to U+001F, U+007F), not only CR and LF. A fixed boundary with `( ) , / : = ?` is sent quoted ([API Reference](APIReference.md#multipart-uploads)).
*   **File downloads.** `FileDownloader` resumes a partial only for the same URL string (or the same `DownloadOptions.ResumeKey`) and a `206` that repeats the stored `ETag` or `Last-Modified`; sidecars from older versions are not resumed, and `BasePath` rejects links, junctions and reparse points below the base ([API Reference](APIReference.md#file-downloads)).
*   **JSON.** `LiteJsonSerializer` bounds a document to 1,000,000 values (`MaxNodes`); a fractional number for an integer target throws `JsonSerializationException` ([API Reference](APIReference.md#json-serializers)). In `TurboHTTP.Testing`, a `WithJsonBody<T>` predicate that throws, a missing JSON module or an unsupported `T` now fails the request instead of not matching.
*   **Concurrency and retries.** The request `Timeout` does not cover the wait for a `ConcurrencyInterceptor` permit; use `new ConcurrencyLimiter(perHost, total, maxQueueLength, maxWait)` to bound it ([Interceptors](Modules/Interceptors.md#concurrencyinterceptor)). An HTTP-date `Retry-After` is measured against the response `Date`, and `RetryPolicy.MaxDelay` above about 24.8 days is clamped.
*   **Proxy limits.** `MaxConnectionsPerHost` applies per origin through a proxy (forwarded `http://` requests included), and one proxy endpoint carries at most 32 tunnel and forwarded connections together (or `MaxConnectionsPerHost` when larger) ([Transport](Modules/Transport.md#proxies)).
*   **Transport factory.** `HttpTransportFactory.Register`, `SetForTesting` and `Reset` dispose a default that the previous factory already created: register before you send requests.
*   **Background replay.** Only idempotent requests are queued by default; a POST or PATCH needs `request.WithNonIdempotentBackgroundReplay()` and a server that tolerates a repeat. A stream body is never queued ([Unity](Modules/Unity.md#mobile-networking)).
*   **Unity.** `MainThreadDispatcher.Enqueue` always runs the work on a later frame, also from the main thread. `DecoderRegistry.Initialize` throws `InvalidOperationException` once the registry has bootstrapped. `DownloadToPersistentDataAsync` and `DownloadToTempCacheAsync` replace the destination atomically where the platform supports it, and otherwise keep the previous file until the new one is in place ([Unity](Modules/Unity.md)).
*   **HTTP/1.1 and request validation.** A URI path or query with a raw space, control or non-ASCII character fails with `InvalidRequest`. A throwing request-trailer provider fails the request with `InvalidRequest` and is not retried. When a server answers an upload with an error status before it finished, the client stops sending a streamed body on cleartext connections and returns that response.
*   **Monitor.** Changing **Enable HTTP Monitor** applies to existing Play Mode clients at once. Read `MetricsInterceptor` counters through `Metrics.Snapshot()`.
*   **WebSocket.** `ConnectAsync` throws `ArgumentException` for a relative or non-`ws`/`wss` URI. The timer options (`CloseHandshakeTimeout`, `HandshakeTimeout`, `PingInterval`, `PongTimeout`, `ConnectTimeout`, the reconnect `maxDelay`) accept at most `int.MaxValue` ms. Bridge callbacks raised on the main thread are queued for the next dispatcher drain instead of running inline ([WebSocket](Modules/WebSocket.md)).
*   **WebSocket headers.** `CustomHeaders` with a reserved name or an invalid name or value now fail `ConnectAsync` ([WebSocket](Modules/WebSocket.md#custom-upgrade-request-headers)).

### Android and iOS types exist only on their platform (breaking)

`AndroidCleartextTrafficPolicy`, `AndroidBackgroundWorkBridge` and `AndroidBackgroundWorkConfig` (`TurboHTTP.Unity.Mobile.Android`) exist only in Android builds and the Editor. `IosBackgroundTaskBridge` (`TurboHTTP.Unity.Mobile.iOS`) exists only in iOS builds and the Editor. Code shared with other platforms needs `#if UNITY_ANDROID || UNITY_EDITOR` or `#if UNITY_IOS || UNITY_EDITOR` around each use, the `using` line included:

```csharp
#if UNITY_ANDROID || UNITY_EDITOR
using TurboHTTP.Unity.Mobile.Android;
#endif
using UnityEngine;

static class Startup
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void Register()
    {
#if UNITY_ANDROID || UNITY_EDITOR
        AndroidCleartextTrafficPolicy.EnsureRegistered();
#endif
    }
}
```

The Editor always has both sets of types, so a missing `#if` shows up only as a compile error (CS0234 or CS0246) in the player build of another platform. Projects that use `TurboHTTP.Complete` and name none of these types change nothing.

## Checklist for Migration

1.  [ ] **Instantiation**: Create a single `UHttpClient` instance for your game/service lifetime.
2.  [ ] **Disposal**: Ensure you call `client.Dispose()` when the application quits or the service is destroyed. This stops plugins and disposes what the client owns; with default options the shared transport stays open and idle sockets close after the pool idle timeout, and in-flight requests stop only through their `CancellationToken`.
3.  [ ] **Error Handling**: Switch from checking `.isNetworkError` strings to checking `response.IsSuccessStatusCode` or catching `UHttpException` for network and protocol failures (and for HTTP errors if you call `EnsureSuccessStatusCode`).
4.  [ ] **Response disposal**: dispose every `UHttpResponse` (`using var`), like a `UnityWebRequest`.
