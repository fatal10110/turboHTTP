# Interceptors

Everything that sits between `UHttpClient` and the transport is an `IHttpInterceptor`: retries, caching, redirects, cookies, authentication, logging and metrics are all interceptors, added to `UHttpClientOptions.Interceptors`. Each optional module ships its interceptors in a namespace named after the module (the redirect, cookie, decompression and default-header interceptors live in the `TurboHTTP.Middleware` module).

Interceptors execute in the **order they are listed**: the first entry is the outermost (it sees the request first and the response last).

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Middleware;
using TurboHTTP.Retry;

options.Interceptors.Add(new RedirectInterceptor());
options.Interceptors.Add(new RetryInterceptor());
var client = new UHttpClient(options);
```

| Module (assembly) | Interceptors |
| :--- | :--- |
| Observability (`TurboHTTP.Observability`) | `LoggingInterceptor`, `MetricsInterceptor`, `MonitorInterceptor` |
| Redirects, cookies, decompression (`TurboHTTP.Middleware`) | `RedirectInterceptor`, `CookieInterceptor`, `DecompressionInterceptor`, `DefaultHeadersInterceptor` |
| Auth (`TurboHTTP.Auth`) | `AuthInterceptor` |
| Cache (`TurboHTTP.Cache`) | `CacheInterceptor` |
| Retry (`TurboHTTP.Retry`) | `RetryInterceptor` |
| RateLimit (`TurboHTTP.RateLimit`) | `ConcurrencyInterceptor`, `RateLimitInterceptor` |
| Unity (`TurboHTTP.Unity`) | `AdaptiveInterceptor`, `BackgroundNetworkingInterceptor` (added by `options.UseAdaptiveNetworking(...)` / `options.UseBackgroundNetworking(...)`) |

## Interceptor lifetime

Interceptors belong to the code that creates them. `UHttpClient.Dispose()` leaves the interceptors in
`UHttpClientOptions.Interceptors` alone unless `UHttpClientOptions.DisposeInterceptors` is `true`; then it
disposes every `IDisposable` one, last to first, before an owned transport. `UHttpClientOptions.Clone()`
copies the list but shares the instances, so several clients can use one cache, cookie jar or concurrency
limiter, and disposing one of them does not break the others. Set `DisposeInterceptors = true` only when a
client is the sole user of its interceptors. Interceptors that a plugin contributes belong to the plugin.

A shared `CacheInterceptor` (or one `ICacheStorage` behind several) also shares what it stored: if the clients act for different users or accounts, set `CachePolicy.PartitionKeyProvider` so one identity's responses are never served to another (see [CacheInterceptor](#cacheinterceptor)).

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Cache;

var cache = new CacheInterceptor();
options.Interceptors.Add(cache);
var clientA = new UHttpClient(options);
var clientB = new UHttpClient(options.Clone()); // shares the same CacheInterceptor
clientA.Dispose();                              // clientB keeps using the cache
clientB.Dispose();
cache.Dispose();                                // the creator disposes it
```

## Interceptor order

Canonical order of the first-party interceptors, outermost first:

| # | Interceptor (module) | Why it sits here |
| :--- | :--- | :--- |
| 1 | `LoggingInterceptor`, `MetricsInterceptor` (Observability) | See the request as the caller sent it and the final response. |
| 2 | `RedirectInterceptor` (`TurboHTTP.Middleware`) | Every interceptor below it runs once per hop. |
| 3 | `CookieInterceptor` (`TurboHTTP.Middleware`) | Sends and stores cookies per hop (RFC 6265 section 5). |
| 4 | `AuthInterceptor` (Auth) | Adds `Authorization` before the cache sees the request. |
| 5 | `CacheInterceptor` (Cache) | Must see `Authorization` (RFC 9111 section 3.5). |
| 6 | `RetryInterceptor` (Retry) | Retries only real network attempts, not cache hits. |
| 7 | `DecompressionInterceptor` (`TurboHTTP.Middleware`) | Decodes each attempt's body. |
| 8 | `RateLimitInterceptor` (RateLimit) | Every attempt spends a token, and a request that waits for one holds no concurrency permit. The client does not check this position. |
| 9 | `ConcurrencyInterceptor` (RateLimit) | Holds a permit only while a request is on the wire. |

`UHttpClient` rejects four orders when it is constructed (`ArgumentException`), and when a plugin
registers interceptors (`PluginException`):

- **`CacheInterceptor` outside `AuthInterceptor`.** The cache would never see the `Authorization` header,
  so `CachePolicy.AllowCacheForAuthorizedRequests = false` is bypassed and a per-user response would be
  stored under a user-less key and served to the next user.
- **`CacheInterceptor` outside `RedirectInterceptor`.** The cache would look up the original URL but
  receive the redirect target's response, a different resource.
- **`CacheInterceptor` outside `CookieInterceptor`.** The cache would never see the `Cookie` header, so a
  response that varies on it would be keyed without it.
- **`ConcurrencyInterceptor` outside `RetryInterceptor`.** A permit would be held through every retry
  backoff delay (up to `RetryPolicy.MaxDelay`), starving other requests.

`RedirectInterceptor` and `AuthInterceptor`, `RedirectInterceptor` and `DefaultHeadersInterceptor`, and
`RedirectInterceptor` and `CookieInterceptor`, work in either order: the token and the credential default
headers stay bound to their origin and each hop's cookies are stored for that hop's host.
A hop back to the original origin (A to B to A) carries the `AuthInterceptor` token again, in either order,
and the other origin never gets it. An `Authorization` header that the caller set on the request is not
restored after a hop to another origin stripped it.
`RedirectInterceptor` dispatches each hop only after the previous one has finished, so a
`ConcurrencyInterceptor` inside it releases the hop's permit before the next hop asks for one.

