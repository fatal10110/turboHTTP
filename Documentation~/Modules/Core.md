# Core Module

The `TurboHTTP.Core` module provides the foundational classes for sending HTTP requests and receiving responses. It is designed to be modular, allocation-conscious and fully async.

Snippets in this documentation assume the usual Unity script header: `using System; using System.Threading; using System.Threading.Tasks; using UnityEngine; using TurboHTTP.Core;`. Module namespaces (`TurboHTTP.JSON`, `TurboHTTP.Retry`, ...) are always shown explicitly, and `MyDto` / `MyData` stand for your own data classes.

## UHttpClient

`UHttpClient` is the main entry point. It is thread-safe and should be reused across the application. Creating multiple instances is fine if they need significantly different configurations, but one instance with specific options is usually enough.

```csharp
// Default options
var client = new UHttpClient();

// Specific options
var options = new UHttpClientOptions
{
    BaseUrl = "https://api.example.com",
    DefaultTimeout = TimeSpan.FromSeconds(15)
};
var myClient = new UHttpClient(options);
```

### Lifecycle

Dispose the `UHttpClient` when you are done. It releases what the client owns: its interceptors if `DisposeInterceptors` is set, and the transport, but only if the client created it (a non-default `TlsBackend`, `ConnectionPool`, `Http2` or `Streaming` option) or you set `DisposeTransport` for your own `Transport`. A client with default options uses the shared default transport: disposing it closes no connection and cancels no in-flight request, and idle sockets close after the pool idle timeout (`ConnectionPoolOptions.ConnectionIdleTimeout`, 2 minutes on desktop, 45 seconds on mobile). Stop in-flight requests with their `CancellationToken`.

<!-- snippet: with UHttpClient myClient = new UHttpClient(); -->
```csharp
myClient.Dispose();
```

If the `UHttpClient` constructor throws (an invalid option, a rejected interceptor order), it disposes `options.Transport` when `DisposeTransport` is set and `options.Interceptors` when `DisposeInterceptors` is set. Do not reuse them after a failed construction; without those flags they stay yours.

