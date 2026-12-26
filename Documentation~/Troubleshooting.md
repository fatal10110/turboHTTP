# Troubleshooting Guide

Common issues and solutions for TurboHTTP.

## Common Issues

### Request Timeout

**Symptom:** Requests fail with `UHttpErrorType.Timeout`.

**Solutions:**
1.  **Increase Timeout:** `.WithTimeout(TimeSpan.FromSeconds(60))`
2.  **Network Check:** Verify device connectivity.
3.  **DNS Issues:** If DNS is slow, raise `UHttpClientOptions.ConnectionPool.DnsTimeoutMs` (and `ConnectTimeout`).
4.  **Mobile:** Mobile networks can be high latency; default timeout increases on mobile (45s), but you may need more.
5.  **Stalled streamed body:** the request timeout ends when the response headers arrive (over HTTP/2, not before the upload of the request body has ended). Set `UHttpClientOptions.Streaming.StreamingResponseIdleTimeoutMs` to fail a streamed body whose read waits too long (`Timeout`; off by default).
6.  **Timeout values:** a timeout must be positive up to `Int32.MaxValue` ms, or `Timeout.InfiniteTimeSpan`; zero or a larger value throws `ArgumentOutOfRangeException`.
7.  **Waiting for a permit:** the request timeout starts in the transport, so it does not cover the wait for a `ConcurrencyInterceptor` permit, and by default that wait has no bound. A request that never starts is queued behind busy hosts: raise the limits, or build a `ConcurrencyLimiter` with `maxQueueLength` and `maxWait` so waiting fails with `LimitExceeded` or `Timeout` ([Interceptors](Modules/Interceptors.md#concurrencyinterceptor)). The wait of `RateLimitInterceptor` for a token (`RateLimitBehavior.Wait`) is not covered either; each attempt waits at most `maxWaitTime` and at most the request's `Timeout` ([Interceptors](Modules/Interceptors.md#ratelimitinterceptor)).

### SSL/TLS Handshake Failures

**Symptom:** `UHttpErrorType.CertificateError` (the certificate was rejected), or a non-retryable `UHttpErrorType.TlsError` whose message names the TLS failure (for example a protocol version or cipher suite the server and client do not share, or a fatal TLS alert). `InvalidRequest` with a TLS message means the selected TLS backend is not in the build (for example `TlsBackend.BouncyCastle` without the BouncyCastle module).

**Solutions:**
1.  **HTTPS vs HTTP:** Ensure you aren't trying to speak HTTPS to an HTTP port (or vice versa).
2.  **Date/Time:** Check if the device clock is correct.
3.  **Cert Validity:** Verify the server certificate is valid and not expired.
4.  **Intermediates:** Ensure the server sends the full certificate chain.
5.  **iOS/Android:** Check if the OS trusts the specific CA signing the cert.
6.  **Handshake timeout:** the whole handshake is bounded at 30 seconds, with either backend and also inside CONNECT tunnels. A timeout is a retryable `UHttpException` of type `NetworkError` whose inner exception is the `IOException` wrapping a `TimeoutException`.
7.  **ALPN:** a server that selects a protocol the client did not offer fails the handshake (`TlsHandshakeException`, category Negotiation); names other than `h2` and `http/1.1` are offered as given.
8.  **Truncated body without an error:** over `TlsBackend.SslStream` (also `Auto`), an HTTP/1.1 response that has neither `Content-Length` nor chunked coding ends when the connection closes, and a TCP close without `close_notify` looks like a complete body (RFC 9112 section 9.8), so a cut-off download is not reported. Use `TlsBackend.BouncyCastle` or a server that frames its bodies when completeness matters ([Transport](Modules/Transport.md#tls-failures)).
9.  **BouncyCastle on Linux:** it is unavailable there (`TlsProviderSelector.IsBouncyCastleAvailable()` is `false`); selecting it fails before connecting with a non-retryable `InvalidRequest`. Use `Auto` or `SslStream`.

See [Transport](Modules/Transport.md#tls-failures) for how each TLS failure maps to an error type, and [WebSocket](Modules/WebSocket.md#tls-failures) for `wss://`.

### Proxy CONNECT fails

**Symptom:** a request through an HTTP proxy fails with `HttpError` and the proxy's `StatusCode` (for example 403 or 502), or with `InvalidRequest` and `StatusCode` 407.

**Cause:** a failed CONNECT is an error, not a response (it was `NetworkError` before). 407 is `InvalidRequest` when the client cannot answer the challenge: no credentials, no `Basic` offer, or `AllowPlaintextProxyAuth` is off. Any other non-2xx is `HttpError`: retryable only for 500, 502, 503 and 504.

**Solutions:** read `UHttpError.ResponseHeaders` (a redacted copy of the proxy's reply headers, for example `Retry-After`), check the proxy credentials and `NO_PROXY`/`BypassList`, and see [Transport](Modules/Transport.md#proxies).

**Many requests through a proxy wait:** `ConnectionPool.MaxConnectionsPerHost` applies per origin through a proxy (per CONNECT tunnel), and one proxy endpoint carries at most 32 tunnel connections, or `MaxConnectionsPerHost` when that is larger. Forwarded `http://` requests count `MaxConnectionsPerHost` per origin through the proxy, and they count toward the proxy endpoint cap (32, or `MaxConnectionsPerHost` when larger) that they share with CONNECT tunnels. Raise `MaxConnectionsPerHost` if the proxy allows more.

### Response body too large (LimitExceeded)

**Symptom:** `UHttpException` with `UHttpErrorType.LimitExceeded`.

**Cause:** a buffered response is larger than `UHttpClientOptions.MaxBufferedResponseBodySize`, a body is larger than the HTTP/2 `Http2.MaxResponseBodySize` cap, a decompressed body is larger than the decompression limit, or a `ConcurrencyLimiter` queue (`MaxQueueLength`) is full (the first two were `NetworkError` before, the decompression case `Unknown`). It is not retryable: the same request would exceed the limit again. An HTTP/2 header or trailer list over `Http2.MaxHeaderListSize`, a header or trailer block over the connection's hard limit (from `Http2.MaxDecodedHeaderBytes` and `MaxHeaderListSize`), too many interim (1xx) responses, and a proxy CONNECT reply over a line, header block or interim limit fail with it too.

**Solutions:** raise the limit or read the body with `SendStreamingAsync`. The HTTP/2 interim-response limit and the CONNECT limits are fixed: fix the server or proxy.

**Rate limiter:** a `RateLimitExceededException` (also `LimitExceeded`) is not about a size: `RateLimitInterceptor` found no token and did not send the request. Catch it and try again after its `RetryAfter` (null with `maxRequests: 0`, which admits nothing), or use `RateLimitBehavior.Wait` so the request waits for a token, up to `maxWaitTime` ([Interceptors](Modules/Interceptors.md#ratelimitinterceptor)).

### Compressed response fails

**Symptom:** a request with `DecompressionInterceptor` fails with `UHttpErrorType.NetworkError` or `LimitExceeded`.

**Cause:** `NetworkError` (retryable) means the `gzip` or `deflate` body is truncated or corrupt, including a raw-DEFLATE body cut before its final block. `LimitExceeded` (not retryable) means the decoded size passed the decompression limit (default 32 MB) or a bound derived from it. Both were `Unknown` before.

**Solutions:** check the server or proxy for a cut-off body; raise the limit only for a trusted server. An empty `gzip` or `deflate` body of unknown length decodes as empty, and up to 64 KiB after the last `gzip` member is ignored.

### A cookie is not stored

**Symptom:** a `Set-Cookie` with a `Domain` attribute does not reach the next request.

**Cause:** `CookieInterceptor` rejects a `Domain` that names a public suffix (RFC 6265 section 5.3), using the bundled Public Suffix List: `s3.amazonaws.com` and `nsw.edu.au` are rejected, `amazonaws.com` is accepted. When the request host equals the suffix, the cookie is stored host-only. With the define `TURBOHTTP_NO_PUBLIC_SUFFIX_LIST` the jar uses a smaller built-in list, and a predicate passed to `new CookieJar(...)` replaces both lists.

**Solutions:** drop the `Domain` attribute (a host-only cookie) or use the registrable domain; see [Interceptors](Modules/Interceptors.md#redirect-adjacent-interceptors).

### ArgumentException when setting a request header

**Symptom:** `WithHeader`, `WithHeaders`, `request.Headers.Set`/`Add` or building a request with `UHttpClientOptions.DefaultHeaders` throws `ArgumentException`.

**Cause:** the name is not an RFC 9110 token (it has a space, `:`, or is a pseudo-header such as `:path`), or the value has a control character other than HTAB (NUL, CR, LF), DEL, a character above U+00FF, or leading or trailing whitespace. The message gives the character code and position, not the value.

**Solutions:** trim the value, and remove line breaks from values that come from user input or a server. Encode other text (for example with percent-encoding or Base64) before putting it in a header.

### Response body fails with a NetworkError over HTTP/2

**Symptom:** reading a body (buffered or streaming) throws `UHttpException` with `UHttpErrorType.NetworkError` and a message that names `ENHANCE_YOUR_CALM`.

**Cause:** the server sent more than 1024 tiny DATA frames (under 16 bytes each), or empty DATA frames, while the application had not read them, so the client reset that stream (RFC 9113 section 10.5). Other streams of the connection are not affected.

**Solutions:** read the body as it arrives (`SendStreamingAsync` with `ReadAsync`) instead of holding the response unread, and check the server or proxy for a flush-per-byte behavior. Retrying the request is safe only if it is idempotent.

### Response head or chunked body rejected over HTTP/1.1

**Symptom:** a `UHttpException` (`LimitExceeded`, or `NetworkError` for a malformed response) for a response that other clients accept.

**Cause:** the client enforces the limits in [Transport](Modules/Transport.md#http11-response-limits): a response head over 100 KiB or 512 field lines (each `1xx` interim response has its own budget), a line over 64 KiB, trailers over 64 KiB or 512 lines, more than 10 interim responses, and chunk-size lines that do not follow RFC 9112 section 7.1 (whitespace before the size, bare LF, trailing garbage).

**Solutions:** fix the server or proxy, or reduce the size and number of its headers (for example oversized cookies). For `LimitExceeded`, you can also raise the matching `MaxHttp11...` limit on `UHttpClientOptions.Streaming` (the 512-line and chunk-size caps are fixed).

### JSON Deserialization Errors

**Symptom:** Exception when calling `.AsJson<T>()`.

**Solutions:**
1.  **DTO shape:** The default serializer is Unity's `JsonUtility`: mark the class `[Serializable]` and use public fields whose names match the JSON keys exactly. Properties (`{ get; set; }`), dictionary fields and anonymous types are not serialized.
2.  **Top-level arrays:** Deserialize a JSON array into `T[]`, not `List<T>`.
3.  **Other shapes:** Use `Dictionary<string, object>`, or register a full serializer with `JsonSerializer.SetDefault(...)` (see [JSON serializers](APIReference.md#json-serializers)).
4.  **Structure:** Verify the JSON response matches your class structure.
5.  **IL2CPP:** Ensure your DTO class isn't being stripped (see [Platform Notes](PlatformNotes.md)).

### "Cannot access a disposed object" on the second Play

With Enter Play Mode set to skip domain reload (the default for new projects from Unity 6.6), static fields keep their values between Play sessions, and TurboHTTP disposes the previous session's default transport when a new session starts.

A `UHttpClient` that uses the shared default transport (no `UHttpClientOptions.Transport`, and default `TlsBackend`, and no assigned `ConnectionPool`, `Http2` or `Streaming` option) sends each request through the current default, so a client kept in a static field keeps working in the next session.

A client with its own transport keeps that transport, and the connections it opened, for its lifetime: one created with `UHttpClientOptions.Transport`, or with a non-default `TlsBackend`, or any assigned `ConnectionPool`, `Http2` or `Streaming` option (assigning a property counts as configuring the options even when the value equals its default; the client then creates and owns a dedicated transport). TurboHTTP does not replace or dispose it between sessions, and if your code disposes it, the kept client fails with "Cannot access a disposed object". Create such clients once per session and dispose them when the next one starts:

```csharp
using System;
using TurboHTTP.Core;
using UnityEngine;

public static class Api
{
    private static UHttpClient _client;

    public static UHttpClient Client => _client ??= CreateClient();

    private static UHttpClient CreateClient()
    {
        var options = new UHttpClientOptions();
        options.ConnectionPool.ConnectionIdleTimeout = TimeSpan.FromMinutes(5);
        return new UHttpClient(options);
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetClient()
    {
        _client?.Dispose();
        _client = null;
    }
}
```

## Platform-Specific

### iOS

*   **"Cleartext ... is not permitted"**: You are trying to use `http://`, `ws://` or an `http://` proxy. Use HTTPS/WSS, or set `AllowCleartext = true` (ATS keys in Info.plist do not apply to TurboHTTP's raw sockets; see PlatformNotes, "Cleartext traffic").
*   **Background Timeout**: iOS apps have very limited execution time in background (~30s). Requests may be cut off. Background networking is experimental and needs the `TURBOHTTP_BACKGROUND_NETWORKING` define (PlatformNotes).

### Android

*   **"Cleartext ... is not permitted"**: Set `AllowCleartext = true` and permit the host in AndroidManifest.xml (`usesCleartextTraffic`) or the network security config (see PlatformNotes, "Cleartext traffic").
*   **Permission Denied**: Missing `android.permission.INTERNET`.

## Tools

### HTTP Monitor Window
If the HTTP Monitor (Window > TurboHTTP > HTTP Monitor) is empty:
1.  Ensure **Enable HTTP Monitor** is checked in Preferences -> TurboHTTP. Changing it applies to existing Play Mode clients at once.
2.  Create your `UHttpClient` in `Awake` or `Start`, not in a field initializer or constructor of a `MonoBehaviour`. The client decides whether to install the monitor interceptor when it is constructed, and it can only do that while `Application.isPlaying` is true. A client built outside play mode (edit-mode scripts, editor tools or windows, edit-mode tests) is never monitored for the same reason. Unity can construct a component outside play mode and during deserialization, so a client built there is created without the monitor interceptor and the requests you watch are sent by a different, unmonitored client.

### Logging
Enable detailed logging to debug issues:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Observability;

options.Interceptors.Insert(0, new LoggingInterceptor(Debug.Log, LoggingInterceptor.LogLevel.Detailed, logHeaders: true));
```

Sensitive header values are redacted by default (the default list plus every header whose name contains `auth`, `token`, `secret`, `session`, `signature` or `password`, or ends in `-key`), but logged bodies (`logBody: true`) are not redacted. A body preview is the first 500 bytes; control characters in previews, error text and header values are escaped (`\r`, `\n`, `\x1b`), and a binary body (a binary content type or a NUL byte) is shown as `<binary N bytes>`. See [Modules and manual registration](Modules/ModulesAndRegistration.md#http-monitor) for the HTTP Monitor settings.

### Library warnings on devices
Failures TurboHTTP swallows on purpose (background cache stores, dispose-time errors) appear as
`[TurboHTTP]` warnings in the Unity console and device logs. Route them elsewhere with
`UHttpDiagnostics.SetSink(...)` (`TurboHttpDiagnostics.SetSink` forwards to it; see Modules/Core.md, "Diagnostics").