The check uses roles. A custom interceptor takes part by implementing `TurboHTTP.Core.IInterceptorRole`
and returning its `InterceptorRole` (`Redirect`, `Cookie`, `Auth`, `Cache`, `Retry`, `Concurrency`); a
decorator returns the role of the interceptor it wraps. Interceptors without a role are not checked.

**Credential interceptors go outside the cache.** A custom interceptor that adds `Authorization`, a
cookie, an API-key header or any other per-user header must sit before `CacheInterceptor`, and should
declare the `Auth` (or `Cookie`) role so the client enforces it. The cache checks the request as it
leaves the pipeline: it does not store a response when an interceptor inside it added `Authorization`
(unless `AllowCacheForAuthorizedRequests` or the response is `public`), changed a header the response
names in `Vary`, or sent the request to another URL. It can only key a response by headers it sees at
lookup, though, so a credential added inside it never gets a per-user cache entry.

Interceptors added by `UseAdaptiveNetworking` and `UseBackgroundNetworking` go to the front of the
list (adaptive, then background, then yours).

## Redirects

Redirects are followed by `RedirectInterceptor`. Without it in `Interceptors`, a 3xx response is
returned to the caller. A client that sets `FollowRedirects = true` explicitly without the interceptor
writes a one-time warning through the diagnostic sink, because the setting has no effect; a default client
(option left unset) returns 3xx responses silently. Add the interceptor, or set `FollowRedirects = false`.

Whether a request follows redirects, and how many hops it follows, is resolved in this order, first
match wins:

1. The request's own metadata (`RequestMetadataKeys.FollowRedirects` / `MaxRedirects`).
2. `UHttpClientOptions.FollowRedirects` / `MaxRedirects`, only when you assigned them.
3. The `RedirectInterceptor` constructor arguments `defaultFollowRedirects` (default `true`) and
   `defaultMaxRedirects` (default `10`).

So with the options left unset, the snippet below limits every request of the client to 5 redirects;
setting `options.MaxRedirects` as well would override it. When the limit is exceeded, the request
fails with `UHttpException` (`UHttpErrorType.InvalidRequest`).

`AuthInterceptor` does not attach its token to a redirect hop for another origin, neither does
`DefaultHeadersInterceptor` attach its `Authorization`, `Proxy-Authorization` or `Cookie` defaults
(RFC 9110 section 15.4), and `CookieInterceptor` sends each hop only the cookies stored for that hop's
host (RFC 6265 section 5.4). Other headers, such as an `X-Api-Key` set by the caller or as a default,
are forwarded to every hop unless you name them as origin-bound. A named header is removed from a hop
to another origin, and `DefaultHeadersInterceptor` does not add it back as a default there, in either
interceptor order. A hop to another origin also leaves request trailers (`WithRequestTrailers`) with these
names, and `Authorization`, `Proxy-Authorization` and `Cookie` trailers, out of the `Trailer` field and the
trailer section, and so does every later hop, also one back to the first origin. Name the headers for the
whole client in the constructor, or per request with
`RequestMetadataKeys.CrossOriginStrippedHeaders` (a `string` or any `IEnumerable<string>`; names match
case-insensitively):

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); UHttpClient client = null; -->
```csharp
using TurboHTTP.Middleware;

// Client-wide: X-Api-Key stays with the origin it was set for.
options.Interceptors.Add(new RedirectInterceptor(new[] { "X-Api-Key" }));

// One request only:
using var request = client.Get("https://api.example.com/items")
    .WithHeader("X-Api-Key", "secret")
    .WithMetadata(RequestMetadataKeys.CrossOriginStrippedHeaders, new[] { "X-Api-Key" });
```

A redirect that changes the method to GET (301 or 302 after a POST, and 303) drops the request body together with `Expect` and the content headers (`Content-*`, `Digest`, `Last-Modified`). The loop check keys on URL and method, so a URL that is revisited with a different method is not a redirect loop.

A hop that keeps the method (307 and 308, and 301 or 302 for a request other than POST) sends the original request body, not a copy, so `response.Request` shares that body with your request. Do not read the body through `response.Request` after you released the original request: a leased body is back with its owner then, and bytes you change in your own array show up there.

A leased or stream body that an interceptor inside `RedirectInterceptor` put on the last hop (`WithLeasedBody`, `WithStreamBody`) is released when the send ends: `response.Request.Content` keeps its length but no longer its data.

For `SameSite` cookies, a redirect hop is judged against the first request of the chain: it is cross-site when its scheme or its registrable domain differs (`https://app.example.com` to `https://cdn.example.com` is same-site, to `https://other.test` is not). Once a hop is cross-site, so is every later hop of the same chain, even one that returns to the first site: `Strict` cookies are never sent on those hops and `Lax` cookies only on safe methods. A request you mark with `RequestMetadataKeys.IsCrossSiteRequest = true` stays cross-site through its same-origin redirects as well.

The request timeout covers the whole redirect chain by default (`defaultEnforceRedirectTotalTimeout`). A request with `Timeout.InfiniteTimeSpan` has no total budget: each hop keeps its infinite timeout.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Middleware;

options.Interceptors.Add(new RedirectInterceptor(defaultMaxRedirects: 5));
```

## RetryInterceptor

Retries failed requests with exponential backoff. It retries responses whose status is in `RetryPolicy.RetryableStatusCodes` (default 500, 502, 503 and 504; 501, 505 and 511 are not retried) and network/transport failures, waiting before each retry. A buffered response over `MaxBufferedResponseBodySize`, and a body over the HTTP/2 `Http2.MaxResponseBodySize` cap, is `UHttpErrorType.LimitExceeded` and is never retried. A truncated or corrupt `gzip`/`deflate` body is a retryable `NetworkError`; a decompressed size over the limit is `LimitExceeded` and is not retried.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Retry;

options.Interceptors.Add(new RetryInterceptor(new RetryPolicy
{
    MaxRetries = 3,
    InitialDelay = TimeSpan.FromSeconds(1),  // starts with a 1s delay
    BackoffMultiplier = 2.0,                 // 1s -> 2s -> 4s
    MaxDelay = TimeSpan.FromSeconds(30),     // caps the delay between retries
    OnlyRetryIdempotent = true               // GET, HEAD, PUT, DELETE, OPTIONS only
}));
```

