# Transport Module

The `TurboHTTP.Transport` module is the low-level engine of TurboHTTP. It bypasses `UnityWebRequest` entirely, relying on raw managed sockets and a custom HTTP protocol implementation.

## Default Transport

By default, `UHttpClient` uses the `RawSocketTransport`. It handles:
- **HTTP/1.1**: Keep-alive connection pooling, chunked transfer encoding.
- **HTTP/2**: Multiplexed streams over a single connection, HPACK header compression.
- **TLS/SSL**: see "TLS backends" below.
- **DNS**: Happy Eyeballs (RFC 8305) for fast IPv4/IPv6 fallback.
- **Cleartext policy**: `http://` targets and `http://` proxy legs are refused before any socket is opened (`UHttpErrorType.InvalidRequest`) unless `UHttpClientOptions.AllowCleartext` is `true` (default `false` on iOS/Android players, `true` in the Editor and on desktop) and the platform policy permits the host. See PlatformNotes, "Cleartext traffic".

## TLS backends

`UHttpClientOptions.TlsBackend` selects the TLS provider:

| Value | Behavior |
| :--- | :--- |
| `Auto` (default) | Uses `SslStream` and never falls back to another provider: a certificate or handshake failure is reported to the caller as a `UHttpException` (see "TLS failures" below). Unity's `SslStream` has no ALPN, so connections use HTTP/1.1. |
| `SslStream` | Forces `System.Net.Security.SslStream`. Unity's `SslStream` (Editor and players) has no ALPN, so there is no HTTP/2: connections use HTTP/1.1, and an `h2`-only offer fails with `PlatformNotSupportedException`. |
| `BouncyCastle` | Opt-in (`TURBOHTTP_BOUNCYCASTLE`). Uses the bundled BouncyCastle TLS stack, which negotiates ALPN everywhere: the backend HTTP/2 needs on Unity. |

The platform validates certificates with `SslStream`; TurboHTTP never accepts a certificate the platform would reject, and no option disables validation. BouncyCastle is a transport fallback, never a way around certificate checks.

