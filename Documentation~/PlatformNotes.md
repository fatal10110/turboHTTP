# Platform Support & Compatibility

TurboHTTP is designed to run reliably across major Unity platforms, supporting both Mono and IL2CPP scripting backends.

## Supported Platforms Matrix

| Platform | Scripting Backend | Status | HTTP/2 | Notes | Validation |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Windows** | Mono / IL2CPP | ✅ Supported | With `TlsBackend.BouncyCastle` | `SslStream` uses the runtime TLS stack (UnityTls) with a TLS 1.2 floor enforced by TurboHTTP; it negotiated TLS 1.2 where recorded (macOS, Android), and Windows is not recorded yet. See "Negotiated TLS versions" below. | Mono and IL2CPP player runs done (#404, #1225) |
| **macOS** | Mono / IL2CPP | ✅ Supported | With `TlsBackend.BouncyCastle` (SecTrust verifier validated in the Editor and in Mono and IL2CPP players on Apple Silicon, #286) | As Windows. | Editor, Mono and IL2CPP players run on an M2 Mac (#286); x86_64 not run |
| **Linux** | Mono / IL2CPP | ⚠️ Partly validated | Unavailable (`TlsProviderSelector.IsBouncyCastleAvailable()` is false: BouncyCastle has no platform verifier on Linux, and selecting it fails before connecting) | Mono and IL2CPP (Stripping High) standalone players were run under WSL2 (Ubuntu 24.04, x64) with Unity 2022.3 and Unity 6.7 and `SslStream`. Not run: Dedicated Server and Arm64 builds, and the full suite on Ubuntu 22.04. With incremental GC on, the Mono player can crash in its Boehm GC (a runtime issue, #423): in 10 of 140 launches on Unity 2021.3, and in both launches tried on 2022.3. An HTTP/2 connection sometimes releases its resources late or not at all after it was disposed (#1719). A private CA must be in the system bundle file (`/etc/ssl/certs/ca-certificates.crt`): on Ubuntu 20.04, 22.04 and 24.04 (containers), the hashed certificate directory, `SSL_CERT_FILE` and `SSL_CERT_DIR` had no effect, and without the bundle file every HTTPS connection fails (#1970). No native (non-WSL2) Linux run. | Open: #436 |
| **iOS** | IL2CPP | ✅ Supported | With `TlsBackend.BouncyCastle` (validated on one device: HTTP/2 via ALPN, public chains) | Requires AOT-safe configuration. IPv6-only (NAT64) networks are **not verified** in v1.0 (see "IPv6 and NAT64" below). Only current iOS was validated; older iOS versions are **not verified** (see "iOS versions" below). | Run on one iPhone (iOS 27, Stripping Low and High, network changes, suspend/resume; #99). NAT64: #1283. Older iOS: #1302 |
| **Android** | IL2CPP | ✅ Supported | With `TlsBackend.BouncyCastle` (not device-validated) | ARM64 only: ARMv7 (32-bit) is not supported in v1.0 (see "Android (IL2CPP)" below). Restrictions on cleartext apply. | Open: #99 |
| **WebGL** | IL2CPP | ❌ Unsupported in v1.0 | n/a | Browsers provide no raw sockets. A WebGL player build fails at build time with an explanatory error instead of failing every request at runtime. A multi-target project that keeps TurboHTTP out of its WebGL code path can opt out by adding the scripting define `TURBOHTTP_ALLOW_WEBGL_BUILD` to the WebGL Player Settings (Other Settings > Scripting Define Symbols); that build compiles without TurboHTTP.Transport, TurboHTTP.WebSocket.Transport and TurboHTTP.Complete, so no default transport is registered and creating a `UHttpClient` without its own transport throws `InvalidOperationException`. Support is planned for a later release. | n/a |
| **Consoles** | IL2CPP | Untested | Unknown | Not tested on any console. The socket implementation varies by platform SDK (see `ConnectionPoolOptions.SocketIoMode`). | None |

## Platform Defaults

TurboHTTP automatically allows the runtime platform to determine optimal defaults.

| Feature | Desktop / Editor | Mobile (iOS/Android) |
| :--- | :--- | :--- |
| **Request Timeout** | 30 seconds | 45 seconds |
| **Connections per host** (`ConnectionPoolOptions.MaxConnectionsPerHost`) | 16 | 8 |
| **Pooled connection idle timeout** (`ConnectionPoolOptions.ConnectionIdleTimeout`; HTTP/1.1 and HTTP/2) | 120 seconds | 45 seconds (needs device validation, #99) |
| **HTTP/2 reuse probe** (`Http2Options.ReuseProbeIdleThreshold`) | off | 15 seconds (needs device validation, #717) |
| **Reused-connection first-byte timeout** (`ConnectionPoolOptions.ReusedConnectionFirstByteTimeout`) | 10 seconds | 10 seconds |
| **TCP keepalive** (`SO_KEEPALIVE`) | on, OS probe timing (Unity's .NET profile exposes no timing options) | on, OS probe timing (needs device validation, #99) |
| **TLS Provider** | SslStream (an explicit `TlsBackend.BouncyCastle` verifies chains with crypt32 on Windows and SecTrust on macOS; unsupported on Linux, where selecting it fails before connecting with a non-retryable `InvalidRequest`) | SslStream (Auto never falls back to BouncyCastle; define `TURBOHTTP_BOUNCYCASTLE` and select `TlsBackend.BouncyCastle` explicitly to use it; on devices it verifies chains with SecTrust / the Android trust manager; device validation pending) |

### Overriding Defaults

```csharp
var options = new UHttpClientOptions
{
    // Force a global timeout
    DefaultTimeout = TimeSpan.FromSeconds(60)
};
```

To override connection concurrency, configure the connection pool:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
options.ConnectionPool.MaxConnectionsPerHost = 4;
```

A reused HTTP/1.1 connection that sends no response byte within `ReusedConnectionFirstByteTimeout` after an
idempotent request (GET, HEAD, PUT, DELETE or OPTIONS, with a replayable body) is closed and the request is
sent once more on a newly connected socket, directly or through the proxy alike. That retry connection waits
for the response until the request timeout, like any other fresh connection, and is not retried again. The
bound is a time to first byte: a server slower than it to start answering a request sent on a reused
connection receives the request twice, and the response arrives after the bound plus its time to first byte.
A POST is never replayed and keeps waiting until the request timeout. `Timeout.InfiniteTimeSpan` turns this off.

## Negotiated TLS versions

Recorded against www.google.com on Unity 2021.3.45f2:
- Android API 23 emulator (run w1108);
- an Android 12 / API 31 arm64 phone, IL2CPP player, 2026-12-12;
- macOS arm64, 2026-11-23 (#607): the Editor (Mono), a Mono standalone player and an IL2CPP standalone player. The provider tests log `TLS <backend> host=... version=...`.

`SslStream` (UnityTls, with the TLS 1.2 floor that TurboHTTP enforces) negotiated TLS 1.2 everywhere it was recorded, even though the server offers TLS 1.3. The BouncyCastle backend negotiated TLS 1.3. No TLS 1.3 negotiation by `SslStream` is claimed on any Unity 2021.3 runtime.

| Backend | Android API 23 emulator | Android API 31 phone | macOS (Editor, Mono and IL2CPP players) | Windows, Linux, iOS devices |
| :--- | :--- | :--- | :--- | :--- |
| `SslStream` | TLS 1.2 (recorded) | TLS 1.2 (recorded) | TLS 1.2 (recorded) | not recorded |
| BouncyCastle | TLS 1.3 (recorded) | TLS 1.3 (recorded) | TLS 1.3 (recorded) | not recorded |

**Truncation over `SslStream`.** With `TlsBackend.SslStream` (and `Auto`, which uses it), an HTTP/1.1 response with neither `Content-Length` nor chunked coding is delimited by the connection close, and a TCP close without `close_notify` reads as the end of the body (RFC 9112 section 9.8): a truncated body cannot be told from a complete one. This was recorded on .NET 8 and, with Unity 2022.3, in the Editor (Mono, Windows), in Windows (Mono and IL2CPP) and Linux (Mono) players, and on Android (IL2CPP: one phone and emulators from API 23 to 36). iOS and macOS are not recorded. Use `TlsBackend.BouncyCastle`, or servers that frame their bodies, when completeness matters ([Transport](Modules/Transport.md#tls-failures)). `TlsResult.CipherSuite` is a hex code point (for example `0x1301`) with BouncyCastle and `null` with `SslStream`.

A custom `ITlsProvider` is accepted only for WebSocket (`WebSocketConnectionOptions.TlsProvider`, `wss://`). It replaces the built-in providers, so it alone must validate the chain, the host name (subjectAltName only) and the TLS 1.2 minimum; see [WebSocket](Modules/WebSocket.md#custom-tls-provider). `UHttpClientOptions` has no such option.

## HTTP/2 needs the BouncyCastle backend

HTTP/2 over TLS is selected only through ALPN (RFC 9113 section 3.2). Unity's `SslStream` (Mono with
UnityTls, in the Editor and in Mono and IL2CPP players on every platform) accepts the ALPN options but
never sends them and cannot report a negotiated protocol (mono#12880). With the default `TlsBackend.Auto`
(or `TlsBackend.SslStream`) every HTTPS connection therefore uses HTTP/1.1, and TurboHTTP reports no
ALPN and no HTTP/2 capability for it (`(HttpTransportFactory.Capabilities & TransportCapabilities.Http2) != 0` is false without BouncyCastle).
`Auto` never switches to BouncyCastle by itself.

To use HTTP/2, add `TURBOHTTP_BOUNCYCASTLE` to Player Settings > Scripting Define Symbols and set
`UHttpClientOptions.TlsBackend = TlsBackend.BouncyCastle`; see [Transport](Modules/Transport.md) for its
certificate validation per platform. BouncyCastle is unavailable on Linux (`PlatformConfig.SupportsHttp2` does not count it there), so Linux builds use HTTP/1.1.

**Unity 6.7 CoreCLR players (experimental, as Unity marks that backend).** The statements above are about Mono
and IL2CPP. A CoreCLR standalone player runs on .NET 10, whose `SslStream` sends ALPN and reports the result:
on Linux and Windows x64 with Unity 6000.7.0f1, `TlsBackend.Auto` and `TlsBackend.SslStream` negotiated `h2` over
TLS 1.3 with three public servers and used HTTP/2 without BouncyCastle, and expired, untrusted and wrong-host
certificates were refused (#1973). This was recorded in test players and is not a supported configuration yet.

## Known limitation: TLS server name for IP-address hosts

For `https://` requests to an IP address (for example `https://127.0.0.1/` or `https://[::1]/`),
RFC 6066 section 3 says the client sends no `server_name` (SNI) extension. The BouncyCastle
provider follows that. Unity's own `SslStream` (Mono with UnityTls, used in the Editor and in
players) sends the address as `server_name` anyway. It derives SNI from the TLS target host, and
the same target host is the name the server certificate is checked against (its iPAddress entries),
so TurboHTTP cannot leave it out without weakening certificate validation. Certificate checks still
apply in full; only the extra extension goes out.

Most servers ignore an IP address in SNI. If yours rejects it, connect through a DNS name, or define
`TURBOHTTP_BOUNCYCASTLE` and select `TlsBackend.BouncyCastle` for that client.

## Cleartext traffic

TurboHTTP opens raw sockets, so the operating system's cleartext rules (iOS App Transport
Security, the Android network security configuration) are never applied to its connections.
TurboHTTP applies its own policy instead, before it resolves or connects any address:

- **What counts as cleartext:** an `http://` request, a `ws://` WebSocket, and the leg to an
  `http://` proxy (CONNECT and `Proxy-Authorization` travel unencrypted even for an `https://` or
  `wss://` target).
- **The switch:** `UHttpClientOptions.AllowCleartext` for HTTP and
  `WebSocketConnectionOptions.AllowCleartext` for WebSocket (the `client.WebSocket(...)` and `client.WebSocketBridge(...)` extensions
  copies the client's value, and applies the client's proxy, so the leg to an `http://` proxy needs it). It defaults to `CleartextTrafficPolicy.DefaultAllowCleartext`:
  **`false` on iOS and Android players**, `true` in the Editor and on desktop.
- **Platform policy:** when the switch is `true`, an installed `CleartextTrafficPolicy.PlatformPolicy`
  must also permit the host. On Android players the TurboHTTP Unity module installs one that asks
  `NetworkSecurityPolicy.isCleartextTrafficPermitted(host)`, so `android:usesCleartextTraffic` or a
  network security config domain rule is still needed on Android 9+. The TurboHTTP.Complete startup
  hook installs it, and an app's own policy installed earlier is kept. If your build strips or
  excludes TurboHTTP.Complete (for example with `TURBOHTTP_NO_BOOTSTRAP`), call
  `AndroidCleartextTrafficPolicy.EnsureRegistered()` (`TurboHTTP.Unity.Mobile.Android`) once at startup,
  under `#if UNITY_ANDROID || UNITY_EDITOR` (the `using` line too): the type exists only in Android
  builds and the Editor. Without a platform policy, `AllowCleartext = true`
  permits cleartext to every host. On iOS no Info.plist key is
  read; `AllowCleartext = true` is the explicit opt-in, and ATS keys only affect `UnityWebRequest`
  and other OS stacks.
- **Refusal:** HTTP throws `UHttpException` with `UHttpErrorType.InvalidRequest`; WebSocket throws
  `WebSocketException` with `WebSocketError.CleartextNotPermitted`. No socket is opened.
- **Proxy credentials (CONNECT tunnels):** for `https://` and `wss://` targets through a proxy,
  Basic proxy credentials are sent only in answer to a 407 whose `Proxy-Authenticate` offers
  `Basic` (RFC 9110 section 11.7.1), and only over a proxy leg that `AllowCleartext` permits
  (RFC 7617 section 4). The HTTP transport also requires `ProxySettings.AllowPlaintextProxyAuth`.
- **Proxy credentials (HTTP forward proxying):** for `http://` targets the forwarded request goes
  out without `Proxy-Authorization`. When the proxy answers 407 with a `Proxy-Authenticate` that
  offers `Basic`, the HTTP transport resends the request once with Basic credentials, provided
  `ProxySettings.AllowPlaintextProxyAuth` is `true` (the request is cleartext, so it also needs
  `AllowCleartext`) and the request body can be sent again. Otherwise (no Basic offer, a stream
  body that cannot be replayed, or a second 407) the 407 response is returned to the caller.

```csharp
using TurboHTTP.WebSocket;

// Local development server over plain HTTP / ws:// on a device:
var client = new UHttpClient(new UHttpClientOptions { AllowCleartext = true });
var wsOptions = new WebSocketConnectionOptions { AllowCleartext = true };
```

Device behaviour (the Android JNI policy, iOS players) is pending physical-device validation (#99).

## Platform-Specific Configurations

### iOS (IL2CPP)

#### iOS versions
v1.0 was validated on current iOS only: an iPhone on iOS 27.0.1 and the iOS 26.4 simulator. Older iOS versions are **not verified** in v1.0. (iOS 15.0 is only the deployment target of TurboHTTP's own test builds; it is not a stated minimum for the package.) The oldest-supported-iOS run is #1302 (v1.1). If your app supports older iOS versions, test TurboHTTP on the oldest one before release.

**BouncyCastle certificate verification on Apple platforms** calls `SecTrustEvaluateWithError`, which needs macOS 10.14 or iOS 12 or later. On an older OS every server certificate is rejected with "SecTrustEvaluateWithError is unavailable on this OS" (#921). Unity 2022.3's own minimums (macOS 10.14, iOS 12) already meet this.

#### Background Networking (experimental, opt-in)
`options.UseBackgroundNetworking()` holds a `UIApplication` background task while each request runs
and queues replayable requests that iOS expires (see
[Replaying queued requests](#replaying-queued-requests)). It is **experimental and off by default**: the native
bridge is built in only when the iOS Player Settings define `TURBOHTTP_BACKGROUND_NETWORKING` (see
[Background networking opt-in](#background-networking-opt-in)). Without the define nothing native is
linked and requests keep foreground semantics. A request is expired only by iOS's expiration handler
(the app is in the background and out of time), never by a timer while the app is in the foreground.
Device validation is pending (#266).

tvOS is not a supported target: the iOS native plugins (background bridge, SecTrust verifier) are
not shipped to tvOS, where no managed code calls them (#176).

#### App Transport Security (ATS)
ATS does not apply to raw sockets, so `Info.plist` ATS keys do not affect TurboHTTP. Cleartext
`http://` and `ws://` are refused by TurboHTTP's own default on iOS players; set
`AllowCleartext = true` to opt in (see [Cleartext traffic](#cleartext-traffic)).

#### IPv6 and NAT64
App Store submission requires IPv6 support. TurboHTTP uses standard C# sockets with IPv6 and resolves names with Happy Eyeballs (RFC 8305), so on a DNS64/NAT64 network a hostname resolves to the synthesized IPv6 addresses. On a NAT64/DNS64 network connect to hostnames, not IPv4 literals: DNS64 synthesizes nothing for `http://203.0.113.5/`. The transport has an RFC 7050 fallback for literals (it discovers the NAT64 prefix through `ipv4only.arpa` and retries on the synthesized address). Each connection pool remembers the prefixes, and the literals that had no IPv4 route, for 30 seconds and connects those literals to the synthesized addresses at once; a failed connect through that memory drops it and goes back to the direct address. On iOS and macOS IL2CPP players the connect error arrives as a raw errno value; the transport maps these values, but that the fallback triggers there is not confirmed on a device (#1287), so do not rely on it. The fallback never synthesizes an address for a link-local (169.254.0.0/16), multicast or broadcast literal. Under the well-known prefix 64:ff9b::/96 it also skips private and other non-global literals (RFC 6052 section 3.1). When the fallback skips a literal, the original connect error is reported.

**Link-local addresses.** To reach a link-local address, give the interface as the zone id, written `%25` in a URL: by its name, `http://[fe80::1%25eth0]:8080/`, or by its number, `http://[fe80::1%252]:8080/` (`ws://` and `wss://` alike). A name that matches no interface fails with `InvalidRequest`, and so does a zone id that is longer than 64 characters or has characters other than RFC 3986 unreserved ones; the address is never dialled without that zone. An empty zone id (`%25` with nothing after it) counts as no zone, and the address is dialled without one. On Windows use the number. The zone is not sent to the server. A player has not yet confirmed this on a real link-local address (#825, #1621).

**Not verified in v1.0:** none of this has run on a real IPv6-only (DNS64/NAT64) network. The v1.0 device runs covered Wi-Fi, cellular, Airplane Mode and the switches between them, but not NAT64. The device row is #1283 (v1.1). Before an App Store submission, test your app on Apple's recommended IPv6-only network (macOS Internet Sharing, "Create NAT64 Network").

### Android (IL2CPP)

#### Target architecture: ARM64 only
v1.0 supports Android on ARM64 (`arm64-v8a`) only. ARMv7 (`armeabi-v7a`, 32-bit) is not supported in
this release (#1257). The test suite has run as a 32-bit process on one ARM64 phone (2026-12-22 and
2026-12-26, Unity 2022.3, IL2CPP). The first run found one failure specific to 32-bit, a dropped cookie with a very
large `Max-Age`; it is fixed and passes there (#1718). No 32-bit-only device has been tested. In **Player Settings >
Other Settings > Target Architectures**, select **ARM64** and clear **ARMv7** (a new Unity project may have ARMv7
selected).

#### Background Networking (experimental, opt-in)
With the Android Player Settings define `TURBOHTTP_BACKGROUND_NETWORKING`, the build includes
`Plugins/Android/TurboHttpBackground.androidlib`, a Gradle library that declares its own
`androidx.work:work-runtime` dependency (no Gradle template edits; WorkManager's manifest entries are
merged only then). `options.UseBackgroundNetworking()` then gives each request a background scope.
**Supported editors (Android).** Unity 2022.3 (AGP 7.1.2 up to 2022.3.37f1, AGP 7.4.2 from 2022.3.38f1) and
Unity 6000.x (AGP 8.x and 9.x). The `TurboHttpBackground.androidlib` module declares its `namespace` and uses a
`lint {}` block, which every AGP these editors ship (7.1.2 and later) provides; the manifest `package` keeps the
same value. Android player builds with `TURBOHTTP_BACKGROUND_NETWORKING` on these editors are pending device
validation (#266, #865).
When the app has been paused for `AndroidBackgroundWorkConfig.BackgroundBudgetMilliseconds`
(default 5000; Android has no `backgroundTimeRemaining`, so the budget is yours to choose) the
scopes expire: in-flight requests are cancelled, a request that is safe to replay (an idempotent method, or one marked with `request.WithNonIdempotentBackgroundReplay()`, with a replayable body)
is queued (see [Replaying queued requests](#replaying-queued-requests)) and handed to WorkManager,
and a non-replayable one fails with a `UHttpException` of type
`Cancelled` (the cancellation is its inner exception), not an `OperationCanceledException`.
The budget starts at `OnApplicationPause` and is timed off the player loop. Without the define the
library is left out of the build and requests keep foreground semantics. Device validation is
pending (#266).

The replay queue lives in the app process only, so the WorkManager job is a placeholder that ends
on its first run instead of retrying, and every deferred job carries the `turbohttp-deferred` tag.
When the bridge is created (`UseBackgroundNetworking()`), the plugin's first initialization in the
process cancels all tagged jobs an earlier process left behind, before anything new is enqueued, so
a killed app does not leave jobs rescheduled across restarts and reboots (#940). Jobs enqueued by
an older TurboHTTP version have no tag; they run the new worker once and end. A request's job is
cancelled when the app reports its replay finished (`CompleteReplay`) or when the interceptor is
disposed, not when the request is dequeued. The WorkManager behaviour needs device validation (#266).

#### Background networking opt-in
1. Add `TURBOHTTP_BACKGROUND_NETWORKING` to **Player Settings > Other Settings > Scripting Define
   Symbols** for each target (iOS, Android). The define may also come from
   `BuildPlayerOptions.extraScriptingDefines`: the plugin gate reads the defines the build uses, not only
   Player Settings. A build whose bridges and plugins disagree fails with a message naming the define and the
   plugin. On Android, a player without the Java
   plugin logs one warning when the bridge is created.
2. Call `options.UseBackgroundNetworking()` on the client options.

#### Replaying queued requests
Only requests that are safe to send again are queued: an idempotent method (GET, HEAD, PUT, DELETE, OPTIONS) whose body can be read twice. The expired original may already have reached the server, so a POST or PATCH is queued only when you mark it with `request.WithNonIdempotentBackgroundReplay()` and the server side is safe for a repeat (for example an idempotency key). A request dequeued for replay reports `request.BackgroundReplayMayHaveReachedServer()`, which is always `true` today. A request with a stream body is never queued and is counted in `BackgroundNetworkingInterceptor.Dropped`; `BackgroundNetworkingPolicy.RequireReplayableBodyForQueue` is obsolete: it has no effect, so remove the assignment.

TurboHTTP does not replay the queue by itself. When a request expires and is queued it fails with
`BackgroundRequestQueuedException`, and the interceptor raises `RequestQueued` (on a thread-pool
thread, so do not touch Unity objects in the handler). Drain the queue when the app is back in the
foreground:

- `TryDequeueReplayable` hands over the oldest queued copy; you own it and dispose it on every path.
- Send it, then call `CompleteReplay` once the replay has a final outcome (a response or a failure
  you will not retry). That counts it in `Replayed` and cancels its Android WorkManager job; dequeuing
  alone does not. A replay that fails with `BackgroundRequestQueuedException` again was queued as a
  new entry: dispose the copy and do not complete it.
- `Dispose` the interceptor to release the copies still queued (and their WorkManager jobs). A client
  disposes it only with `UHttpClientOptions.DisposeInterceptors = true`; otherwise the code that called
  `UseBackgroundNetworking()` disposes it after the last client that uses it.

The replay dedupe key in `RequestQueued` and in the exception (`ReplayDedupeKey`) is `sha256:` followed by
the hex SHA-256 of the method and the URL unless the request sets one with `WithBackgroundReplayKey`
(`RequestMetadataKeys.BackgroundReplayDedupeKey`). The default never contains the URL, so query tokens,
user information and the host do not reach WorkManager or your logs, and two requests with the same method
and URL still get the same key. A key you set yourself is used as given: it is persisted by deferred
background work (on Android as WorkManager input data and as the unique work name) and exposed on
`BackgroundRequestQueuedException.ReplayDedupeKey` and `BackgroundRequestQueuedEventArgs.ReplayDedupeKey`,
so it must not contain secrets, tokens, user data or URLs.

```csharp
using TurboHTTP.Unity.Mobile;

var options = new UHttpClientOptions();
var background = options.UseBackgroundNetworking();
using var client = new UHttpClient(options);
var replayDue = 0;
background.RequestQueued += (sender, e) => Interlocked.Exchange(ref replayDue, 1);

// Later, back in the foreground:
if (Interlocked.Exchange(ref replayDue, 0) == 1)
{
    while (background.TryDequeueReplayable(out var replay))
    {
        using (replay)
        {
            try
            {
                using var response = await client.SendBufferedAsync(replay);
                Debug.Log((int)response.StatusCode);
            }
            catch (BackgroundRequestQueuedException)
            {
                break; // expired again: a new copy is queued and keeps its deferred work
            }
            catch (UHttpException ex)
            {
                Debug.LogWarning(ex.Message); // a final failure
            }

            background.CompleteReplay(replay);
        }
    }
}

// After the last client that uses it:
background.Dispose();
```

The API is experimental: behavior and types may change before it is promoted.

#### Cleartext traffic on Android
Android 9+ (API 28+) forbids cleartext by default. TurboHTTP refuses it unless
`AllowCleartext = true` **and** the app's policy permits the host: add
`android:usesCleartextTraffic="true"` to `<application>` in `AndroidManifest.xml`, or a network
security config domain rule (see [Cleartext traffic](#cleartext-traffic)).

#### Permissions
Ensure the internet permission is in `AndroidManifest.xml`:
```xml
<uses-permission android:name="android.permission.INTERNET" />
```

## Cookie Public Suffix List

`CookieInterceptor` decides which `Domain` attributes are public suffixes (`co.uk`, `s3.amazonaws.com`) with the Public Suffix List (ICANN and private sections) that the `TurboHTTP.PublicSuffix` assembly bundles. It registers itself at startup and adds about 45 KB (compressed) to a build; the list is decoded when the first cookie is stored, so an app that never stores a cookie pays nothing. The list is MPL-2.0 (see `Third-Party Notices.md`).

To leave the list and its data out of the build, add the scripting define `TURBOHTTP_NO_PUBLIC_SUFFIX_LIST` to Player Settings > Other Settings > Scripting Define Symbols. The cookie jar then falls back to a small built-in list of common suffixes, which is less complete than the full list. A predicate passed to `new CookieJar(isPublicSuffix: ...)` replaces both lists. The list is refreshed by the maintainers with `Tools~/publicsuffix/refresh_psl.py` (a development tool, not part of a build); see [Interceptors](Modules/Interceptors.md#redirect-adjacent-interceptors).

## IL2CPP & Code Stripping

TurboHTTP is AOT-safe, but aggressive code stripping (`Managed Stripping Level: High`) can sometimes remove necessary code.

### Link.xml
UnityLinker does not read `link.xml` files inside packages, so TurboHTTP ships an
`IUnityLinkerProcessor` (`TurboHttpLinkerProcessor`) that passes the package's own preserve rules
to every player build. The rules cover only types that are looked up by name (by the runtime or a
crypto provider); types that TurboHTTP references directly have none. If your own code looks up a
TurboHTTP type by name (for example with `Type.GetType`), add a rule for it. A rule for a TurboHTTP
assembly that is not in the build is skipped; in practice that concerns the define-gated assemblies.

On the **Mono** backend, `SslStream`'s first handshake initializes the runtime's configuration system,
which creates its host and the `system.net` configuration sections by reflection. Managed Stripping
Level Medium or High would strip their constructors and fail every `SslStream` (and `TlsBackend.Auto`)
request with an authentication error that looks like a certificate problem. The package's rules keep
them, so Mono players work at Low, Medium and High. If a Mono player still logs `Default constructor
not found for type System.Configuration.ExeConfigurationHost`, the package's linker processor did not
run for that build: copy the `#450` rules of the package's `Runtime/Transport/link.xml` into your
project's `link.xml`.

If you still encounter missing methods or types, add a `link.xml` to your project's `Assets` folder.
On Unity, `SslStream` and the other `System.Net.Security` types live in the `System` assembly:

```xml
<linker>
    <assembly fullname="TurboHTTP.Core" preserve="all"/>
    <assembly fullname="TurboHTTP.Transport" preserve="all"/>
    <assembly fullname="System">
        <type fullname="System.Net.Security.SslStream" preserve="all"/>
    </assembly>
    <!-- Preserve your own DTO namespaces -->
    <assembly fullname="MyGame.Network.DTOs" preserve="all"/>
</linker>
```

### Diagnostics
If issues persist:
1.  Enable **Development Build** and **Script Debugging**.
2.  Check Player Logs for `ExecutionEngineException` or `MissingMethodException`.
3.  Add `com.turbohttp.complete` to `testables` in the project's `Packages/manifest.json` (Unity runs a package's tests only then), then run the package's PlayMode tests (`TurboHTTP.Tests.Runtime`, `PlatformTests`) in a development player: they include the IL2CPP/AOT smoke checks (the `IL2CPPCompatibility` helper is internal since 1.0).

## Managed allocations per body read

Reading a streaming response body allocates little managed memory per read in optimized code. The
package's allocation tests measure it per read, with a budget for each runtime:

| Build | Counter | HTTP/1.1 read | HTTP/1.1 chunked read | HTTP/2 read | gzip read (4 KiB) |
| --- | --- | --- | --- | --- | --- |
| Editor (Mono, optimized code) | GC Allocated In Frame | 40 B | 32 B | 1 B | ~4.2 KB |
| Development player, Mono (Linux x86_64) | GC Allocated In Frame | 694 B | 1349 B | 394 B | ~4.3 KB |
| Development player, IL2CPP (Android arm64) | GC Allocated In Frame | 705 B | 1371 B | 411 B | ~4.1 KB |

- A development build compiles your scripts and the package without optimization. Every `async` method
  then allocates its state machine, even when it completes without waiting (72 B per call on Mono, about
  98 B on arm64 IL2CPP). That is most of the difference between the editor and the development
  players. A release build compiles with optimization and does not have it.
- The remaining per-read allocations are tracked for a release after 1.0: Mono in #434, IL2CPP in #416.
- On Unity 2021.3 IL2CPP, `GC.GetAllocatedBytesForCurrentThread` counts in 4 KiB steps and includes
  allocations made on other threads. Do not use it to measure small allocations; use the profiler's
  "GC Allocated In Frame" counter over a frame that runs only the code you measure, and repeat the
  measurement.