`RetryPolicy.Default` and `RetryPolicy.NoRetry` are ready-made policies.

*   **`MaxRetries`**: retry attempts *after* the initial request. Default `3` (four attempts in total). `0` disables retries.
*   **`InitialDelay`**: the delay before the first retry. Default 1 second.
*   **`BackoffMultiplier`**: multiplier applied to the delay after each attempt. Default `2.0`.
*   **`MaxDelay`**: upper limit for the delay between retries. Default 30 seconds. A value above `int.MaxValue` milliseconds (about 24.8 days, the longest delay `Task.Delay` accepts on Mono and IL2CPP) is clamped to that limit, and the property returns the limit.
*   **`OnlyRetryIdempotent`**: if `true`, POST and PATCH are never retried, which avoids duplicate side effects. Default `true`.
*   **`UseJitter`**: randomizes each delay. Default `true`.
*   **`RetryableStatusCodes`**: the response statuses that are retried. Default 500, 502, 503 and 504. It also accepts 408 and 429, which are not in the default set; any other code outside 500-599 throws `ArgumentOutOfRangeException`. `UHttpError.IsRetryable()` does not read this set: for an `HttpError` it is true only for 500, 502, 503 and 504, so 408 and 429 are retryable only through a `RetryPolicy` that lists them.

*Request-level timeouts apply to each attempt independently, not as a total budget.*

**`Retry-After`:** a response with a status in `RetryableStatusCodes` and a `Retry-After` header (delta-seconds, or an HTTP-date in IMF-fixdate, RFC 850 or asctime form; other date formats such as ISO 8601 are ignored) raises the next delay to the server's value, but never above `MaxDelay`. When `Retry-After` is greater than `MaxDelay` (including a value past `int.MaxValue` seconds), the interceptor does not wait and does not retry: it returns that response (status, headers including `Retry-After`, and body) to the caller immediately and records a `RetryAfterExceedsMaxDelay` timeline event. A hostile or misconfigured server therefore cannot park a call for longer than `MaxDelay` per retry; raise `MaxDelay` if you want to honor longer server-requested pauses automatically.

An HTTP-date `Retry-After` is measured against the `Date` header of the same response, so a skewed local clock does not change the wait (RFC 9110 section 10.2.3). The local clock is used only when the response has no valid `Date`.

The body of a response that is about to be retried is not read to its end: the transport drains at most 64 KiB to keep the connection reusable and otherwise closes the HTTP/1.1 connection or resets the HTTP/2 stream.

## CacheInterceptor

An RFC 9111 client-side cache: it stores and serves responses based on `Cache-Control`, `ETag`, `Last-Modified` and `Vary`, and revalidates stale entries with conditional requests.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Cache;

options.Interceptors.Add(new CacheInterceptor(new CachePolicy
{
    EnableRevalidation = true,           // conditional GET (If-None-Match / If-Modified-Since) when stale
    DoNotCacheWithoutFreshness = true,   // only cache responses that carry explicit freshness (max-age, Expires)
    EnableHeuristicFreshness = false,    // opt in to a heuristic lifetime (10% of Date - Last-Modified)
    AllowPrivateResponses = true,
    Storage = new MemoryCacheStorage(maxEntries: 200)
}));
```

*   **`EnableCache`**: master switch. Default `true`.
*   **`EnableRevalidation`**: revalidate expired entries with `If-None-Match` or `If-Modified-Since`. Default `true`.
*   **`DoNotCacheWithoutFreshness`**: responses with neither explicit freshness (`max-age`, `s-maxage` or `Expires`) nor a heuristic lifetime are not stored. Default `true`. When `false` and the response gets no heuristic lifetime, it has a freshness lifetime of zero, as with `max-age=0`: it is stored only if it carries a validator (`ETag`, or a `Last-Modified` that is an HTTP-date; any other `Last-Modified` is not a validator) and is revalidated before every reuse, never served as a `HIT`.
*   **`EnableHeuristicFreshness`** (default off) works on its own: a response without explicit freshness, with a `Last-Modified` and a heuristically cacheable status (200, 203, 204, 300, 301, 308, 404, 405, 410, 414, 501) is fresh for 10% of the time between `Last-Modified` and `Date` (RFC 9111 section 4.2.2), and is stored whatever `DoNotCacheWithoutFreshness` says. **`HeuristicFreshnessLifetime`** (default one minute) is the upper bound of that lifetime, not a fixed value; before, it was the lifetime itself.
*   **`AllowCacheForAuthorizedRequests`**, **`AllowSetCookieResponses`**, **`AllowVaryCookie`**, **`AllowVaryAuthorization`**: all default `false`; per-user responses are not stored unless you opt in.
*   **`VariantIndexCapacity`**: the number of URIs whose stored `Vary` variants the interceptor tracks in memory. Default `0`: automatic, the entry limit of a `MemoryCacheStorage` assigned as `Storage`, else 4096. Beyond the bound, the least recently used URI leaves the index. With an explicit value, or with a `MemoryCacheStorage`, its `Vary` variants (not its unvaried response) are removed from storage, so no variant stays that an unsafe-method invalidation could not reach. With the automatic value and a storage that is not a `MemoryCacheStorage`, the eviction leaves the storage alone and the variants stay reachable through the variant record. Set it to the entry limit of a custom `ICacheStorage`, or of a storage that decorates a `MemoryCacheStorage`, so the index removes nothing the storage would still keep. A negative value throws `ArgumentOutOfRangeException`; it is read once, when the interceptor is constructed.
*   **`InvalidateOnUnsafeMethods`**: a successful POST, PUT, PATCH or DELETE invalidates the cached entry for its URL. Default `true`.
*   **`Storage`**: an `ICacheStorage`; defaults to an in-memory `MemoryCacheStorage` (100 entries, 10 MB). The interceptor copies the policy when it is constructed, so later changes to the policy object do not affect it. The default storage a policy creates is owned by the first interceptor built from that policy and is disposed with it.
*   **`AddXCacheHeader`**: add an `X-Cache` header (`HIT`, `STALE`, `REVALIDATED`, or `MISS` for the `504` answer to `only-if-cached`) to a response the cache answers. Default `true`; set it to `false` to turn the header off. An `X-Cache` the stored response already carries, from the origin or a CDN, is preserved and never replaced.
*   **`AddCacheStatusHeader`**: append an RFC 9211 `Cache-Status` member to each response that passes the cache (see Provenance). Default `false`; independent of `AddXCacheHeader`.
*   **`PartitionKeyProvider`**: a `Func<UHttpRequest, string>` that returns the cache partition of a request, for example the signed-in user's or account's id. Default `null`: every request shares one partition. The partition is part of the cache key (RFC 9111 section 2), so a response stored for one partition is never returned to another. A `null` or empty result selects the shared partition. An unsafe request (POST, PUT, PATCH, DELETE) invalidates the target in its own partition and in the shared one only; other partitions' entries stay until they expire, are replaced or the storage is cleared. The delegate runs once per cacheable or unsafe request on the calling thread: keep it fast and thread-safe.

When one `CacheInterceptor` or one storage serves several identities (users, accounts, tenants) on the same device, set `PartitionKeyProvider`, or call the interceptor's `ClearAsync` when the identity changes (for example on logout). Without it, responses a cache may store for several users share one entry per URL and `Vary` combination.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); string currentUserId = ""; -->
```csharp
using TurboHTTP.Cache;