BouncyCastle is compiled only when `TURBOHTTP_BOUNCYCASTLE` is added to Player Settings > Scripting Define Symbols (for every build target that uses it); the `TurboHTTP.Transport.BouncyCastle` assembly then registers its provider at startup (`BouncyCastleModuleRegistration.EnsureRegistered()` does the same by hand). Without the define, selecting `TlsBackend.BouncyCastle` fails before the client connects, with a non-retryable `UHttpException` of type `InvalidRequest` naming the define, and neither the glue nor the vendored BouncyCastle library (`TurboHTTP.SecureProtocol`) is compiled, so no build contains them, whatever the scripting backend and managed stripping level. When enabled, it validates the certificate chain and host name with the operating system's verifier and trust store: on Windows (Editor and player) with crypt32's SSL chain policy, on macOS (Editor and player) and iOS with the system SecTrust policy, and on Android with the platform trust manager (the app's network security configuration applies). The verifiers never check revocation and never download missing intermediates, and reject the certificate on any failure. On Windows, a root of the Windows root program that is not installed on the machine yet may be downloaded by Windows during the verification, which fails if it takes longer than 10 seconds. At most 3 verifications look for a missing root this way at once: another one waits up to 3 seconds for its turn, then rejects the certificate. None of this has been checked on Windows yet. **Linux is not supported: there is no platform verifier, so `TlsProviderSelector.IsBouncyCastleAvailable()` is `false` there, `PlatformConfig.SupportsHttp2` no longer counts BouncyCastle, and selecting `TlsBackend.BouncyCastle` fails before connecting with a non-retryable `InvalidRequest`; use `Auto`/`SslStream`.** **Validation of the macOS, iOS and Android verifiers on real hardware is pending (#33), so treat `BouncyCastle` as unvalidated there.**

```csharp
var options = new UHttpClientOptions { TlsBackend = TlsBackend.BouncyCastle };
```

### TLS failures

How a TLS failure reaches the caller:

*   Only a certificate verdict (the chain or host name was rejected, or the server rejected the client certificate) is `UHttpErrorType.CertificateError`.
*   A backend the build lacks, or BouncyCastle on Linux, is a non-retryable `InvalidRequest` raised before any connection is made.
*   Negotiation and platform failures (no common protocol version at TLS 1.2 or newer, cipher suite or application protocol, or a malformed handshake; or a runtime that cannot run the handshake) are a non-retryable `TlsError` with the provider's message; the inner exception is a `TlsHandshakeException` with a `Category`.
*   The `SslStream` backend bounds the whole handshake at 30 seconds, as the BouncyCastle backend does, also inside CONNECT tunnels. A timeout reaches the caller as a retryable `UHttpException` of type `NetworkError` whose inner exception is the `IOException` wrapping a `TimeoutException`.
*   **Truncation over `SslStream`.** Over `TlsBackend.SslStream` (and `Auto`, which uses it), an HTTP/1.1 response with neither `Content-Length` nor chunked coding is delimited by the connection close, and a TCP close without `close_notify` reads as the end of that body (RFC 9112 section 9.8), so a truncated body cannot be told from a complete one. A cut inside a TLS record, a short `Content-Length` body and a chunked body fail as usual. Use `TlsBackend.BouncyCastle`, or servers that frame their bodies, when completeness matters.
*   `TlsResult.CipherSuite` is for diagnostics only: BouncyCastle fills it with the IANA code point in hex (for example `0x1301`), `SslStream` leaves it `null`.
*   ALPN names other than `h2` and `http/1.1` are offered as given by both backends. A server that selects a protocol the client did not offer fails the handshake with a `TlsHandshakeException` of category Negotiation.

For `wss://` connections the same failures map to `WebSocketError` values, see [WebSocket](WebSocket.md#tls-failures).

## Proxies

`UHttpClientOptions.Proxy` configures an HTTP proxy. `https://` targets go through a CONNECT tunnel (RFC 9110 section 9.3.6); `http://` targets are forwarded.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
options.Proxy = new ProxySettings
{
    Address = new Uri("http://proxy.example.com:3128"),   // only http:// proxy addresses are supported
    Credentials = new System.Net.NetworkCredential("user", "password"),
    AllowPlaintextProxyAuth = true,                        // required to send the credentials: the proxy leg is cleartext
    BypassList = new[] { "localhost", "*.internal.example.com" }
};
```

*   Without `Address`, the standard environment variables are used (`HTTPS_PROXY`/`HTTP_PROXY`, `NO_PROXY`, lower-case spellings too). Set `UseEnvironmentVariables = false` to ignore them. A `UHttpClient` reads the variables once, when its first request is created, and keeps them for its lifetime: later changes need a new client. An unusable value (a proxy that is not `http://`, or user information it may not use) fails that request's send, not the request builder.
    Only `http://` proxy URLs are supported: an `https://` (or other) value fails the request with `UHttpException` (`InvalidRequest`), never echoing the value.
    A `user:password@` part in an environment proxy URL becomes the proxy credentials only when `UHttpClientOptions.Proxy` sets `AllowPlaintextProxyAuth = true`. Without it the request fails with `UHttpException` (`InvalidRequest`), which does not echo the value, instead of silently dropping the credentials. The userinfo is never kept in the resolved proxy address. The same rule applies to `client.WebSocket()` (see [WebSocket](WebSocket.md)). An explicit `ProxySettings.Address` with a `user:password@` part is rejected: set `Credentials` and `AllowPlaintextProxyAuth` instead.
*   **A failed CONNECT is an error, not a response.** A 407 the client cannot answer is `UHttpException` (`InvalidRequest`) with `StatusCode` 407. Any other non-2xx reply is `HttpError` with the proxy's `StatusCode` (not retryable, except 500, 502, 503 and 504, which are); these were `NetworkError` before. `UHttpError.ResponseHeaders` carries a redacted copy of the proxy's reply headers (for example `Retry-After`). The client accepts up to 10 interim 1xx responses before the CONNECT reply. A 407 body is drained to reuse the connection only up to 64 KB; a larger body is not drained and the authenticated CONNECT goes out on a new proxy connection (the same cap as for a forwarded `http://` request).
*   Bypass rules (`BypassList` and the comma-separated `NO_PROXY`): `example.com` matches that host only; `.example.com` matches `example.com` and every subdomain (curl semantics); `*.example.com` matches subdomains only, not the apex; CIDR rules (`10.0.0.0/8`, `fd00::/8`) match IP-literal hosts only, host names are never resolved for them. Any rule may end in `:port`. `NO_PROXY` entries have two extra forms that `BypassList` does not: a lone `*` bypasses the proxy for every host, and a bare domain (`example.com`) matches that domain and its subdomains, as in curl. In `BypassList` a bare domain stays an exact host and `*` matches nothing.
*   `ProxySettings.AllowHttpProxyFallbackForHttps` (default `false`) only matters for environment-variable proxies: an `https://` target reads `HTTPS_PROXY` alone, so without `HTTPS_PROXY` it connects directly; with the flag set it falls back to `HTTP_PROXY`. It has no effect on an explicit `Address`.
*   Proxy credentials are sent only to the proxy, as `Proxy-Authorization`, and only in answer to a 407 that offers `Basic`; because the proxy leg is cleartext, `AllowCleartext` and `ProxySettings.AllowPlaintextProxyAuth` must both allow it. `Basic` (RFC 7617 section 4) puts the password in cleartext on the wire, so without `AllowPlaintextProxyAuth = true` the credentials are not sent. On iOS and Android players also set `AllowCleartext = true`, since the proxy leg is cleartext there too (default `false` on mobile). Once the proxy has answered a challenge, forwarded `http://` requests through a Basic proxy send `Proxy-Authorization` preemptively (this also needs `AllowPlaintextProxyAuth`), so a request whose body cannot be sent twice fails with 407 only on the first request. The credentials never reach the origin server, logs or exceptions. A CONNECT tunnel is reused only by requests that use the same proxy credentials as the one that opened it, so two users of one process never share an authenticated tunnel. `RequestMetadataKeys.ProxySettings` holds only a request-level override (`WithProxy` stores an opaque, read-only copy there): the client's resolved proxy is not readable from request metadata. See PlatformNotes, "Cleartext traffic".
*   **Credential checks.** `ProxySettings.Validate` refuses credentials Basic cannot send (RFC 7617 section 2: a user name with `:`, or a control character in either part) with `ArgumentException`. The check and the `Proxy-Authorization` header both use the values `NetworkCredential` returns (`UserName`, `Password`). Unity's runtime returns a password only up to its first NUL, so `Validate` also rejects a password that `NetworkCredential` cuts this way, instead of sending the shortened one. A `ProxySettings` that you put into request metadata yourself (`RequestMetadataKeys.ProxySettings`) does not go through `Validate`, so it gets the same credential check when the request is sent, and the request fails with `UHttpException` (`InvalidRequest`). Environment userinfo (`user:password@` in `HTTP_PROXY`/`HTTPS_PROXY`) is checked as decoded strings, `%00` included, before it becomes a credential.
*   **Connection limits through a proxy.** `ConnectionPool.MaxConnectionsPerHost` applies per origin through a proxy, counted per CONNECT tunnel key, so one busy origin does not use up the permits of another. One proxy endpoint carries at most 32 tunnel connections, or `MaxConnectionsPerHost` when that is larger. Forwarded `http://` requests count `MaxConnectionsPerHost` per origin through the proxy. They also count toward the proxy endpoint cap (32, or `MaxConnectionsPerHost` when larger), which they share with CONNECT tunnels. Concurrent connections to one host share one DNS lookup, and `ConnectionPoolOptions.DnsTimeoutMs` bounds each connection's wait for it.
*   **HTTP/2 through CONNECT is off by default.** Inside a CONNECT tunnel the TLS handshake offers only ALPN `http/1.1`, so requests through a proxy use HTTP/1.1. Set `UHttpClientOptions.Http2.EnableHttp2ThroughConnectTunnels = true` to offer `h2` then `http/1.1`, like a direct connection: an origin that selects `h2` then gets one shared HTTP/2 connection per origin and proxy. HTTP/2 through a tunnel has passed Editor validation only, not yet on iOS or Android devices (#103), so leave it off for device builds until that validation is recorded. Direct connections are not affected by this option; they offer `h2` whenever the TLS backend can negotiate ALPN, which on Unity means `TlsBackend.BouncyCastle`, while `Http2Options.Enabled` is `true` and the origin has not required HTTP/1.1 (see "HTTP/2" below).

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
options.Http2.EnableHttp2ThroughConnectTunnels = true;   // default false: HTTP/1.1 inside CONNECT tunnels
```

## HTTP/2

HTTP/2 over TLS is selected only through ALPN (RFC 9113 section 3.2), and Unity's `SslStream` cannot send or report ALPN. It therefore needs the BouncyCastle backend: add `TURBOHTTP_BOUNCYCASTLE` to Player Settings > Scripting Define Symbols and set `UHttpClientOptions.TlsBackend = TlsBackend.BouncyCastle`. With `Auto` or `SslStream` every HTTPS connection uses HTTP/1.1, and on Linux there is no HTTP/2 at all because `BouncyCastle` is unavailable there (see "TLS backends"). Check `(HttpTransportFactory.Capabilities & TransportCapabilities.Http2) != 0` at run time. When active, concurrent requests to the same origin share a TCP connection. Tune it with `UHttpClientOptions.Http2`, and the connection pool with `UHttpClientOptions.ConnectionPool`:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
options.Http2.MaxFrameSize = 64 * 1024;   // advertised to the server; default 16384
options.ConnectionPool.MaxConnectionsPerHost = 8;
options.ConnectionPool.ConnectTimeout = TimeSpan.FromSeconds(10);
```

*   **Turning HTTP/2 off.** `Http2.Enabled` defaults to `true`. With `false`, every TLS handshake of the client, direct or inside a CONNECT tunnel, offers only ALPN `http/1.1`, every request uses HTTP/1.1, and the other `Http2` options have no effect (`EnableHttp2ThroughConnectTunnels` included). There is no per-request override: use a second client.
*   **A server that requires HTTP/1.1.** After the error code HTTP_1_1_REQUIRED (RFC 9113 section 7), in RST_STREAM or GOAWAY, the transport uses HTTP/1.1 for that origin from then on (it remembers up to 256 such origins). The refused request is sent once more over HTTP/1.1 when its body can be sent again (or the request was refused before it got a stream, so the body was not read) and either the server did not process it (RFC 9113 section 8.7) or its method is idempotent (RFC 9110 section 9.2.2); otherwise it fails with `NetworkError`.
*   **Server push is off.** `Http2.EnablePush` defaults to `false` (the client advertises `ENABLE_PUSH = 0`, and a PUSH_PROMISE it receives anyway is a connection error). Push is not implemented: setting it to `true` only makes the client refuse each promise with RST_STREAM.
*   **Receive windows.** `Http2.InitialWindowSize` is the window each response stream starts with: 1 MiB (1048576) by default (it was 65535), from 1 to 2^31-1 (2147483647). The connection receive window is raised right after the handshake, and then topped up, to max(65535, min(`Streaming.MaxConnectionBufferedBytes`, max(1 MiB, `InitialWindowSize`))), and the connection stops granting window while more than `MaxConnectionBufferedBytes` is buffered unread. The unread bytes one stream may buffer are capped by `Streaming.DefaultHttp2PerStreamReceiveBufferBytes` (raised to at least `InitialWindowSize` and `MaxFrameSize`; a stream that overflows it is reset). `Streaming.DefaultStreamingReceiveBufferBytes` is not read by HTTP/2.
*   **Memory of unread responses.** A response that is read slowly or not at all can hold up to `Http2.InitialWindowSize` bytes of body data (1 MiB by default, 64 KiB before); nothing is allocated up front. All unread responses of one connection together hold at most `Streaming.MaxConnectionBufferedBytes` plus one connection window (8 MiB + 1 MiB by default). When that is used up, for example by about nine unread responses of 1 MiB, no response of the connection receives more data until some of it is read or disposed. A response still being received whose buffered data nobody reads for `Streaming.Http2StallTimeoutSeconds` (60) is ended, whether or not that budget is used up: its reader gets a `UHttpException` (`Timeout`). Responses that were already received in full are ended this way only while another stream is open and they hold the connection window back, the oldest first and only as many as needed. A response the server reset counts too while its data is unread; its reader gets the reset error, not a `Timeout`. Read or dispose every streamed response. To use less memory, lower `Http2.InitialWindowSize` (per response; 65535 is the old default) or `Streaming.MaxConnectionBufferedBytes` (per connection).
*   **Download speed and the window.** A stream receives at most one window per round trip. In a benchmark on CoreCLR over loopback (a Debug build on a shared machine; not Unity and not a device), a 1 MiB HTTP/2 download took 1.2 to 1.35 times as long as the same download over HTTP/1.1 with TLS with the 1 MiB window, and 2.2 to 2.5 times with 65535 bytes (median times).
*   **Header block limits.** The connection's hard header-block limit is the larger of `Http2.MaxHeaderListSize` and `Http2.MaxDecodedHeaderBytes`, capped at 4 MiB (a larger `MaxHeaderListSize` is advertised as 4 MiB). A header list above `MaxHeaderListSize` but within that limit fails only its own request, with a non-retryable `LimitExceeded`; the connection stays usable. A header block over the hard limit ends the connection: the request it answers fails with a non-retryable `LimitExceeded`, the connection's other requests with `NetworkError`.
*   **What the client advertises.** The initial SETTINGS frame carries `Http2.EnablePush`, `Http2.MaxConcurrentStreams`, `Http2.InitialWindowSize`, `Http2.MaxHeaderListSize`, and `Http2.MaxFrameSize` when it is not 16384 (RFC 9113 Section 6.5.2). A larger `MaxFrameSize` lets the server send bigger DATA frames; frames above 16384 bytes are accepted only after the server acknowledges the settings. `MaxConcurrentStreams` limits only streams the server opens (server push), not how many requests the client runs at once: that is the server's own limit times `Http2.MaxConnectionsPerOrigin`.
*   **One connection per origin by default.** `Http2.MaxConnectionsPerOrigin` (default 1, as RFC 9113 Section 9.1 recommends) lets a server that advertises a low concurrent-stream limit get more connections: another opens only when every connection of the origin has reached that limit, and the count never exceeds the maximum. At the maximum, requests wait for a free stream.
*   **Optional PING before reusing an idle connection.** With `Http2.ReuseProbeIdleThreshold` above zero, a request about to use a connection that received nothing for that long first sends one PING and waits up to `Http2.PingTimeout`. A connection that does not answer is closed and the request goes out on a fresh one, also when its body can be sent only once. The default is 15 seconds on iOS and Android players, where a network change or a carrier NAT can drop an idle connection without a sign, and `TimeSpan.Zero` (off) in the Editor and on desktop. A value you set, `TimeSpan.Zero` included, replaces the platform default. The probe costs that request one round trip, idle PINGs cost battery and peers may treat frequent PINGs as abuse.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
options.Http2.MaxConnectionsPerOrigin = 2;                          // default 1
options.Http2.ReuseProbeIdleThreshold = TimeSpan.FromSeconds(60);   // default 15 s on iOS/Android players, TimeSpan.Zero (off) elsewhere
```

## Allocation-conscious pipeline

- **ValueTask:** hot paths avoid allocating `Task` objects.
- **Pooled buffers:** buffers are leased from the shared pool and returned on every path.
- **Header parsing:** HTTP/1.1 and HTTP/2 headers are parsed directly from read spans.

Every peer-controlled size (header bytes and lines, frames, CONTINUATION blocks, decompressed bodies, queues) is bounded.

### HTTP/1.1 response limits

*   A limit below that names a property in parentheses is a property of `UHttpClientOptions.Streaming`: it can be raised (up to 4 MiB, or 100 interim responses) but not switched off. The caps of 512 field lines and 256 bytes per chunk-size line are fixed. A response over any of these limits fails with a non-retryable `UHttpException` (`LimitExceeded`; it was a retryable `NetworkError` before).
*   A response head (status line and field lines) is capped at 100 KiB of wire bytes (`MaxHttp11HeaderBytes`), counting the CRLF of every line, and at 512 field lines. The budget is per head: every `1xx` interim response has its own budget, and the final head starts a new one. An over-limit head fails the response with a `UHttpException` and a fixed message that never echoes peer bytes.
*   One line of a head or trailer section (the status line, or a field line) is capped at 64 KiB (`MaxHttp11FieldLineBytes`).
*   At most 10 interim 1xx responses are read before the final one (`MaxHttp11InterimResponses`).
*   A trailer section is capped at 64 KiB (`MaxHttp11TrailerBytes`) and 512 field lines. As in the head, a folded line (obs-fold) in a chunked trailer section is unfolded, with one space per fold (RFC 9112 section 5.2), instead of failing the response.
*   Chunk-size lines follow RFC 9112 section 7.1 exactly: hexadecimal size, optional well-formed chunk extensions (checked, then ignored), CRLF, at most 256 bytes. A bare LF or CR, whitespace before the size, or trailing garbage fails the response with a `UHttpException` instead of being tolerated. The same grammar applies when a proxy CONNECT reply body is drained.
*   `Content-Length` is `1*DIGIT` per member. A list such as `Content-Length: 5, 5` (or two lines with the same number) whose members are numerically identical is accepted as one length (RFC 9110 section 8.6); different values, a non-digit member, an empty member or a value above `long.MaxValue` fail the response (RFC 9112 section 6.3). In every other list-valued field an empty list member is ignored, and optional whitespace around a member is SP or HTAB only.

### HTTP/2 flood protection

A server that sends more than 1024 tiny DATA frames (payload under 16 bytes) or empty DATA frames while the application has not read them gets that stream reset with `RST_STREAM(ENHANCE_YOUR_CALM)` (RFC 9113 section 10.5). It is a stream error: other streams of the connection keep running, and the body read of the reset response fails with `UHttpException` (`NetworkError`). Reading the body steadily keeps the counter low, so only a peer that floods a reader that is not consuming is affected.

### Request bodies and early responses

*   **HTTP/1.1.** A final non-2xx response that arrives while the request body is still being sent stops the upload, over TLS and for large buffered bodies as well as for streamed cleartext bodies (before, only streamed cleartext bodies were stopped).
*   **HTTP/1.0 peers.** A connection to a server that answers with HTTP/1.0 is closed after each response: HTTP/1.0 keep-alive is not honored, so a chunked upload never reaches an HTTP/1.0 server on a reused connection.
*   **HTTP/2.** A `Host` header you set becomes `:authority` and is not sent as a field. It must be `host[:port]` without userinfo; two `Host` values or an invalid one fail the request with `UHttpException` (`InvalidRequest`). When the server has sent a complete response while an upload is still blocked on flow control, the client ends the stream with `RST_STREAM(NO_ERROR)` instead of waiting for window.

### Upload write size

*   **Default.** HTTP/1.1 writes a request body, streamed or a large `byte[]` one, up to 256 KiB at a time (it was 32 KiB). HTTP/2 keeps 32 KiB, and so does a connection over `SslStream` (`TlsBackend.SslStream`, and `Auto`, which uses it), so by default the larger size applies to `http://` requests and to `https://` over BouncyCastle. A source that returns less per read is sent as it arrives.
*   **Memory.** A streamed upload rents one send buffer of at most 256 KiB (less when its known length is smaller); a `byte[]` body is written from its own array. The buffer comes from the shared array pool, which can keep it after the request for later use.
*   **Early responses.** A final response is checked for between writes, so up to 224 KiB more of the body than before can leave before the upload stops.
*   **Lowering it.** A value assigned to `Streaming.DefaultStreamingSendBufferBytes` is used as it is, for HTTP/1.1 and HTTP/2 and over every TLS backend; `32 * 1024` gives the old HTTP/1.1 write size. As with every `Streaming` property, assigning it makes the client build its own transport.
*   **Measured.** A loopback write loop without TurboHTTP on Mono 6.8, on a shared machine, wrote to a plain socket at 466 to 1035 MiB/s with 32 KiB writes and at 3090 to 3282 MiB/s with 256 KiB writes. On .NET 8 an HTTP/1.1 upload through TurboHTTP was not faster beyond the noise. The effect in the Unity Editor or in a player, IL2CPP included, has not been measured.

### Connection reuse after a response

The pool reuses the most recently returned idle connection first, so connections that a lower load no longer needs stay idle and are closed after `ConnectionIdleTimeout`.

An HTTP/2 connection without open streams is also closed after `ConnectionPoolOptions.ConnectionIdleTimeout`, with GOAWAY (RFC 9113 section 6.8), and the next request opens a new one. With a timeout below 5 seconds it can close up to 5 seconds late.

A keep-alive HTTP/1.1 connection is returned to the pool only when nothing but the complete response arrived. Bytes the server sent after the end of a response (a protocol violation, or a response smuggled onto the connection) close the connection instead of being parsed as the answer to the next request. Detection depends on the TLS backend:

*   **BouncyCastle:** the stream reports plaintext it has already decrypted, and the start of a record it cannot decrypt yet, so such a connection is always closed instead of reused.
*   **SslStream:** `SslStream` exposes no such information. Only bytes still in the kernel receive buffer (`Socket.Available`) are noticed; plaintext that `SslStream` has already buffered is not visible, so detection there is best effort.

## Supported transports

TurboHTTP 1.0 supports only its own transports as `UHttpClientOptions.Transport` (or as the `HttpTransportFactory` default):

| Transport | Module | Use |
| --- | --- | --- |
| `RawSocketTransport` | `TurboHTTP.Transport` | The default network transport (used when `Transport` is not set). |
| `MockTransport`, `MockHttpServer.CreateTransport()`, `RecordReplayTransport` | `TurboHTTP.Testing` | Tests without the network; see [Testing](Testing.md). |

The factory owns the default transport it created: `Register`, `SetForTesting` and `Reset` dispose a default that the previous factory already created, so register a factory before you send requests. A transport you pin with `SetForTesting` stays yours, and a failed default creation is retried on the next `Default` read.

### Sharing a connection pool

Several `RawSocketTransport`s can use one `TcpConnectionPool`, for example to give clients different `Http2Options` (such as one with `Enabled = false`, which keeps that client on HTTP/1.1). Pass `ownsPool: false`: disposing such a transport ends only its own requests and response bodies, closes the connections they hold and its HTTP/2 connections, and leaves the pool and its idle HTTP/1.1 connections usable. You dispose the pool after the last transport that uses it. With the default, `ownsPool: true`, `Dispose` disposes the pool.

```csharp
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;

using var pool = new TcpConnectionPool(new ConnectionPoolOptions()); // disposed last
var transport = new RawSocketTransport(pool, new Http2Options(), new StreamingOptions(), ownsPool: false);
using var client = new UHttpClient(new UHttpClientOptions { Transport = transport, DisposeTransport = true });
```

Transports on one pool share its idle HTTP/1.1 connections and its per-host connection limit; HTTP/2 connections are never shared. The pool uses one TLS backend, chosen when it is created (`new TcpConnectionPool(options, tlsBackend)`).

Third-party `IHttpTransport` implementations are not supported in 1.0. A transport needs contracts that are still internal (reading stream and factory request bodies, request trailers, the transport behavior flags), so a custom transport cannot send `WithStreamBody` or `WithBodyFactory` uploads, and members may be added to `IHttpTransport` in a minor release until custom transports are supported. Public custom transport support is planned (#1237). To count, log, change or short-circuit requests, write an interceptor instead ([Interceptors](Interceptors.md)).
