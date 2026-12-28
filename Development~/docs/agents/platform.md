# Platform guide

Load for TLS, sockets, IL2CPP/AOT, iOS/Android behavior, timeouts or device validation.

## TLS

- `SslStream` is the primary provider. Strict validation: only `SslPolicyErrors.None` is accepted.
  On .NET (the experimental CoreCLR backend of Unity 6.7) it offers TLS 1.2 and 1.3 by name
  (`SslStreamTlsProvider.HandshakeProtocols`, #1996); on Mono and IL2CPP `SslProtocols.None` leaves the choice to
  UnityTls. TLS < 1.2 is rejected after the handshake everywhere. On CoreCLR under Linux the named versions
  replace the `MinProtocol`/`MaxProtocol` range of `openssl.cnf` (.NET sources). Run on .NET 8 on Linux only, not
  on Windows, macOS or Unity 6.7. ALPN
  options (`SslClientAuthenticationOptions`, `SslApplicationProtocol`) are built and passed by
  direct calls, no reflection (#303); if building them fails (missing AOT code or stripped
  metadata), an offer containing `http/1.1` falls back to the 4-argument overload with
  dispose-on-cancel. Unity's SslStream ignores the options and cannot report a negotiated protocol
  (mono#12880, #418): the type initializer detects this, `IsAlpnSupported()` is false, so Auto
  and `TlsBackend.SslStream` connections are HTTP/1.1 only and HTTP/2 needs BouncyCastle.
- BouncyCastle (`TurboHTTP.Transport.BouncyCastle`) exists for IL2CPP platforms where `SslStream`
  ALPN is missing. It is explicit opt-in only (`TlsBackend.BouncyCastle`). Its server certificates
  are checked by `ServerCertificateVerifier` (#33): RFC 6125 host matching, then the platform verifier
  (revocation off): Windows crypt32, macOS and iOS SecTrust, the Android trust manager. Linux has no
  verifier, so every certificate is rejected (`certificate_unknown`). The macOS, iOS and Android
  verifiers are not device-validated yet (#33, #239, #447). The verifier runs on its own thread, never on a
  pool thread (`PlatformVerifierThread`, #923). Windows evaluates a chain with cached data first; only when no
  trusted root is found, a second pass lets it download a missing root of its root program (#938). At most 3 run
  at once (another waits up to 3 s, then the chain stays rejected), below the limit of 4 abandoned calls. Not
  checked on Windows, nor whether a hung download delays the other crypt32 calls.
- TLS fallback rule (#34, #110): Auto mode picks the TLS provider before the handshake and never
  picks one without full certificate chain validation; a failed handshake (certificate,
  authentication, network or platform capability) propagates to the caller with no runtime
  catch-and-retry on another provider.
- Selection matrix: Auto → SslStream (no SslStream: `PlatformNotSupportedException`); SslStream →
  SslStream; BouncyCastle → BouncyCastle. SslStream without ALPN APIs: offers containing `http/1.1`
  do a plain handshake (HTTP/1.1), an `h2`-only offer throws `PlatformNotSupportedException`.
- SNI and Host use `Uri.IdnHost`; IP literals get no SNI (#46).
- The zone id of an IPv6 literal may be an interface name. Mono reads a name as scope 0, so
  `WireHost.ConnectHost` turns it into the index first (`if_nametoindex` from `libc`, then `libc.so.6`; numbers
  only on Windows). The zone never goes on the wire. That `libc` loads in IL2CPP players is not confirmed
  (#825, #1621).

### What Unity's SslStream trusts on Linux (#1970)

**The oracle:** on Mono and IL2CPP a Linux verifier may use only the trust anchors in the system bundle file
`/etc/ssl/certs/ca-certificates.crt`; environment variables that an unprivileged user can set do not extend them.

Recorded 2026-12-27 in Linux test players (x64) with `TlsBackend.SslStream`, in containers with the
`ca-certificates` package, against a local TLS server whose chain ends in a private CA:

| Private CA, or change | 2022.3.62f3 Mono and IL2CPP (Ubuntu 20.04, 22.04, 24.04) | 6000.7.0f1 Mono and IL2CPP (22.04, 24.04) | 6000.7.0f1 CoreCLR, experimental (22.04, 24.04) |
| --- | --- | --- | --- |
| CA nowhere | rejected | rejected | rejected |
| CA added to the bundle file | accepted | accepted | accepted |
| CA only in the hashed directory `/etc/ssl/certs` | rejected | rejected | **accepted** |
| CA only through `SSL_CERT_FILE` | rejected | rejected | **accepted** |
| CA only through `SSL_CERT_DIR` | rejected | rejected | **accepted** |
| Bundle file missing | public and private chains fail (`TlsError: Chain instance is empty.`) | the same | public chain accepted, from the directory |

- CoreCLR uses the certificate handling of .NET, so the oracle above does not hold there: both variables extend what
  it trusts. With `SSL_CERT_DIR` set, a public chain was rejected on 22.04 (3 of 3 runs) and accepted on 24.04; the
  cause was not looked at.
- `UnityPlayer.so` of both versions also contains the path `/etc/ssl/certs/ca-bundle.crt`, and no `/etc/pki` path.
  Whether it is read when the first file is missing was not tested, nor were other distributions or the Steam Linux
  Runtime.

## IL2CPP / AOT

- Banned in TurboHTTP sources (build fails): `Reflection.Emit`, `Expression.Compile`,
  `MakeGenericMethod`, `MakeGenericType`, `Activator.CreateInstance(Type)`, sync-over-async,
  `DateTime.Now`, global `ServicePointManager` TLS settings. Existing uses are listed in
  `Tools~/ci/analyzer-baseline.txt` and tracked by issues (e.g. #95 `GetJsonCoroutine`).
- Reflection targets must survive Managed Stripping Level High. `link.xml` inside a UPM package is not
  read by UnityLinker unless an `IUnityLinkerProcessor` returns it (#8); `[Preserve]` on the target
  is the reliable option.
- `[ModuleInitializer]` is not a supported Unity feature. Default registration happens in
  `TurboHttpBootstrap` (`RuntimeInitializeOnLoadMethod(SubsystemRegistration)`, `[AlwaysLinkAssembly]`,
  `[Preserve]`); see architecture.md "Transport". IL2CPP player and device confirmation: #100, #99.
- Library code never relies on the caller's `SynchronizationContext`: `await Task.Yield()` resumes on
  Unity's main thread when called from it, so a blocked or paused main thread stalls the work (#245).
  Detach background work with `Task.Run`, and use `ConfigureAwait(false)` everywhere else.
- Fields shared across threads: `Interlocked`/`Volatile` (ARM64 reorders; 32-bit IL2CPP tears 64-bit
  reads). Use `int` flags, not `bool`, with `Interlocked`.
- Async state machines box when they complete asynchronously; keep hot `ReadAsync` paths completing
  synchronously when data is buffered.
- Doubles shared across threads are stored as `long` bits (`BitConverter.DoubleToInt64Bits`);
  reference fields use `Volatile.Read/Write`; claim ownership with `Interlocked.Exchange`.
- `ct.Register(static callback, state, useSynchronizationContext: false)`: no per-call closures or
  `object[]` state. No `goto` across variable declarations in loops (IL2CPP exception tables).
- `Math.Abs(int.MinValue)` throws even in `unchecked`; use `& int.MaxValue` for hash buckets.
- Optional providers are selected with compile-time defines (`versionDefines`), not runtime type
  probes. New generic `ValueTask<T>`/channel instantiations need a device check (link.xml is not
  reliable, #8).

## Unity main thread

- Unity APIs (`Texture2D`, `AudioClip`, `Application.persistentDataPath`, JNI) run on the main thread
  through `MainThreadDispatcher`; validate cheap arguments before dispatching.
- Never block the main thread: no `Task.Wait` in `OnDestroy`/shutdown (use `Abort()`/`Dispose()`),
  no sync-over-async in MonoBehaviours.
- Objects created on the main thread for a cancelled request are destroyed, not leaked (#94).

## Mobile

- iOS: ATS does not apply to raw sockets; cleartext policy is our responsibility (#85). Apple review
  requires IPv6-only (NAT64) networks to work. Suspension kills sockets; pooled connections may be
  half-dead on resume.
- Android: `NetworkSecurityConfig` cleartext rules are not enforced by raw sockets; network changes
  (Wi-Fi ↔ LTE) leave half-open connections. No SO_KEEPALIVE today (#47); HTTP/2 PING liveness is
  missing (#22).
- Background networking bridges (`Runtime/Unity/Mobile`, `Plugins/`) are unvalidated and must ship
  as experimental (#106). The Android bridge keeps no guard per request and makes no JNI hand-off per request
  once the plugin is initialized (#983); not checked on a device.

## Timeouts (best effort on .NET Standard 2.1)

- `Dns.GetHostAddressesAsync` has no cancellation: a hung DNS lookup consumes the whole request
  timeout. Known limitation.
- `Socket.ConnectAsync` has no cancellation token: cancellation disposes the socket
  (`ct.Register(socket.Dispose)`), which can surface `ObjectDisposedException`; map it to the timeout
  or cancellation error.
- The `SslClientAuthenticationOptions` handshake overload is fully cancellable.

## Device validation

Editor PlayMode results never prove device behavior. The matrix (iOS/Android IL2CPP, stripping
levels, ALPN on both providers, network switches, suspension) is tracked in #99, NAT64 in #1283 and the oldest supported iOS in #1302 (both not verified
for v1.0); HTTP/2 through
CONNECT on BouncyCastle in #103. Mark affected issues `needs-device-validation` and record device,
OS, Unity version, backend and stripping level in a journal run record when you run it.