options.Interceptors.Add(new CacheInterceptor(new CachePolicy
{
    PartitionKeyProvider = request => currentUserId
}));
```

**Removing entries from code.** `CacheInterceptor.InvalidateAsync(uri, cancellationToken)` removes every stored response of one absolute URI (GET and HEAD, all `Vary` variants; the query is significant, the fragment is ignored), and `CacheInterceptor.ClearAsync(cancellationToken)` clears the whole `Storage`, including what other interceptors sharing it stored. Keep a reference to the interceptor you add to the options. In both cases a response to a request sent before the call is not stored afterwards, also by another interceptor that shares the `ICacheMetadataStorage` object (see **Custom storage** below), and a request being answered from the cache meanwhile may still get the old response. The token only stops waiting; the removal still runs. The returned task fails with the storage's exception when a storage call failed. Prefer these over calling the storage directly, which neither waits for stores in progress nor stops a late one.

<!-- snippet: with CacheInterceptor cache = null; CancellationToken ct = default; -->
```csharp
using System;
using TurboHTTP.Cache;

await cache.InvalidateAsync(new Uri("https://api.example.com/items"), ct);
await cache.ClearAsync(ct);
```

With a `PartitionKeyProvider`, `InvalidateAsync` covers every partition. A storage cannot be searched by URI, so a response of a partition the interceptor does not track at the time of the call is not used any more, but may stay in the storage until that partition requests the URI again. Only this interceptor, and those sharing its `ICacheMetadataStorage` object at that time, know that: another one on the same storage, for example after a restart, can still use the response. `ClearAsync` removes those responses too.

**Storage keys are hashes.** The `Vary` request-header values and the partition id reach storage keys, `CacheEntry.Key` and `CacheEntry.VaryKey` only as truncated SHA-256 hashes, never as raw values. A custom `ICacheStorage` that uses keys as file names or database keys can rely on them being short and free of header or user data; it must still treat them as opaque.

**Upgrading.** A persistent `ICacheStorage` written by an earlier version may still hold entries keyed by raw `Vary` values. They are no longer looked up (so they are never served), but they stay subject to invalidation and eviction until then. Call `CacheInterceptor.ClearAsync` (or `ICacheStorage.ClearAsync` where no interceptor uses the storage) once after upgrading to purge them right away.

**Request directives.** The request's `Cache-Control` is honored (RFC 9111 section 5.2.1): `no-cache` (and `Pragma: no-cache`) validates a stored response before use, `no-store` keeps the response out of the cache, `max-age` and `min-fresh` accept a stored response only while its age and remaining freshness fit (otherwise it is validated), and `only-if-cached` never contacts the network and answers a request without a usable stored response with `504`. `max-stale[=N]` makes the cache serve a stale stored response without validating it, marked `X-Cache: STALE`, while its staleness (the time since it expired) is at most N seconds, or at any staleness without an argument; an invalid argument accepts no staleness. It never applies to a stored response with `no-cache` or `must-revalidate`, to a request with `no-cache`, past the request's `max-age`, or together with `min-fresh`. With `only-if-cached`, a response within `max-stale` is served instead of the `504`. It works whatever `EnableRevalidation` says. A request whose `Host` header differs from its URI authority bypasses the cache: it is neither answered from nor stored in it.

**Provenance.** Whatever `AddXCacheHeader` says, a response the cache answers itself records its provenance (`HIT`, `STALE`, `REVALIDATED` or `MISS`) in the request context under `CacheInterceptor.ProvenanceStateKey`: read it with `context.GetState<string>(CacheInterceptor.ProvenanceStateKey)` in an interceptor placed outside the cache. The key is absent for a response that came from the network.

With `AddCacheStatusHeader = true`, each response that passes the cache also gets a `Cache-Status` member named `TurboHTTP` (RFC 9211), appended after the members an origin or CDN already sent; read the whole list with `Headers.GetCombined("Cache-Status")`:

*   `TurboHTTP; hit; ttl=60`: served from the cache without contacting the server. `ttl` is the remaining freshness in seconds, negative for a stale response (served while revalidating, or accepted by the request's `max-stale`); it is left out when the entry has no expiry.
*   `TurboHTTP; fwd=stale; fwd-status=304` (or `fwd=request`): the server validated the stored response, which was then served.
*   `TurboHTTP; fwd=` and a reason: the response came from the server. `miss` (no usable stored response), `stale` (the stored response needed validation), `request` (the request's `Cache-Control` or `Pragma` refused a fresh stored response), `method` (the method is not cacheable) or `bypass` (the cache is off or does not handle such requests, for example with `Range`).

The `504` answer to `only-if-cached` gets no member. The member never contains the cache key or any part of the URL, is not stored with the response, and `X-Cache` is unchanged.

**HTTP dates.** `Expires` and `Date` must be RFC 9110 HTTP-dates (IMF-fixdate, RFC 850 or asctime form). A value in any other format, such as `2030-01-01`, is invalid. An invalid `Expires` is treated as already expired, so the response is stale, and an invalid `Date` is replaced by the time the response was received (RFC 9110 section 6.6.1; RFC 9111 section 5.3).

**Clock.** Freshness and `Age` use the later of the wall clock and a monotonic clock measured from when this process stored the entry, so moving the device clock back neither extends an entry's freshness nor lowers its `Age`.

**Disposal.** `CacheInterceptor` implements `IDisposable` and `IAsyncDisposable`. Stores, stale-while-revalidate revalidations and invalidations continue in the background after the response reaches the caller. `Dispose()` cancels them, with one exception: the removals for an unsafe method (POST, PUT, PATCH, DELETE) that got a non-error response are cancelled only in a storage the interceptor created itself. In a storage you pass in through `CachePolicy.Storage` they still run, also when that response arrives after the dispose, because another interceptor may use the storage (RFC 9111 section 4.4). The removals of `InvalidateAsync` and `ClearAsync` are cancelled in any storage. A storage the interceptor created is disposed once the background work has drained (at most 5 seconds), and `await DisposeAsync()` waits for that drain. A storage you pass in stays yours: dispose it after `DisposeAsync` has completed and the unsafe requests in flight have finished, so that no background store or removal reaches a disposed storage.

**Custom storage.** The interceptor never calls an `ICacheStorage` while it holds one of its own locks. Writes and removals of one cache key run one at a time, in order, so a slow or blocking storage call delays only the requests of its own key. An entry returned by `MemoryCacheStorage.GetAsync` is read-only; use `CacheEntry.Clone()` to get one you can change.

A storage that does not keep bodies above a size may also implement `ICacheStorageLimits` (`long MaxEntryBodyBytes`; `long.MaxValue` when it has no limit, never negative; read once, when the interceptor is constructed). The interceptor applies the smaller of it and `CachePolicy.MaxCacheableResponseBodyBytes` (default 8 MiB). When the storage's limit is the smaller one, a storable response above it reaches you without being copied for the cache, and the stored responses it supersedes are removed. `MemoryCacheStorage` implements it; a storage that wraps another one should report the limit of the wrapped one.

A storage may also implement `ICacheMetadataStorage`: `GetMetadataAsync` returns an entry without its body (`CacheEntry.WithoutBody(bodyLength)`, which sets `IsMetadataOnly`), and `TryReplaceAsync(key, expected, replacement)` replaces or removes an entry only while the stored one still equals `expected` (same `CachedAtUtc`, `ETag` and body bytes), as one atomic step. The interceptor then decides freshness, revalidation and removal on metadata and reads a body with `GetAsync` only to serve or freshen an entry. Several `CacheInterceptor` instances can share one storage only if it implements this interface: without it the last writer wins and `Vary` variants can be lost, so use one interceptor per storage. The interface is looked for once, when the interceptor is constructed, and a wrapping storage should implement it when the wrapped one does. `MemoryCacheStorage` implements it. Interceptors given the same `ICacheMetadataStorage` object also share their invalidation times: after an unsafe method that invalidates, `InvalidateAsync` or `ClearAsync` through one of them, the responses to requests still in flight in the others are not stored. This needs the very same object: interceptors in other processes, or behind separate wrapper objects over one store, are not covered.

There is no default TTL: an entry lives exactly as long as the response's own freshness allows. Lifetimes (`max-age`, `s-maxage`, `stale-while-revalidate`, `Age`) larger than 2147483648 seconds (about 68 years) are treated as 2147483648 seconds (RFC 9111 section 1.2.2).

## Auth, logging and metrics

`AuthInterceptor` is documented in [Auth](Auth.md). A request with the metadata key `RequestMetadataKeys.SkipAuth` set to `true` is sent without a credential from it.

`AuthInterceptor` sends its token only over `https` or to a loopback host unless `AuthInterceptorOptions.AllowCleartext` is `true`; the samples in this documentation use `https` URLs for that reason.

`LoggingInterceptor` writes request and response lines to a callback you provide. `Authorization`, `Cookie` and similar headers are redacted (`RedactionPolicy.Default`). To write header values unredacted, pass a policy that names no header, for example `redactionPolicy: new RedactionPolicy(Array.Empty<string>())`; the constructor with `redactSensitiveHeaders` is obsolete. What it writes is sanitized: control characters in body previews, error text and header values are escaped (`\r`, `\n`, `\x1b`, ...), so a peer cannot forge log lines or terminal escape sequences. With `logBody: true` a body preview is the first 500 bytes. A binary body (a binary content type or a NUL byte in the preview) is shown as `<binary N bytes>` instead. Bodies are still not redacted: leave `logBody` off wherever bodies can carry secrets.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Observability;

options.Interceptors.Insert(0, new LoggingInterceptor(
    log: Debug.Log,
    logLevel: LoggingInterceptor.LogLevel.Detailed,
    logHeaders: true,
    logBody: false));
```

