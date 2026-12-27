# TurboHTTP API Reference

API documentation for TurboHTTP. Every C# snippet in this documentation is compiled against the current API by the repository's CI (`Tools~/ci/shadow_build.py`), except the custom serializer example under [JSON serializers](#json-serializers), which needs your own serializer type. `Tools~/ci/doc_snippets.py` lists every block the build skips and why.

Snippets assume the usual Unity script header (`using System; using System.Threading; using System.Threading.Tasks; using UnityEngine; using TurboHTTP.Core;`); module namespaces are shown explicitly. `MyDto` / `MyData` stand for your own data classes.

## Table of Contents

*   [Module Deep Dives](#module-deep-dives)
*   [Core Classes](#core-classes)
    *   [UHttpClient](#uhttpclient)
    *   [UHttpRequest](#uhttprequest)
    *   [UHttpResponse](#uhttpresponse)
    *   [UHttpStreamingResponse](#uhttpstreamingresponse)
    *   [UHttpClientOptions](#uhttpclientoptions)
*   [Extension Methods](#extension-methods)
*   [Interceptors](#interceptors)
*   [Error Handling](#error-handling)
*   [Advanced Features](#advanced-features)

---

## Module Deep Dives

*   [Core](Modules/Core.md)
*   [Transport (TLS, proxies, HTTP/2)](Modules/Transport.md)
*   [WebSocket](Modules/WebSocket.md) (the Phase 18a features are experimental: extensions and permessage-deflate, `ReceiveAllAsync`, metrics, health monitoring, HTTP CONNECT proxy tunneling and the typed serializers; not yet device-verified on IL2CPP, #104)
*   [Unity Integration](Modules/Unity.md)
*   [UniTask Support](Modules/UniTask.md)
*   [Authentication](Modules/Auth.md)
*   [Interceptors](Modules/Interceptors.md)
*   [Writing an interceptor](Modules/WritingInterceptors.md)
*   [Parallel requests](Modules/Parallel.md)
*   [Testing](Modules/Testing.md)

---

## Core Classes

### UHttpClient

Main HTTP client class. Thread-safe and reusable. **Create one instance per application or module** and dispose it when you are done.

`UHttpClient` is sealed and implements `IDisposable` and `IAsyncDisposable`. Prefer `await client.DisposeAsync()`: it waits for every plugin's `ShutdownAsync` (each bounded by `PluginShutdownTimeout`) before it disposes owned interceptors and the owned transport. `Dispose()` never blocks: it starts plugin shutdown without waiting and disposes the owned components at once. `DisposeAsync()` awaits each owned interceptor and an owned transport that implements `IAsyncDisposable` through its `DisposeAsync()`, one after the other, before it disposes the next; `Dispose()` calls `IDisposable.Dispose` only and skips a component that implements only `IAsyncDisposable`.

**What the client owns.** A client created with default options (no `Transport`, and no `TlsBackend`, `ConnectionPool`, `Http2` or `Streaming` override, an assigned option counting as an override even at its default value) uses the shared `HttpTransportFactory.Default` transport and does **not** own it: disposing the client closes no connection and cancels no in-flight request, and idle pooled sockets stay open until the pool idle timeout (`ConnectionPoolOptions.ConnectionIdleTimeout`: 2 minutes in the Editor and on desktop, 45 seconds on iOS/Android). A client with a non-default `TlsBackend`, or any assigned `ConnectionPool`, `Http2` or `Streaming` option (even one set to its default value), owns the transport it created and disposes it. A `Transport` you set yourself is disposed only when `DisposeTransport` is `true`. To stop in-flight requests, cancel the `CancellationToken` you passed to them.

`TurboHTTP.Complete` registers the shared default transport at startup. With the `TURBOHTTP_NO_BOOTSTRAP` define that assembly is left out, and you register the transport yourself ([Modules and manual registration](Modules/ModulesAndRegistration.md#leaving-turbohttpcomplete-out-turbohttp_no_bootstrap)).

**Constructor:**

```csharp
using TurboHTTP.Core;

// Default options
var client = new UHttpClient();

// Custom options
var options = new UHttpClientOptions { BaseUrl = "https://api.example.com" };
var configured = new UHttpClient(options);
```

**Methods:**

| Method | Description |
| :--- | :--- |
| `Get(url)`, `Post(url)`, `Put(url)`, `Delete(url)`, `Patch(url)`, `Head(url)`, `Options(url)` | Create a request for that method |
| `CreateRequest(method, url)` | Create a request for an `HttpMethod` |
| `SendBufferedAsync(request, ct)` | Send a request and collect the whole body (`Task<UHttpResponse>`) |
| `SendStreamingAsync(request, ct)` | Send a request and stream the body (`Task<UHttpStreamingResponse>`) |
| `RegisterPluginAsync(plugin, ct)` | Register an `IHttpPlugin` (see Plugins) |
| `GetOptionsSnapshot()` | A copy of the options the client runs with |
| `DisposeAsync()` | Wait for plugin shutdown (bounded by `PluginShutdownTimeout`), then release owned interceptors and the owned transport (not the shared default transport; see above) |
| `Dispose()` | Same release without waiting: plugin shutdown is started but not awaited. Does not cancel in-flight requests itself; with an owned transport they fail once it is disposed |

### UHttpRequest

A mutable request bound to the client that created it. It is single-use: sending it with `SendBufferedAsync()` or `SendStreamingAsync()`, or calling `Dispose()`, ends its lease, after which any further use throws `ObjectDisposedException`.

**Methods:**

| Method | Description | Example |
| :--- | :--- | :--- |
| `WithHeader(name, value)` | Set a header. Throws `ArgumentException` for a name that is not an RFC 9110 token, or a value with control characters (HTAB is allowed), DEL, characters above U+00FF, or leading or trailing whitespace; `WithHeaders`, the constructor, `Headers.Set`/`Add`/indexer and `UHttpClientOptions.DefaultHeaders` apply the same rule | `.WithHeader("Accept", "application/json")` |
| `WithHeaders(headers)` | **Replaces all headers** on the request with `headers`, including those that came from `DefaultHeaders`; to add or change one header and keep the rest, use `WithHeader` | `.WithHeaders(myHeaders)` |
| `AddHeaders(headers)` | **Adds** every field of `headers` and keeps the headers the request already has (a name present on both ends up with the existing values followed by the new ones); every field is validated first, so an invalid field leaves the headers unchanged | `.AddHeaders(extraHeaders)` |
| `WithBody(byte[])` / `WithBody(ReadOnlyMemory<byte>)` / `WithBody(string)` | Set a buffered body | `.WithBody("plain text")` |
| `WithStreamBody(stream, ...)`, `WithLeasedBody(owner, length)`, `WithBodyFactory(...)` | Streamed, pooled or re-creatable bodies. Dispose the request (or the body) to close the stream or release the memory owner: a dropped request is not released by a finalizer, and development builds log "`<Type>` was not disposed". After a streaming send, the release can come shortly after `Dispose`, on another thread, because the send may still be finishing internally: do not rely on the file of a stream body being closed as soon as `Dispose` returns. | |
| `WithRequestTrailers(...)` | Send request trailers | |
| `WithExpectContinue(...)` | Send `Expect: 100-continue`. If a `417` arrives before any of the body was sent and the body can be sent again, the request is repeated once without `Expect`, over HTTP/1.1 and HTTP/2 | |
| `WithTimeout(timespan)` | Timeout for this request: positive and at most `Int32.MaxValue` milliseconds, or `Timeout.InfiniteTimeSpan`; zero, other negative and larger values throw `ArgumentOutOfRangeException`. For `SendStreamingAsync` it ends when the response headers arrive, with one exception: over HTTP/2 a server may answer before the request body has been sent, and the timeout then still applies until the upload ends. If it expires in that time, the upload is stopped and a response body that is not complete yet fails with `Timeout`. After the timeout has ended, body reads are bounded only by `StreamingOptions.StreamingResponseIdleTimeoutMs` (off by default) or your token, see [Streaming](Modules/Core.md) | `.WithTimeout(TimeSpan.FromSeconds(30))` |
| `WithMetadata(key, value)` | Attach data for interceptors | `.WithMetadata("tag", "login")` |
| `SendBufferedAsync(ct)` | Send; buffer the body (`ValueTask<UHttpResponse>`) | `await request.SendBufferedAsync()` |
| `SendStreamingAsync(ct)` | Send; stream the body (`ValueTask<UHttpStreamingResponse>`) | `await request.SendStreamingAsync()` |

`ToString()` prints `METHOD scheme://host[:port]/path` without user information, query or fragment, so a request can be logged.

Request trailers (`WithRequestTrailers`): a prohibited trailer name (the framing, routing, authentication and representation fields that `TrailerFieldValidator` lists, RFC 9110 section 6.5.1) is left out of the `Trailer` header on HTTP/1.1 and HTTP/2, and the `TransportRequestTrailerOmitted` timeline event lists the names. A redirect to another origin leaves out trailers named `Authorization`, `Proxy-Authorization`, `Cookie` or listed in [`CrossOriginStrippedHeaders`](Modules/Interceptors.md#redirects), on that hop and on every later one. A trailer provider that throws fails the request with `UHttpErrorType.InvalidRequest`, and the request is not retried. A request whose URI path or query contains a raw space, control or non-ASCII character fails with `InvalidRequest`; percent-encode it.

HTTP/1.1 uploads: when the server answers a request with an error response (status 300 or more) before the upload has finished, the client stops sending a streamed body on a cleartext connection and returns that response. The connection is not reused.

Extension methods from the modules add `WithJsonBody(...)` (JSON), `WithBearerToken(token)` (Auth), `WithFileBody(...)` (Files) and `WithBackgroundReplayKey(...)` (Unity, `TurboHTTP.Unity.Mobile`).

`WithBackgroundReplayKey(key)` sets the replay key that background networking uses to deduplicate a request it queued. Without it the key is `sha256:` plus the hex SHA-256 of the method and the URL, and never contains the URL. A key you set is persisted by deferred background work (on Android as WorkManager input data and as the unique work name) and exposed on `BackgroundRequestQueuedException.ReplayDedupeKey` and `BackgroundRequestQueuedEventArgs.ReplayDedupeKey`, so do not put secrets, tokens, user data or URLs in it (see PlatformNotes, "Replaying queued requests").

### UHttpResponse

A buffered response. It is `IDisposable`: dispose it when you are done with the body (`using var response = await ...`).

**Properties:**

| Property | Type | Description |
| :--- | :--- | :--- |
| `StatusCode` | `HttpStatusCode` | HTTP status code |
| `Headers` | `HttpHeaders` | Response headers |
| `Trailers` | `HttpHeaders` | Response trailers |
| `Body` | `ReadOnlySequence<byte>` | Response body sequence |
| `ElapsedTime` | `TimeSpan` | Request duration |
| `Request` | `UHttpRequest` | Original request |
| `Error` | `UHttpError` | Error info for a transport-synthesized failure (normally `null`) |
| `IsSuccessStatusCode` | `bool` | True if status is 200-299 |
| `IsError` | `bool` | True if `Error` is set |

**Methods:**

| Method | Description |
| :--- | :--- |
| `GetBodyAsString()` / `GetBodyAsString(Encoding)` | Get the body as a string. The parameterless overload **always decodes UTF-8** and ignores the `charset` of the content type; both overloads return `null` for an empty body |
| `GetCharsetEncoding()` / `TryGetCharsetEncoding(out Encoding)` | The `Encoding` named by the `charset` parameter of `Content-Type`: UTF-8 when no charset is named, and `null` (`false` for the `Try` form) when the named charset cannot be decoded. Check for `null` before decoding: `var encoding = response.GetCharsetEncoding(); if (encoding != null) text = response.GetBodyAsString(encoding);`. ISO-8859-1 aliases and `windows-1252` always resolve; other code pages such as `shift_jis` need the I18N assemblies in players. The result is cached per response. The parameter name is case-insensitive, a quoted value works, the first `charset` parameter wins, and look-alikes such as `x-charset` or `charset=` inside another parameter's quoted value are ignored |
| `GetContentEncoding()` | Obsolete: use `GetCharsetEncoding()`. It keeps the UTF-8 fallback for an unknown charset and reports it once |
| `EnsureSuccessStatusCode()` | Throw `UHttpException` if the status is not 2xx |
| `AsJson<T>()` | Deserialize the body as JSON (`TurboHTTP.JSON`) |
| `AsTexture2D()` | Decode the body as a texture (`TurboHTTP.Unity`) |

**Reading header fields.** `HttpHeaders` offers two readers. `Get(name)` and the indexer return the value of the **first** field line, so use them for singleton fields such as `Content-Type`, `Content-Length`, `Location` or `ETag`: a later field line with the same name is ignored. `GetCombined(name)` is for list-based fields such as `Cache-Control`, `Vary`, `Content-Encoding` or `Accept`: it joins every field line, in the order received, with `", "` (RFC 9110 section 5.3) and returns `null` when the field is absent. It throws `ArgumentException` for `Set-Cookie`, whose field lines cannot be combined because a cookie value or an `Expires` attribute may contain a comma: read it with `GetValues("Set-Cookie")`. `GetValues` and `Names` return read-only snapshots: a later change to the collection does not affect a list you already hold, and the list cannot be cast back to a mutable one.

**Validation by collection.** Every `HttpHeaders` validates what it is given. A plain `new HttpHeaders()` (also `UHttpClientOptions.DefaultHeaders`, `WebSocketConnectionOptions.CustomHeaders` and the result of `Clone()`) throws `ArgumentException` from `Set`, `Add` and the indexer for a name that is not an RFC 9110 token and for a value with CR, LF or NUL. The headers a request owns keep the stricter full field-value rule (see [Core](Modules/Core.md#request-headers)), and `Clone()` keeps the rule of its source. Response headers and trailers keep what the peer sent, whitespace and obs-text included.

### UHttpStreamingResponse

A response whose body is read as it arrives. It is `IDisposable` and `IAsyncDisposable`; it holds the connection until disposed.

| Member | Description |
| :--- | :--- |
| `StatusCode`, `Headers` | Available immediately |
| `Body` | A read-only, non-seekable `Stream` over the body. Read it with `ReadAsync` / `CopyToAsync`: a synchronous `Read` blocks the calling thread until data arrives, ignores any cancellation token and has no deadline, so avoid it on the Unity main thread |
| `IsSuccessStatusCode` | `true` for a 2xx status |
| `EnsureSuccessStatusCode()` | Throw `UHttpException` (`HttpError`) if the status is not 2xx. The body is neither read nor disposed: you can still read it, and you still dispose the response |
| `Request` | The request behind this response (after a followed redirect, the last hop). It throws `ObjectDisposedException` once the response is disposed |
| `ElapsedTime` | Time from the start of the request, body included: it grows until the body has been read to its end (or `Body` or the response is disposed before that). For a response without content it is final at the headers |
| `GetTrailersAsync(ct)` | Trailers, after the body reached its end |
| `Dispose()` / `DisposeAsync()` | Release the connection; aborts an unfinished transfer |

### UHttpClientOptions

Configuration options for `UHttpClient`.

**Properties:**

| Property | Type | Description |
| :--- | :--- | :--- |
| `BaseUrl` | `string` | Prefix that relative request URLs are appended to (leading slashes stripped): `https://host/api/v1` + `/users` gives `https://host/api/v1/users`. Must be an absolute `http://` or `https://` URI with a host; the `UHttpClient` constructor throws `ArgumentException` otherwise |
| `DefaultTimeout` | `TimeSpan` | Default timeout (default: 30 s in the Editor and on desktop, 45 s on iOS and Android players), with the same range as `WithTimeout` (positive up to `Int32.MaxValue` ms, or `Timeout.InfiniteTimeSpan`; otherwise `ArgumentOutOfRangeException`). For streaming responses it ends when the response headers arrive, or over HTTP/2 when the upload of the request body ends, if that is later (see `WithTimeout`); body reads after that are bounded only by `Streaming.StreamingResponseIdleTimeoutMs` (off by default) or your token |
| `DefaultHeaders` | `HttpHeaders` | Headers applied to every request. Validated like `WithHeader`: an invalid name or value makes `CreateRequest` throw `ArgumentException` |
| `Transport` | `IHttpTransport` | Transport to use instead of the shared default: a `RawSocketTransport` or a `TurboHTTP.Testing` transport (`MockTransport`, `MockHttpServer.CreateTransport()`, `RecordReplayTransport`). Third-party `IHttpTransport` implementations are not supported in 1.0 ([Supported transports](Modules/Transport.md#supported-transports)) |
| `DisposeTransport` | `bool` | Dispose the `Transport` you set together with the client, also when the `UHttpClient` constructor throws (see below) |
| `DisposeInterceptors` | `bool` | Dispose the `IDisposable` interceptors in `Interceptors` together with the client (default `false`: the creator owns them, and `Clone()` shares them between clients), also when the `UHttpClient` constructor throws (see below) |
| `Interceptors` | `List<IHttpInterceptor>` | Interceptor pipeline, outermost first; see [Interceptors](Modules/Interceptors.md) for the required order |
| `FollowRedirects` / `MaxRedirects` | `bool` / `int` | Redirect policy (default `true` / `10`); applied only when a `RedirectInterceptor` is configured. Left unset, the interceptor's constructor defaults apply instead. A default client (option unset, no interceptor) returns 3xx responses silently; setting `FollowRedirects = true` explicitly without the interceptor logs a one-time warning |
| `MaxBufferedResponseBodySize` | `long` | Cap for buffered bodies (default 100 MB; `0` = unlimited). Not applied to streams. A decoding interceptor has its own cap: `DecompressionInterceptor` allows 32 MB of decoded body by default, for buffered and streamed responses, independent of this option |
| `Http2` | `Http2Options` | HTTP/2 specific settings. `Http2.Enabled = false` (default `true`) keeps the client on HTTP/1.1; see [Transport](Modules/Transport.md#http2) |
| `ConnectionPool` | `ConnectionPoolOptions` | Connection pool configuration |
| `Proxy` | `ProxySettings` | HTTP proxy configuration; environment variables are used when unset (read once per client). The `UHttpClient` constructor validates it; an `Address` with `user:password@` is rejected |
| `TlsBackend` | `TlsBackend` | `Auto` (default, SslStream), `SslStream` or `BouncyCastle` (opt-in, needed for HTTP/2 on Unity); see [Transport](Modules/Transport.md) |
| `AllowCleartext` | `bool` | Allow `http://` and `http://` proxies (default `false` on iOS/Android players) |
| `Streaming` | `StreamingOptions` | Streaming response settings, including `StreamingResponseIdleTimeoutMs` (a per-read idle bound for streamed bodies, off by default; see [Core](Modules/Core.md)) and the [HTTP/1.1 response limits](Modules/Transport.md#http11-response-limits) |
| `PluginShutdownTimeout` | `TimeSpan` | How long plugin shutdown callbacks may take: positive up to `Int32.MaxValue` ms, or `Timeout.InfiniteTimeSpan`; the `UHttpClient` constructor throws `ArgumentOutOfRangeException` otherwise |

**A failed construction hands the components over.** If `new UHttpClient(options)` throws (an invalid option, a rejected interceptor order, ...), it disposes `options.Transport` when `DisposeTransport` is set and the `IDisposable` entries of `options.Interceptors` when `DisposeInterceptors` is set, as a client that was created would have. Do not reuse them after a failed construction. Without those flags nothing is disposed and the components stay yours.

Background networking and adaptive timeouts are not options properties: they live in the
`TurboHTTP.Unity` module (`TurboHTTP.Unity.Mobile` namespace) and are added with
`options.UseBackgroundNetworking(policy)` and `options.UseAdaptiveNetworking(policy)` (see [Unity](Modules/Unity.md)).

---

## Extension Methods

### JSON Extensions

`TurboHTTP.JSON`. `MyDto` stands for a `[Serializable]` class with public fields (see [JSON serializers](#json-serializers)).

<!-- snippet: with UHttpClient client = null; UHttpResponse response = null; string url = ""; -->
```csharp
using TurboHTTP.JSON;

// Deserialize a response
MyDto data = response.AsJson<MyDto>();

// GET with JSON (throws UHttpException of type HttpError on a non-2xx status)
MyDto got = await client.GetJsonAsync<MyDto>(url);

// POST with JSON
MyDto created = await client.PostJsonAsync<MyDto, MyDto>(url, data);

// PUT, PATCH and DELETE work the same way
MyDto updated = await client.PutJsonAsync<MyDto, MyDto>(url, data);

// Build a request body
using var response2 = await client.Post(url).WithJsonBody(data).SendBufferedAsync();
```

`GetJsonAsync`, `PostJsonAsync`, `PutJsonAsync`, `PatchJsonAsync` and `DeleteJsonAsync` call `EnsureSuccessStatusCode()`: on a non-2xx status they throw `UHttpException` with `UHttpErrorType.HttpError`. The exception carries a diagnostic copy of the error response body in `UHttpError.ResponseBody`: bounded to a few thousand characters (the cut is marked `...[truncated]`) and redacted, so the values of credential-bearing JSON and form fields, and URL query values and user-info in text bodies, become `[REDACTED]`, and a body that cannot be redacted safely (not UTF-8, still content-coded, a JSON or form body that does not parse, another media type, or one too large to redact) is replaced by `[REDACTED]` as a whole. It is not the payload: to read the exact body of an error response, use `SendBufferedAsync()`, check `IsSuccessStatusCode`, then `TryAsJson` or `GetBodyAsString()`.

`WithJsonBody(...)` throws `ArgumentNullException` for a null request and `ObjectDisposedException` for a disposed one, before it serializes anything.

### JSON serializers

Every JSON helper (`AsJson<T>`, `TryAsJson`, `WithJsonBody`, `GetJsonAsync`/`PostJsonAsync`/..., the mocks,
`GetJsonCoroutine<T>`, `JsonWebSocketSerializer<T>`) goes through `JsonSerializer.Default` (a
`JsonWebSocketSerializer<T>` that was given its own serialize and deserialize functions,
`new JsonWebSocketSerializer<T>(serialize, deserialize)`, uses those instead):

- **At startup** (TurboHTTP.Complete's bootstrap, every platform except WebGL, where builds need the
  `TURBOHTTP_ALLOW_WEBGL_BUILD` opt-out and TurboHTTP.Complete is not compiled) the default is
  `JsonUtilitySerializer`, backed by Unity's `JsonUtility`. Custom types follow `JsonUtility` rules:
  `[Serializable]` classes or structs with public (or `[SerializeField]`) fields, nested `[Serializable]`
  types, arrays and `List<T>` fields. Properties, dictionary fields, polymorphic fields and anonymous
  types are not serialized (anonymous types throw `JsonSerializationException`).
  `object`, `Dictionary<string, object>`, `List<object>` and primitives are handled by the built-in
  `LiteJsonSerializer`; a top-level JSON array reads into `T[]` (`GetJsonAsync<Post[]>`), while a
  top-level `List<T>` or `Dictionary<string, T>` of a custom type is not supported: use `T[]` or a wrapper class.
  `LiteJsonSerializer` maps a JSON integer to `long`, then to `ulong` above `long.MaxValue`, and to
  `double` outside the 64-bit range, so integer precision is lost above 2^53 once a number reads as
  `double`. A number whose magnitude exceeds `double.MaxValue` (for example `1e400`) fails with a
  `JsonParseException`, which `LiteJsonSerializer` wraps as `JsonSerializationException`; underflow
  rounds to 0. Number error messages quote at most 32 characters of the token.
  A fractional number for an integer target (`int`, `long`, `byte`, ...) throws
  `JsonSerializationException` instead of being truncated; `2.0` and `1e2` are integral and accepted.
  An enum round-trips as its numeric value (names are not parsed), a `char` as a one-character
  string, and a `Uri` is written as its `OriginalString` and read from an absolute URI string.
  A document may hold at most `LiteJsonSerializer.MaxNodes` values (default
  `LiteJsonSerializer.DefaultMaxNodes`, 1,000,000; containers and scalars count, keys do not), and
  more fail with `JsonSerializationException` while parsing. Raise or lower it, and the input-size cap,
  with `new LiteJsonSerializer(maxInputBytes, maxNodes)` registered through `JsonSerializer.SetDefault`;
  `new JsonReader(json, maxNodes)` covers direct reader use. Object member names are hashed with a per-process randomized ordinal comparer, so a crafted key set cannot force hash collisions (hash flooding). `JsonUtilitySerializer` throws
  `JsonSerializationException` for a type it does not support, with a `NotSupportedException` as inner exception.
  Untyped results read a number with a fraction or an exponent as `double`. With
  `new LiteJsonSerializer(maxInputBytes, maxNodes, readFractionsAsDecimal: true)` (`ReadFractionsAsDecimal`
  is then `true`) such a number arrives as `decimal` in `object`, `Dictionary<string, object>` and
  `List<object>` results, exact up to 28-29 significant digits; a number `decimal` cannot hold still reads
  as `double`. A `decimal` or `decimal?` target always reads its number exactly, whatever this setting.
  `JsonUtilitySerializer` ignores a leading byte order mark, rejects JSON nested deeper than 64 levels with
  `JsonSerializationException`, and throws `JsonSerializationException` on serialize when a `float` or
  `double` field is NaN or infinite (JSON has no such numbers). When an object of a custom type repeats a
  member name, `JsonUtility` decides which value is kept, for a single object and for an element of a top-level
  array alike. RFC 8259 leaves the result open, so do not depend on it. `LiteJsonSerializer`, which also reads
  the built-in shapes, keeps the last value. Avoid `[SerializeReference]` fields in DTOs
  you read from untrusted servers: the JSON chooses the concrete type that field is created with.
- **Without TurboHTTP.Complete** (left out with `TURBOHTTP_NO_BOOTSTRAP` or removed, which also removes
  `JsonUtilitySerializer`; or after `JsonSerializer.ResetToDefault()`) the default is
  `LiteJsonSerializer`, which has no engine dependency and reads only `object`, `Dictionary<string, object>`,
  `List<object>` and primitives; call `JsonModuleRegistration.EnsureRegistered()` and set a serializer for
  custom types yourself.
- **Your own serializer** (for example a Newtonsoft.Json adapter implementing `IJsonSerializer`) replaces
  either: call `JsonSerializer.SetDefault(...)` at startup. The bootstrap installs `JsonUtilitySerializer`
  only while the default is still the built-in one, so a serializer you set first is kept.
- **`JsonSerializer.HasCustomSerializer()`** is true only for a serializer your project set. It is false for the
  built-in `LiteJsonSerializer` and also for the `JsonUtilitySerializer` that the startup bootstrap installs.
  To detect that startup serializer, compare `JsonSerializer.Default` with `JsonUtilitySerializer.Instance`.

`TryAsJson` throws `ArgumentNullException` for a null response. It returns `false` only for an empty body or
when the serializer throws `JsonSerializationException` (invalid JSON for `T`); any other exception from the
serializer propagates. A serializer adapter such as a Newtonsoft.Json one must therefore wrap its parse errors
in `JsonSerializationException` to have them reported as `false`.

Under IL2CPP with managed stripping, keep DTOs that are only reached by name with `[Preserve]`.

<!-- snippet: skip needs a project serializer type -->
```csharp
using TurboHTTP.JSON;

// Before the first request, e.g. from [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]:
JsonSerializer.SetDefault(new MyNewtonsoftSerializer());

// Back to the startup default (code referencing TurboHTTP.Complete):
JsonSerializer.SetDefault(JsonUtilitySerializer.Instance);
```

### Parallel requests

`TurboHTTP.Parallel` adds `BatchAsync`, `RaceAsync` and `AllOrNoneAsync` to `UHttpClient` to send several requests at once; see [Parallel requests](Modules/Parallel.md).

### Unity Extensions

`TurboHTTP.Unity`; see [Unity](Modules/Unity.md).

<!-- snippet: with UHttpClient client = null; string url = ""; -->
```csharp
using TurboHTTP.Unity;

Texture2D texture = await client.GetTextureAsync(url);
Sprite sprite = await client.GetSpriteAsync(url);
AudioClip clip = await client.GetAudioClipAsync(url, AudioClipType.MP3);
string path = await client.DownloadToPersistentDataAsync(url, "file.zip");
```

`DownloadToPersistentDataAsync` and `DownloadToTempCacheAsync` throw `ArgumentException` when `relativePath` is absolute, leaves the folder with `..`, names the folder itself (`"."`) or ends in a directory separator: it must name a file.

---

## Interceptors

Retries, caching, redirects, cookies, authentication, logging and metrics are `IHttpInterceptor`s added to `UHttpClientOptions.Interceptors`. They run in list order, outermost first; `UHttpClient` rejects unsafe orders. The full list, the canonical order and per-interceptor configuration are in [Interceptors](Modules/Interceptors.md) and [Auth](Modules/Auth.md).

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); IAuthTokenProvider tokenProvider = null; -->
```csharp
using TurboHTTP.Auth;
using TurboHTTP.Cache;
using TurboHTTP.Middleware;
using TurboHTTP.Observability;
using TurboHTTP.RateLimit;
using TurboHTTP.Retry;

options.Interceptors.Add(new LoggingInterceptor(Debug.Log));
options.Interceptors.Add(new RedirectInterceptor());
options.Interceptors.Add(new AuthInterceptor(tokenProvider));
options.Interceptors.Add(new CacheInterceptor(new CachePolicy { EnableRevalidation = true }));
options.Interceptors.Add(new RetryInterceptor(new RetryPolicy { MaxRetries = 3 }));
options.Interceptors.Add(new ConcurrencyInterceptor(maxConnectionsPerHost: 6));
options.WithRateLimit(maxRequests: 60, timeWindow: TimeSpan.FromMinutes(1)); // goes before the concurrency limit
```

`CacheInterceptor` copies the `CachePolicy` at construction, so changing the policy object afterwards has no effect. Storage the policy creates by default is owned by the first interceptor built from it and is disposed with that interceptor; storage you set through `CachePolicy.Storage` stays yours. `CachePolicy.AddXCacheHeader` (default `true`) adds `X-Cache` (`HIT`, `STALE`, `REVALIDATED` or `MISS` for the `504` answer to `only-if-cached`) to a response the cache serves, and never replaces an `X-Cache` the stored response already carries. The same provenance string is in the request context under `CacheInterceptor.ProvenanceStateKey` whatever `AddXCacheHeader` says, and is absent for a response that came from the network. `CachePolicy.AddCacheStatusHeader` (default `false`) appends an RFC 9211 `Cache-Status` member to each response that passes the cache. A custom `CachePolicy.Storage` may also implement `ICacheStorageLimits` (the largest body it keeps) and `ICacheMetadataStorage` (decisions without loading bodies, and one storage shared by several interceptors); see [CacheInterceptor](Modules/Interceptors.md#cacheinterceptor).

`AuthInterceptor` sends the token only over `https` or to a loopback host (`localhost`, `127.0.0.0/8`, `::1`) by default. `AuthInterceptorOptions.AllowCleartext` (`bool`, default `false`) also allows it over plain `http` to other hosts: enable it only for trusted networks such as a LAN development server. Other `AuthInterceptorOptions`: `AllowedOrigins`, `Scheme`, `OverrideExistingAuthorization`, `RetryOnUnauthorized` (see [Auth](Modules/Auth.md)).

`CookieInterceptor.Jar` is its `CookieJar`. `CreateSnapshot(includeSessionCookies: false)` returns the unexpired cookies as `CookieSnapshotEntry` values (name, value, domain, host-only flag, path, expiry, `Secure`, `HttpOnly`, `SameSite`, creation time), `RestoreSnapshot(entries)` adds them back under the rules of `Set-Cookie`, and `Clear()` empties the jar. A snapshot holds credentials: see [Saving and restoring cookies](Modules/Interceptors.md#saving-and-restoring-cookies).

The client disposes these interceptors only when `DisposeInterceptors` is `true`; otherwise the code that created them disposes them (see [Interceptor lifetime](Modules/Interceptors.md#interceptor-lifetime)).

---

## Error Handling

### UHttpErrorType

| Value | Meaning |
| :--- | :--- |
| `NetworkError` | Connection failed (DNS, refused, reset), another request's HTTP/2 header block was so large that it ended the connection, or a `gzip`/`deflate` body is truncated or corrupt (retryable; it was `Unknown` before) |
| `Timeout` | A timeout expired: the request timeout, `ConnectTimeout` (including DNS), the WebSocket handshake timeout, `StreamingResponseIdleTimeoutMs` on a streamed body, or a `ConcurrencyLimiter.MaxWait` permit wait. The 30-second TLS handshake bound is a retryable `NetworkError`, not `Timeout` |
| `HttpError` | HTTP error status (4xx, 5xx), raised by `EnsureSuccessStatusCode()`, and a failed proxy CONNECT (see below) |
| `LimitExceeded` | Not retryable. A size limit configured on the client was exceeded: a buffered response over `MaxBufferedResponseBodySize` and a body over the HTTP/2 `Http2.MaxResponseBodySize` cap fail with it (both were `NetworkError` before), and so does a decompressed body over the decompression limit (or a bound derived from it; it was `Unknown` before). An HTTP/1.1 response over a limit of the [HTTP/1.1 response limits](Modules/Transport.md#http11-response-limits) fails with it too (it was `NetworkError` before), and so does a `ConcurrencyLimiter` call when `MaxQueueLength` waiters are already queued, and a request that [`RateLimitInterceptor`](Modules/Interceptors.md#ratelimitinterceptor) refuses (`RateLimitExceededException`). So do an HTTP/2 header or trailer list over `Http2.MaxHeaderListSize`, a header or trailer block over the connection's hard limit (from `Http2.MaxDecodedHeaderBytes` and `MaxHeaderListSize`, see [Transport](Modules/Transport.md#http2)), too many interim (1xx) responses on an HTTP/2 stream, and a proxy CONNECT reply over a line, header block or interim limit (all were a retryable `NetworkError` before). Raise the limit, where it is configurable, or use `SendStreamingAsync` for a body limit |
| `CertificateError` | TLS certificate rejection only (the platform or the certificate verifier rejected the server's chain or name, or the server rejected the client certificate). Other TLS handshake failures are `TlsError`; a TLS backend missing from the build is `InvalidRequest` |
| `Cancelled` | Not retryable. Raised only when background networking's expiry (not your token) ended a request that was not queued; the inner exception is the `OperationCanceledException`. Cancelling through your `CancellationToken` throws `OperationCanceledException` |
| `InvalidRequest` | Bad request configuration (for example a refused cleartext request, a URI path or query with a raw space, control or non-ASCII character, or a request-trailer provider that throws). On HTTP/2 as on HTTP/1.1, a request body source that fails to open or read, or that ends before its declared `Content-Length`, is `InvalidRequest`: it is not retryable and the source's exception is the cause. A redirect that `RedirectInterceptor` refuses to follow is `InvalidRequest` too: `UHttpError.RedirectRefusal` says why (`HopLimitExceeded`, `LoopDetected`, `HttpsDowngrade`, `NonReplayableBody` or `InvalidLocation`; new values may be added) and is `null` on every other error |
| `TlsError` | Not retryable. The TLS handshake failed for a reason other than a certificate: no shared protocol version (TLS 1.2 or newer) or cipher suite, a fatal alert, or a platform that cannot run the handshake. `Message` carries the provider detail, and the inner exception of an HTTP request is a `TlsHandshakeException` with a `Category`. A handshake cut off by a transient fault such as a reset connection is `NetworkError` |
| `Unknown` | Unexpected error |

Disposing the transport (or a client that owns it) while a response is in flight is `NetworkError`, never `Timeout`; `Timeout` is raised only when a timeout expired.

A failed proxy CONNECT is an error, not a response. A 407 the client cannot answer is `InvalidRequest` with `StatusCode` 407; any other non-2xx reply is `HttpError` with the proxy's `StatusCode` (not retryable, except 500, 502, 503 and 504, which are); before, these were `NetworkError`. `UHttpError.ResponseHeaders` holds a copy of the proxy's reply headers (for example `Retry-After`) with credential-bearing values replaced by `[REDACTED]`. The client accepts up to 10 interim 1xx responses before the CONNECT reply. A reply over a line, header block or interim limit is a non-retryable `LimitExceeded`.

`UHttpException.ToString()` prints the structured `[Type] (HTTP n) Message` line, then the inner exception and the stack trace.

### Catching exceptions

Network and protocol failures throw `UHttpException`. HTTP 4xx/5xx responses are normal responses (check `StatusCode`, or call `EnsureSuccessStatusCode()` to turn them into an exception).

<!-- snippet: with UHttpClient client = null; string url = ""; -->
```csharp
try
{
    using var response = await client.Get(url).SendBufferedAsync();
    response.EnsureSuccessStatusCode();
}
catch (UHttpException ex)
{
    Debug.LogError($"Error: {ex.HttpError.Type} - {ex.HttpError.Message}");
    bool shouldRetry = ex.HttpError.IsRetryable();
}
```

---

## Advanced Features

### File Downloads

<!-- snippet: with UHttpClient client = null; string url = ""; string savePath = ""; -->
```csharp
using TurboHTTP.Files;

var downloader = new FileDownloader(client);
var downloadOptions = new DownloadOptions
{
    EnableResume = true,
    ExpectedSha256 = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
    Progress = new Progress<DownloadProgress>(p => Debug.Log($"{p.Percentage:F1}%"))
};

DownloadResult result = await downloader.DownloadFileAsync(url, savePath, downloadOptions);
```

`DownloadOptions.Progress` gets the first report at the first write, later ones at most every 100 ms, and one final report after the file is at its destination, with `BytesDownloaded == TotalBytes`. A failed or cancelled download makes no final report. Each report is a new object.

`DownloadOptions` are read once, when `DownloadFileAsync` starts: changing the object (or its values from a progress callback) while a download runs does not change that download's resume, progress, checksum or size rules.

Downloads are written to `savePath + ".part"` and moved to `savePath` only after the body completed and the checksum (if any) matched; an existing file at `savePath` is replaced atomically and is never touched by a failed download. With `EnableResume`, the response's strong validator (strong `ETag`, or a `Last-Modified` at least one second older than `Date`) is stored in `savePath + ".part.validator"` together with a SHA-256 hash of the URL (or `key:` and the hash of `DownloadOptions.ResumeKey`), and the next call resumes with `Range`, `If-Range` and `Accept-Encoding: identity`. A changed resource (200), a 416, or a 206 whose `Content-Range` does not continue the partial restarts from scratch; 4xx/5xx responses throw and leave the partial and the destination untouched. `DownloadOptions.MaxBytes` (`long`, default `0` = unlimited) is the largest file the download may produce, a resumed partial included. A negative value throws `ArgumentOutOfRangeException`. A response whose `Content-Length` (added to the resumed partial) or `Content-Range` complete length is larger is refused before anything is written, and a body that grows past the limit while streaming is stopped before the extra bytes reach the disk. Either way the `.part` file and its validator are deleted (also with `EnableResume`) and a `UHttpException` with `UHttpErrorType.NetworkError` is thrown. Set it whenever the URL or the server is not fully trusted. Setting `ExpectedSha256` turns verification on by itself; a mismatch deletes the partial and throws `ChecksumMismatchException` (a `TurboHTTP.Core.UHttpChecksumException`, and so a `UHttpException`), leaving `savePath` untouched. `ExpectedMd5` is a legacy option for existing manifests that only publish MD5; prefer SHA-256. The obsolete `VerifyChecksum` flag is no longer needed, and setting it without an expected hash throws `ArgumentException`.

**Windows path length.** `FileDownloader` writes to `<destination>.part` first. On Windows with Unity's Mono or IL2CPP runtime, that path can have at most 259 characters, so keep the full destination path at 254 characters or fewer. A longer one throws `PathTooLongException` before the request is sent. Runtimes with long path support are not limited this way. This has not been run on Windows yet (#1497).

Resume rules, in addition to the above:

*   With `EnableResume` the request asks for `Accept-Encoding: identity`. A content-coded body that the server sends anyway is saved as sent, and `DecompressionInterceptor` does not decode resumable downloads.
*   A partial resumes only when the URL string is the same as the one that started it. For URLs that change between attempts, such as rotating signed URLs (a new signature or expiry each time), set `DownloadOptions.ResumeKey`: a partial started with a key resumes only with the same key (compared case-sensitively), whatever the URL, and one started without a key only without one. An empty key counts as not set, and only a hash of the key is stored. The key must identify exactly one resource (a bucket and object path, or a content id): a strong validator is unique only within one resource (RFC 9110 section 8.8.1), so two files that share a key, a destination and a validator could be spliced into one. The `206` must still repeat the stored validator; set `ExpectedSha256` as well when you know the hash.
*   A `206` must repeat the stored `ETag` or `Last-Modified`, otherwise the download restarts. A resumed transfer that fails (other than by cancellation or timeout) also restarts the next time, and sidecar files written by older versions are not resumed.
*   `DownloadOptions.FlushToDisk` (default `true`) flushes the finished `.part` file to stable storage (fsync or `FlushFileBuffers`) before the commit rename, so a power loss after the rename does not leave a destination without its data. It does not make the rename's directory entry or the validator sidecar durable, and it costs one synchronous disk sync per completed download, which can take tens of milliseconds on mobile storage. Set it to `false` to skip the sync.
*   One download per destination at a time in a process: a second `DownloadFileAsync` to the same destination, or to its `.part` or `.part.validator` path, throws `IOException` before it sends a request. The check is static, so it also covers other `FileDownloader` instances and clients in the process, but not other processes and not aliases through symbolic or hard links.
*   `FileDownloader.BasePath` confines writes to a directory: a path that escapes it, lexically or through a symbolic link, junction or other reparse point below the base, is rejected. The base directory itself may be a link. On iOS paths are compared case-sensitively. The check runs before the request and again after the `.part` file is open, before the first body byte is written; a new partial and its sidecar are created exclusively (a link planted at their path is replaced, never written through). A swap of the open itself, or of a directory below the base after the checks, cannot be closed on `netstandard2.1`, so keep the base in storage that only your application writes.

### Multipart Uploads

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Files;

var multipart = new MultipartFormDataBuilder()
    .AddField("title", "My Upload")
    .AddFileFromDisk("file", "/path/to/file.png", "image/png");

using var request = client.Post("https://api.example.com/upload");
multipart.ApplyTo(request);
using var response = await request.SendBufferedAsync();
```

`ApplyTo` and `WithMultipartBody` stream a body that has a file added with `AddFileFromDisk`, or that is larger than 1 MiB, with a known `Content-Length`: memory use does not grow with the size of the files, and each send (a retry or a redirect too) opens them again. Such a request has no buffered content: `TryGetBufferedContent` returns `false`, logs and the HTTP Monitor do not show the body, and with body redaction on (the default) `RecordReplayTransport` does not compare it. Any other body is copied into a pooled buffer.

Size rule: the builder has no size limit of its own. `Build` and `BuildAsOwner` return one array and throw `InvalidOperationException` above 2,147,483,591 bytes (the largest byte array), `ApplyTo` has no limit, and `WriteTo` is limited by the writer you give it.

`AddFileFromDisk` only checks that the file exists and remembers its path. The length is read when the body is built or applied and the content when it is written or sent, so keep the file in place and unchanged until the request completes. A file whose size changed in between fails with an `IOException`; a send reports it as a `UHttpException` (`InvalidRequest`, not retried) with that `IOException` as the cause. A change that keeps the size is not detected.

`request.WithMultipartBody(multipart)` is the fluent form of `multipart.ApplyTo(request)`: it does the same and returns the request, so a call can be chained (`client.Post(url).WithMultipartBody(multipart)`). `ApplyTo` throws `ArgumentNullException` for a null request and `ObjectDisposedException` for a disposed one; `WithMultipartBody` also throws `ArgumentNullException` for a null builder.

`AddField`, `AddFile` and `AddFileFromDisk` throw `ArgumentException` for a field name or filename with a control character (U+0000 to U+001F or U+007F); before, only CR and LF were rejected. A `"` in a name or filename is sent as `%22` (the encoding browsers use, RFC 7578 section 4.2) and a backslash is sent unchanged; before, they were sent as `\"` and `\\`. A fixed boundary that contains one of `( ) , / : = ?` is sent as a quoted string in the `Content-Type` header, because those characters are `tspecials` that a bare parameter value may not contain (RFC 2046 section 5.1.1, RFC 2045 section 5.1).

`MultipartFormDataBuilder()` picks a random boundary and is the constructor to use in production. `MultipartFormDataBuilder(string boundary)` takes a fixed boundary (1-70 RFC 2046 characters) for tests and reproducible output; because a fixed boundary can be known in advance, `Build`, `WriteTo`, `BuildAsOwner` and `ApplyTo` throw `InvalidOperationException` when `--` plus that boundary appears at the start of a line in a field value or file content. The `contentType` argument of `AddFile` and `AddFileFromDisk` must be an RFC 9110 media type (for example `image/png` or `text/plain; charset=utf-8`), otherwise `ArgumentException`; `null` means `application/octet-stream`.

### Record/Replay and mock servers

`TurboHTTP.Testing` provides `MockTransport`, `MockHttpServer` and `RecordReplayTransport`; see [Testing](Modules/Testing.md).

### Plugins

An `IHttpPlugin` is an extension module that can contribute interceptors when it is registered. A plugin declares what it
may do in `Capabilities`; the client checks it. The capabilities guard against accidents and are not a security
boundary: a plugin is trusted code in the application's process. A plugin interceptor that calls `next` must pass on
at least one of the handler, context or request it received, before its dispatch completes; otherwise the call fails
with a `PluginException`. `RegisterInterceptor` throws a `PluginException` (reported as a plugin
initialization failure) when the plugin declares `PluginCapabilities.None` or only `Diagnostics`/`AllowRedispatch`.

| Flag | Allows |
| --- | --- |
| `None` | Nothing: no interceptors, no diagnostics. |
| `ObserveRequests` | Register interceptors that only observe requests, responses and errors. |
| `ReadOnlyMonitoring` | Observe, and call `PluginContext.LogDiagnostic`. |
| `MutateRequests` | Interceptors may change the request before dispatch. |
| `MutateResponses` | Interceptors may replace or change the response. |
| `HandleErrors` | Interceptors may translate or suppress errors from later stages. |
| `Diagnostics` | Call `PluginContext.LogDiagnostic` (does not allow registering interceptors by itself). |
| `AllowRedispatch` | Interceptors may dispatch the request again (retry, fallback). |

Registration and lifecycle:

*   `RegisterPluginAsync` may also be called from a plugin's `InitializeAsync`. A registration cancelled through its token throws `OperationCanceledException`.
*   Concurrent registrations initialize in parallel, and their interceptors are added in the order the registrations complete, not the order they started.
*   `UnregisterPluginAsync` for a plugin whose registration is still initializing throws `PluginException`: await the registration first.
*   `UnregisterPluginAsync` removes the plugin from the pipeline under the plugin lifecycle gate and releases the gate before `ShutdownAsync` runs, so a plugin may register or unregister other plugins from its own `ShutdownAsync`. The name stays reserved until the shutdown ends: `RegisterPluginAsync` or `UnregisterPluginAsync` of the same name meanwhile throws `PluginException` at once (a plugin that unregisters itself from `ShutdownAsync` fails fast instead of deadlocking). Cancelling the token you passed throws `OperationCanceledException` (the plugin is removed either way); only `PluginShutdownTimeout` reports a shutdown timeout as a `PluginException`.
*   `PluginContext.RegisterInterceptor` works only while `InitializeAsync` runs and throws `InvalidOperationException` afterwards.
*   `PluginContext.RegisterInterceptor(interceptor, InterceptorPlacement)` chooses where the interceptor sits; `RegisterInterceptor(interceptor)` is `InterceptorPlacement.Innermost`. From outermost to innermost the chain is: every registered plugin's `Outermost` contributions, then `UHttpClientOptions.Interceptors`, then every plugin's `Innermost` contributions. Within each plugin band the plugin registered first sits outside the ones registered later (a plugin added by a concurrent registration counts from when its initialization completed), and one plugin's contributions keep the order of its calls. Use `Outermost` for an interceptor that must sit outside a configured one, for example an auth interceptor outside a configured cache. The client validates the order of the whole chain after placement, when the plugin's initialization completes; an unsafe order fails the registration with `PluginException` and shuts the plugin down. A value that is not an `InterceptorPlacement` member throws `ArgumentOutOfRangeException`.

The client checks what an interceptor forwards against what it received. The `TurboHTTP.Observability`
interceptors (`LoggingInterceptor`, `MetricsInterceptor`, `MonitorInterceptor`) only observe, so `ObserveRequests` is
enough for them. A custom handler that wraps, reads or replaces the response body, or changes the status or headers,
needs `MutateResponses`.

```csharp
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Observability;

public class CustomLoggerPlugin : IHttpPlugin
{
    public string Name => "CustomLogger";
    public string Version => "1.0.0";
    public PluginCapabilities Capabilities => PluginCapabilities.ObserveRequests;

    public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
    {
        context.RegisterInterceptor(new LoggingInterceptor(UnityEngine.Debug.Log));
        return default;
    }

    public ValueTask ShutdownAsync(CancellationToken cancellationToken) => default;
}

public static class PluginExample
{
    public static Task RegisterAsync(UHttpClient client) => client.RegisterPluginAsync(new CustomLoggerPlugin());
}
```