`Dispose` may run while `RegisterPluginAsync` or `UnregisterPluginAsync` is in progress: those calls then
end with `ObjectDisposedException` (or the plugin's own failure), and a plugin that finishes initializing
after `Dispose` is shut down instead of registered.

### Diagnostics

TurboHTTP writes nothing on success paths. Failures it deliberately swallows (a background cache store,
a transport or plugin that throws while being disposed) and one-time configuration warnings (for example
`FollowRedirects = true` set explicitly without a `RedirectInterceptor`) go to one diagnostic sink. By default each message is a
warning in the Unity console, in the Editor and in players. Messages name exception types only, never
exception text, URLs or header values. Replace or silence the sink with
`TurboHTTP.Core.UHttpDiagnostics.SetSink(...)` (`null` silences it, `ResetSink()` restores the default);
the sink is reset when Unity enters Play Mode. `UHttpDiagnostics` lives in Core, so it works without the
Observability module. `TurboHTTP.Observability.TurboHttpDiagnostics` still works and forwards to it; both
install the same sink.

## UHttpRequest

`UHttpClient` exposes builder methods (`Get`, `Post`, `Put`, `Delete`, `Patch`, `Head`, `Options`, or `CreateRequest(method, url)`) that return a new mutable, single-use `UHttpRequest` bound to that client. Chain the `With...` methods and finish with `SendBufferedAsync()` or `SendStreamingAsync()`.

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.JSON;

using var response = await client.Post("/users")
    .WithHeader("X-Custom-Header", "Value")
    .WithJsonBody(new MyDto { id = 1, name = "Alice" }) // [Serializable] class, see below
    .WithTimeout(TimeSpan.FromSeconds(5)) // overrides DefaultTimeout
    .SendBufferedAsync();
```

`MyDto` here and below is a `[Serializable]` class with public fields; see [JSON serializers](../APIReference.md#json-serializers) for the shapes the default serializer reads and how to register another one.

A request is single-use: sending it with its own `SendBufferedAsync()` or `SendStreamingAsync()` (or calling `Dispose()`) ends its lease, and any further use throws `ObjectDisposedException`. A relative URL is appended to `UHttpClientOptions.BaseUrl` as a prefix, not resolved as an RFC 3986 reference: leading slashes are stripped, so with `BaseUrl = "https://host/api/v1"` both `/users` and `users` give `https://host/api/v1/users`, and `//other/x` stays on `host`. Put the version segment in `BaseUrl`.

### Request headers

Header fields are validated when you set them, against RFC 9110 sections 5.1 and 5.5. `WithHeader`, `WithHeaders`, the `UHttpRequest` constructor, `request.Headers.Set`/`Add`/the indexer and `UHttpClientOptions.DefaultHeaders` throw `ArgumentException` for:

- a name that is not an RFC 9110 token (spaces, `:`, a leading `:` as in `:path`, ...);
- a value with a control character other than HTAB (NUL, CR, LF, ...), DEL, or a character above U+00FF;
- a value with leading or trailing whitespace.

So a value taken from user input or a server cannot add a second header or request line. The exception message gives the character code and position, never the value. A value that is rejected is never sent; the transport checks the fields once more before writing them.

Read a header with `Get(name)` (the first field line, for singleton fields) or `GetCombined(name)` (every field line joined with `", "`, for list fields such as `Cache-Control`; `Set-Cookie` throws, read it with `GetValues`); see [API Reference](../APIReference.md#uhttpresponse).

`UHttpRequest.ToString()` prints `METHOD scheme://host[:port]/path` only: the user information, query and fragment are left out, so a request is safe to log. A relative URL without a `BaseUrl` fails with an `InvalidOperationException` that does not echo the URL.

`WithHeader` sets one field, replacing its values. `AddHeaders(headers)` adds every field of a collection and keeps the headers the request already has (a name on both sides ends up with the existing values followed by the new ones). `WithHeaders(headers)` replaces the whole set, including the fields that came from `DefaultHeaders`.

### Request-level proxy

`UHttpClientOptions.Proxy` and the environment variables choose the proxy for the client ([Transport](Transport.md#proxies)). `request.WithProxy(...)` overrides it for one request. `RequestMetadataKeys.ProxySettings` in the request metadata is only that request-level override: it holds an opaque, read-only value, and the client's own resolved proxy is not stored there, so an interceptor cannot read proxy credentials from metadata and a missing key means the client's proxy policy applies.

Connection limits apply per origin through a proxy: `ConnectionPool.MaxConnectionsPerHost` counts the connections of each CONNECT tunnel key, one proxy endpoint carries at most 32 tunnel connections (or `MaxConnectionsPerHost` when larger), and forwarded `http://` requests count `MaxConnectionsPerHost` per origin through the proxy and toward that proxy endpoint cap, which they share with CONNECT tunnels ([Transport](Transport.md#proxies)).

### Request bodies

`WithBody` takes `byte[]`, `ReadOnlyMemory<byte>` or `string` (UTF-8). `WithJsonBody` (JSON module) and `WithFileBody` (Files module) are extension methods. For large uploads, `WithStreamBody` streams from a `Stream`, and `WithLeasedBody` / `WithBodyFactory` hand the request pooled or re-creatable bodies; a body that can be re-created lets retries and redirects replay it. Dispose the request (or the body) to close the stream or release the memory owner: a request that is dropped without being sent or disposed is no longer released by a finalizer, and development builds log "`<Type>` was not disposed". After a streaming send, the release can come shortly after `Dispose`, on another thread, because the send may still be finishing internally: do not rely on the file of a stream body being closed as soon as `Dispose` returns.

A file sent with `WithFileBody` must not change size until the request is sent, also when it was empty: its length is read when the body is created, and a file that became longer or shorter fails the send with an `IOException` as the cause. A change that keeps the size is not detected. A file that cannot be read is reported when the body is created. The file is opened again at the send, an empty one too, so a file that is missing or unreadable by then fails the send.

<!-- snippet: with UHttpClient client = null; byte[] myByteArray = new byte[0]; -->
```csharp
using var response = await client.Put("https://api.example.com/blob")
    .WithBody(myByteArray)
    .WithHeader("Content-Type", "application/octet-stream")
    .SendBufferedAsync();
```

## Buffered and streaming responses

There are two ways to send a request.

**Buffered:** `SendBufferedAsync()` collects the whole body in memory and returns a `UHttpResponse`. The body is capped by `UHttpClientOptions.MaxBufferedResponseBodySize` (100 MB by default; a larger body fails the request). A decoding interceptor applies its own cap, independent of this option and to streaming responses too: `DecompressionInterceptor` allows 32 MB of decoded body by default, so raising `MaxBufferedResponseBodySize` does not raise it (pass a larger `maxDecompressedBodySizeBytes` to the interceptor). `UHttpResponse` is `IDisposable`: it owns pooled buffers, so dispose it (`using var`) when you are done with the body.

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.JSON;

using var response = await client.Get("https://api.example.com/data").SendBufferedAsync();
if (response.IsSuccessStatusCode)
{
    string text = response.GetBodyAsString();
    MyDto dto = response.AsJson<MyDto>();
}
```

**Streaming:** `SendStreamingAsync()` returns a `UHttpStreamingResponse` as soon as the status and headers have arrived. Read `Body` (a `Stream`) at your own pace with `ReadAsync` or `CopyToAsync` (a synchronous `Read` or `Read(Span<byte>)` blocks the calling thread and cannot be cancelled: keep it on worker threads, and use `ReadAsync` on the Unity main thread), so a large download never sits in memory. The response owns the connection until you dispose it; always dispose it, also when you stop reading early (disposing aborts the rest of the transfer). `Dispose()` behaves like `DisposeAsync()` for a body you have not read to the end: a small HTTP/1.1 remainder is drained in the background so the connection can be reused, and the request's permit is released after that. For an HTTP/1.1 chunked stream (server-sent events, long polling), disposing an idle body closes the connection at once; only data that has already arrived is drained.

<!-- snippet: with UHttpClient client = null; CancellationToken ct = default; -->
```csharp
await using var streaming = await client.Get("https://example.com/big.bin").SendStreamingAsync(ct);
Debug.Log($"Status: {streaming.StatusCode}");
var buffer = new byte[16 * 1024];
int read;
while ((read = await streaming.Body.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
{
    // consume buffer[0..read]
}
HttpHeaders trailers = await streaming.GetTrailersAsync(ct); // available after the body reached its end
```

For `SendStreamingAsync` the request timeout ends when the response headers arrive and does not cover the body, with one exception. Over HTTP/2 a server may answer before the request body has been sent (RFC 9113 section 8.1), and the timeout then still applies while the upload runs: if it expires in that time, the upload is stopped and a response body that has not arrived completely fails with `UHttpException` (`UHttpErrorType.Timeout`). Once the timeout has ended, a stalled body read by default waits until the peer or the OS drops the connection unless you cancel it. Set `UHttpClientOptions.Streaming.StreamingResponseIdleTimeoutMs` (off by default, `0`) to bound each read of a streamed body: a read that waits that many milliseconds with no body byte arriving fails the body with `UHttpException` (`UHttpErrorType.Timeout`), and the transport closes the HTTP/1.1 connection or resets the HTTP/2 stream. The clock runs only while a read waits, so time you spend between reads does not count; for a consumer that stops reading, use `Streaming.Http2StallTimeoutSeconds`. Buffered responses are unaffected. Bound the whole transfer with a token, for example an overall limit:

<!-- snippet: with UHttpClient client = null; CancellationToken ct = default; -->
```csharp
using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
cts.CancelAfter(TimeSpan.FromMinutes(5)); // overall limit for headers and body
await using var bounded = await client.Get("https://example.com/big.bin").SendStreamingAsync(cts.Token);
var chunk = new byte[16 * 1024];
while (await bounded.Body.ReadAsync(chunk, 0, chunk.Length, cts.Token) > 0)
{
    // consume chunk
}
```

To bound idle reads yourself instead of using the option, keep a second `CancellationTokenSource` linked to the overall one and call `CancelAfter` on it before each read; re-arming the overall source itself would replace the overall limit.

A streaming response has the same status helpers as a buffered one. `IsSuccessStatusCode` and `EnsureSuccessStatusCode()` check the status; `EnsureSuccessStatusCode()` neither reads nor disposes the body, so after it throws you can still read the error body and you still dispose the response. `Request` is the request behind the response. `ElapsedTime` covers the body: it grows until the body has been read to its end (or `Body` or the response is disposed before that), so read it right after the send for the time to the headers. For a response without content it is final at the headers.

Body ownership in short: whoever holds a `UHttpResponse` or `UHttpStreamingResponse` disposes it exactly once; extension methods such as `AsJson<T>()` read from the response and leave the disposal to you.

## Errors

Network and protocol failures (DNS, connection refused, TLS, timeout, malformed response) throw `UHttpException` carrying a `UHttpError` with a `UHttpErrorType`. HTTP 4xx and 5xx responses are *normal* responses with a body: check `StatusCode` or `IsSuccessStatusCode`, or call `EnsureSuccessStatusCode()`, which throws a `UHttpException` of type `HttpError`. Cancelling through the token you pass to `SendBufferedAsync(ct)` throws `OperationCanceledException`. A buffered response larger than `MaxBufferedResponseBodySize` fails with `UHttpErrorType.LimitExceeded` (not retryable; it was `NetworkError` before). A failed proxy CONNECT is an error too, not a response (see [Transport](Transport.md#proxies)). The `GetJsonAsync`/`PostJsonAsync`/... helpers (JSON module) throw `HttpError` for a non-2xx status with a bounded, redacted copy of the response body in `UHttpError.ResponseBody` (use `SendBufferedAsync` for the exact body). `UHttpException.ToString()` prints the structured `[Type] (HTTP n) Message` line, then the inner exception and the stack trace.

<!-- snippet: with UHttpClient client = null; -->
```csharp
try
{
    using var response = await client.Get("/").SendBufferedAsync();
    response.EnsureSuccessStatusCode();
}
catch (UHttpException ex)
{
    Debug.LogError($"Request failed: {ex.HttpError.Type} {ex.HttpError.Message}");
}
```

Timeouts are enforced by the transport: `WithTimeout` (or `DefaultTimeout`) covers each buffered request (for a streaming response it ends when the headers arrive, or over HTTP/2 when a longer upload ends, see Streaming), and an expired request throws `UHttpException` with `UHttpErrorType.Timeout`. A request timeout must be positive and at most `Int32.MaxValue` milliseconds, or `Timeout.InfiniteTimeSpan`: `WithTimeout`, the `UHttpRequest` constructor and `UHttpClientOptions.DefaultTimeout` throw `ArgumentOutOfRangeException` for zero or a larger value. The `UHttpClient` constructor validates `BaseUrl` (an absolute `http://` or `https://` URI with a host), `Proxy` and `PluginShutdownTimeout`. The request timeout starts in the transport, so it does not cover the wait for a `ConcurrencyInterceptor` permit ([Interceptors](Interceptors.md#concurrencyinterceptor)) or for a rate limit token with `RateLimitBehavior.Wait` ([Interceptors](Interceptors.md#ratelimitinterceptor)).