**Redaction defaults.** `RedactionPolicy.Default` (used by `LoggingInterceptor`, `MonitorInterceptor`, the HTTP Monitor and its exports) treats a header as sensitive when its name is on the default list or contains `auth`, `token`, `secret`, `session`, `signature` or `password`, or ends in `-key`, case-insensitively. So `X-Access-Token`, `Ocp-Apim-Subscription-Key` and `PRIVATE-TOKEN` are redacted without being listed. The pattern also matches some harmless names (`X-Session-Id`, `Idempotency-Key`); `RedactionPolicy.WithoutSensitiveHeaders(name)` opts a name out, and `WithSensitiveHeaders(name)` opts it back in. A policy built from an explicit header list keeps exact-name matching, and `RedactionPolicy.None` redacts nothing. In redacted URLs the fragment is dropped (it is never sent and may carry `#access_token=`), and a query component without a key (`?secretvalue`) is shown as `[REDACTED]`.

`LogLevel` is `None`, `Minimal`, `Standard` (the default) or `Detailed`:

| Level | Writes |
| :--- | :--- |
| `Minimal` | The request line, the response line `<- METHOD url -> status`, and error lines without the elapsed time. |
| `Standard` | Adds the completion line `<= METHOD url completed in Nms (B bytes)` and the elapsed time on error lines. |
| `Detailed` | Adds headers and the body preview when enabled. The status code is not printed twice. |

`MetricsInterceptor` aggregates counters in `HttpMetrics`:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Observability;

var metrics = new MetricsInterceptor();
options.Interceptors.Insert(0, metrics);

// later
var snapshot = metrics.Metrics.Snapshot();
Debug.Log($"{snapshot.TotalRequests} requests, " +
          $"{snapshot.FailedRequests} failed, " +
          $"{snapshot.AverageResponseTimeMs:F0} ms average");
metrics.Reset();
```

Read the counters through `metrics.Metrics.Snapshot()`, not the `HttpMetrics` fields: the counters are 64-bit values, and the snapshot reads them atomically, also on 32-bit IL2CPP where a plain read can tear.

`HttpMetrics.RequestsByHost` tracks at most 100 hosts by name (`HttpMetrics.MaxTrackedHosts`); requests to later hosts are counted under the key `"(other)"` (`HttpMetrics.OtherHostsKey`), so the dictionary stays bounded however many hosts are requested. `Reset()` clears both.

`MonitorInterceptor` captures requests and responses. `new MonitorInterceptor()` uses the shared store behind the static `MonitorInterceptor` members, which the Editor HTTP Monitor window shows. To capture one client with its own settings, pass it a `MonitorCaptureStore`:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Observability;

var store = new MonitorCaptureStore { MaxTotalCaptureBytes = 8 * 1024 * 1024 };
options.Interceptors.Add(new MonitorInterceptor(store));
```

A store has its own settings (redaction on by default), history (`GetHistorySnapshot`, `OnRequestCaptured`) and byte budget, so the memory bound of the process is the sum over its stores. It captures while `CaptureEnabled` is `true` (the default), with no window attached. The window does not show a client that captures only into its own store. A store also has its own `DiagnosticLogger` and `HeaderValueTransform`, and the 30-second throttle of capture-failure messages is per store.

The two static hooks below apply to the shared store only; the note on capture budgets holds for every store:

*   `MonitorInterceptor.DiagnosticLogger`: receives throttled capture-failure messages. While it is unset, they reach the TurboHTTP diagnostics sink (`UHttpDiagnostics.SetSink`, a Unity console warning by default). Messages carry exception type names only, never exception text, which can hold URLs or header values.
*   `MonitorInterceptor.HeaderValueTransform`: runs after `RedactionPolicy` and receives the already redacted value, so it can mask further but never reveal a masked value.
*   Bodies in capture count against `MaxTotalCaptureBytes` while they are still being captured, not only once they are in the history, and a streamed body that looks binary buffers only `BinaryPreviewBytes`. A body counts as binary by its media type: `image/`, `video/`, `audio/` and `font/` types, and `application/octet-stream`, `x-protobuf`, `vnd.unity`, `pdf`, `zip`, `gzip` and `wasm`; a structured suffix such as `+json` stays text. Without a deciding media type a NUL byte in the first 512 bytes marks it binary.

## RateLimitInterceptor

Limits how many requests are sent per time window. By default each host has its own token bucket: it holds up to `maxRequests` tokens, starts full and gets one back every `timeWindow / maxRequests`. A host that was idle can therefore take a burst of `maxRequests` requests and then the steady rate, so one window can carry close to twice the limit; for a server that counts fixed windows strictly, configure half of its limit.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.RateLimit;

options.WithRateLimit(maxRequests: 60, timeWindow: TimeSpan.FromMinutes(1));
```

Call `WithRateLimit` after adding your other interceptors, `RetryInterceptor` in particular: it inserts the limiter before the first concurrency interceptor, or at the end of the list. Behind `RedirectInterceptor` every hop spends a token, and behind `CacheInterceptor` a cache hit spends none. Clients that share a `RateLimitInterceptor` instance share its buckets.

A request that finds no token is not sent and fails with a `RateLimitExceededException` (`UHttpErrorType.LimitExceeded`, which `RetryInterceptor` does not retry). Its `RetryAfter` says when a token is expected, and is null for a policy with `maxRequests: 0`, which admits nothing. To wait instead, and to give routes their own buckets, pass a `RateLimitPolicy`:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.RateLimit;

options.WithRateLimit(new RateLimitPolicy(
    maxRequests: 10,
    timeWindow: TimeSpan.FromSeconds(1),
    behaviorWhenLimited: RateLimitBehavior.Wait,
    maxWaitTime: TimeSpan.FromSeconds(5),
    keySelector: request => request.Uri.AbsolutePath.StartsWith("/search", StringComparison.Ordinal) ? "search" : "other"));
```

*   **Defaults** of `RateLimitPolicy`: 60 requests per minute and host, `RateLimitBehavior.Reject`, a `maxWaitTime` of 30 seconds and a `maxRetryAfterPause` of one minute.
*   **Waiting:** a request waits at most `maxWaitTime` and at most its own `Timeout`, and one whose token would come later is refused at once. The request `Timeout` itself starts after the wait, in the transport.
*   **Buckets:** `perHost: false` shares them across hosts. `keySelector` gives each route its own bucket; a selector that returns null exempts the request. It runs for every attempt on the sending thread, so keep it quick and thread-safe, and return a small set of values: when 1024 buckets are in use at once, further keys share one bucket.
*   **Exemption:** `request.WithMetadata(RateLimitInterceptor.ExemptMetadataKey, true)` sends a request without a token, and a 429 to it pauses nothing.

**429 responses.** A 429 with `Retry-After` pauses the bucket of the request, at most `maxRetryAfterPause` (`TimeSpan.Zero` ignores the header), and reaches the caller unchanged. `RetryInterceptor` retries a 429 only when `RetryPolicy.RetryableStatusCodes` lists it and `Retry-After` is not above `RetryPolicy.MaxDelay`. The retry needs a token like every attempt. It goes out when its retry delay is over (never before `Retry-After`) if the bucket has a token then; otherwise it is refused, or with `RateLimitBehavior.Wait` waits for one as above. When the 429 of another request has extended the pause meanwhile, the retry waits for that too, also with `RateLimitBehavior.Reject`, at most `maxRetryAfterPause` and the request's `Timeout`. Apart from that, `Reject` waits only for a pause that ends within 50 ms and leaves a token free.

The limiter has not yet been run on IL2CPP players, and its behavior across a device sleep is not recorded (#1950).

## ConcurrencyInterceptor

Limits how many requests are on the wire at once, queueing the rest until a permit frees up. It is a concurrency limiter, not a requests-per-minute rate limiter (that is [`RateLimitInterceptor`](#ratelimitinterceptor)). A request first waits for a permit of its host, then for one of the global limit, so requests queued behind a busy host do not hold global permits and requests to other hosts still go out.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.RateLimit;

options.Interceptors.Add(new ConcurrencyInterceptor(maxConnectionsPerHost: 6, maxTotalConnections: 64));
```

The request `Timeout` does not cover the wait for a permit: it starts in the transport, after the permit, and by default the wait is unbounded. To bound it, build a `ConcurrencyLimiter` with a queue length and a longest wait and pass it to the interceptor. A call that would wait while `MaxQueueLength` calls already wait (across all hosts) fails with `UHttpErrorType.LimitExceeded`, and a wait that reaches `MaxWait` fails with `UHttpErrorType.Timeout`. With `MaxWait` set, the interceptor also ends the wait at the request's own `Timeout` when that is shorter. Pass `0` as `maxQueueLength` for an unbounded queue, and `Timeout.InfiniteTimeSpan` as `maxWait` for no time bound.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.RateLimit;

var limiter = new ConcurrencyLimiter(
    maxConnectionsPerHost: 6,
    maxTotalConnections: 64,
    maxQueueLength: 200,
    maxWait: TimeSpan.FromSeconds(20));
options.Interceptors.Add(new ConcurrencyInterceptor(limiter));
```

To hold a permit outside the interceptor, acquire a lease and dispose it when the work is done; disposing releases the host and the global permit exactly once, and a failed or cancelled acquire holds nothing:

<!-- snippet: with ConcurrencyLimiter limiter = null; CancellationToken ct = default; -->
```csharp
using TurboHTTP.RateLimit;

using (await limiter.AcquireLeaseAsync("api.example.com", ct))
{
    // at most MaxConnectionsPerHost of these run per host, MaxTotalConnections in total
}
```

`ConcurrencyLimiter.Release(string)` is obsolete: use `AcquireLeaseAsync`. It is kept for compatibility and does nothing without a held permit, but it is keyed by host, so an extra call frees a permit another caller holds. `AcquireAsync` is obsolete too: it returns nothing that ties the permit to the call. `RequestQueue<T>` hands out items that were queued before a graceful `Shutdown`, and an `Enqueue` that races a `Shutdown` throws.

## Redirect-adjacent interceptors

*   **`CookieInterceptor`** keeps a `CookieJar` (RFC 6265): `options.Interceptors.Add(new CookieInterceptor());` The jar is exposed as `Jar`. `new CookieJar(maxCookiesPerDomain: 50, maxTotalCookies: 3000, isPublicSuffix: null)` bounds it: `maxCookiesPerDomain` counts per registrable domain (public suffix plus one label), so `a.example.com`, `b.example.com` and `example.com` share one budget, while IP hosts count per exact address. It is enforced before `maxTotalCookies` (RFC 6265 section 5.3), evicting that domain's least recently used cookies, so one site cannot evict the cookies of other sites. By default the jar decides what a public suffix is with the bundled Public Suffix List (ICANN and private sections, `TurboHTTP.PublicSuffix` module, about 45 KB compressed, decoded when the first cookie is stored): a `Domain` attribute naming a public suffix, such as `co.uk`, `s3.amazonaws.com` or `nsw.edu.au`, is rejected, or stored host-only when it equals the request host. The list also drives the per-domain grouping above. Define `TURBOHTTP_NO_PUBLIC_SUFFIX_LIST` (Player Settings > Scripting Define Symbols) to leave the list out of the build; the jar then uses a small built-in list of common suffixes. An `isPublicSuffix` predicate passed to `new CookieJar(...)` replaces both lists (it is no longer checked in addition to them): it receives a lower-case domain in A-label form. It is called on the thread that stores the cookies, outside the jar's lock, so calls can run on several threads at once, and also for cookies the jar then ignores; it must be fast and thread-safe and must not call back into the jar. Hosts and `Domain` attributes are compared in their A-label (punycode) form, so a cookie set by `https://bücher.example` with `Domain=xn--bcher-kva.example` is stored and sent back; `GetDomainCount` and `Remove` accept either spelling. Attributes follow RFC 6265 section 5.2: an empty or bare `Domain` makes the cookie host-only, the last `Domain`, `Path`, valid `Expires` and valid `Max-Age` win, and `Max-Age` must match `-?DIGIT+` (`+5` is ignored). A refreshed cookie keeps its position in the `Cookie` header. `CookieJar.Dispose` is safe while requests run: a response that arrives afterwards is delivered and its cookies are dropped.
*   **`DecompressionInterceptor`** decodes `gzip` and `deflate` bodies with a bound on the decompressed size (the `maxDecompressedBodySizeBytes` constructor argument, 32 MB by default), which also caps the compressed input. The bound applies to buffered and streamed responses alike and is independent of `UHttpClientOptions.MaxBufferedResponseBodySize`: raising that option does not raise it, and a streamed body fails mid-read, after the bytes below the bound were delivered. Exceeding it fails with `LimitExceeded` and a message that names the limit. `new DecompressionInterceptor(automaticDecompression: false)` passes requests and responses through untouched (no `Accept-Encoding`, no decoding). A truncated or corrupt body, including a raw-DEFLATE body cut before its final block, fails with `UHttpErrorType.NetworkError` (retryable); exceeding the size limit, or a bound derived from it, fails with `LimitExceeded` (not retryable). Both were `Unknown` before. An empty `gzip` or `deflate` body of unknown length decodes as an empty body, and up to 64 KiB after the last `gzip` member is ignored. It does not decode a download that `FileDownloader` resumes (see [APIReference](../APIReference.md#file-downloads)). The codings of every `Content-Encoding` field line are combined in order; a response naming any other coding (such as `br`) is passed through undecoded. At most 3 stacked codings are decoded (`identity` does not count): a longer chain fails with a `UHttpException` before decoding starts, and the inner layers of a stacked chain may produce at most 3 times the size bound in total.
*   **`DefaultHeadersInterceptor`** adds headers to every request, optionally overriding the ones already set. It copies the headers when it is created: changing the collection afterwards has no effect, so create a new interceptor to change the defaults. `Authorization`, `Proxy-Authorization` and `Cookie` defaults are added only for the origin of the request's first hop, never to a redirect hop for another origin.

## Saving and restoring cookies

The `CookieJar` lives in memory. To keep a login across restarts, copy the cookies out with `Jar.CreateSnapshot()`, store them, and put them back with `Jar.RestoreSnapshot(...)`:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); IReadOnlyList<CookieSnapshotEntry> loaded = null; -->
```csharp
using System.Collections.Generic;
using TurboHTTP.Middleware;

var cookies = new CookieInterceptor();
options.Interceptors.Add(cookies);

// After a restart: load the stored entries (your code), then restore them.
cookies.Jar.RestoreSnapshot(loaded);

// Before the client is disposed: serialize these entries, encrypt and store them.
IReadOnlyList<CookieSnapshotEntry> snapshot = cookies.Jar.CreateSnapshot();

// On logout: empty the jar and delete the stored snapshot.
cookies.Jar.Clear();
```

*   **A snapshot holds credentials,** `Secure` and `HttpOnly` cookies included: anyone who reads it can act as the signed-in user. Store it only encrypted with a key the platform protects (iOS Keychain, Android Keystore, Windows DPAPI). Do not write it to `PlayerPrefs`, to a plain file (`Application.persistentDataPath` included, which device backups can copy), to logs, analytics or crash reports, or to source control.
*   **Session cookies** (without an expiry time) are left out unless you call `CreateSnapshot(includeSessionCookies: true)`.
*   **Restoring** follows the rules of `Set-Cookie`: an entry replaces the stored cookie with the same name, domain and path, other cookies stay, and the jar's limits apply. Call `Clear()` first to replace the whole content. An expired entry, or one no server could have set, is skipped; so is a non-`Secure` entry that would shadow a `Secure` cookie already in the jar. The checks cannot tell whether the server did set a cookie, so protect the stored snapshot against changes as well as against reading.
*   **Disposal.** A `CookieInterceptor` that created its own jar disposes it, so take the snapshot before you dispose the interceptor (with `DisposeInterceptors`, before you dispose the client).

## Adaptive and background networking

Both live in the `TurboHTTP.Unity` module; see [Unity](Unity.md) and PlatformNotes.

## Writing your own interceptor

An interceptor wraps the next stage of the pipeline. [Writing an interceptor](WritingInterceptors.md) explains how to change a request, send it again and handle the response, with the ownership and thread rules you have to follow.

```csharp
using System.Diagnostics;
using TurboHTTP.Core;

public sealed class TimingInterceptor : IHttpInterceptor
{
    public DispatchFunc Wrap(DispatchFunc next)
    {
        return async (request, handler, context, cancellationToken) =>
        {
            var watch = Stopwatch.StartNew();
            try
            {
                await next(request, handler, context, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                UnityEngine.Debug.Log($"{request.Method} {request.Uri} took {watch.ElapsedMilliseconds} ms");
            }
        };
    }
}
```
