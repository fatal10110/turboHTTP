# Phase 26: Native TLS Backend (AWS-LC), Replacing BouncyCastle

**Milestone:** v1.2: Features & performance for the backend (#429); the removal of BouncyCastle is a breaking change and belongs to v2.0
**Status:** proposed, revision 2 (after three independent reviews, section 12). The only approval asked for now is decision D0: run the 26.0 spike.
**Dependencies:** Phase 3C (BouncyCastle TLS fallback), #933 (provider registry), #428 (BouncyCastle benchmark, not run yet)
**Estimated Complexity:** Very High (native build pipeline for five operating systems, a new shipped crypto dependency, a second certificate-verification call path)
**Compatibility:** Additive until step 26.9. Step 26.9 removes `TlsBackend.BouncyCastle` and `TURBOHTTP_BOUNCYCASTLE`.

This is the first version of the design document #429 asks for. It does **not** yet meet #429
acceptance criterion 1: there are no #428 numbers and no binary sizes (step 26.0 produces them).
External facts carry a source in section 11 (fetched 2026-12-24); sentences without one are listed
in section 10 as unverified.

## 1. Why

Facts from this repository at `4b57c3e`:

- Unity's `SslStream` does not negotiate ALPN (#418), so `TlsBackend.Auto` and
  `TlsBackend.SslStream` are HTTP/1.1 only. HTTP/2 needs `TlsBackend.BouncyCastle`
  (`Runtime/Core/TlsBackend.cs`, `Development~/docs/agents/platform.md`).
- BouncyCastle is 681 vendored C# files, 5.1 MB of source in `Runtime/Transport/BouncyCastle/Lib/`,
  plus 2,248 lines of glue. It is maintained through a scripted strip in a separate fork
  (`fatal10110/bc-csharp`, `Runtime/Transport/BouncyCastle/README.md`).
- The strip removed features: no ML-KEM hybrid groups (decision C), no session resumption (F), no
  OCSP stapling (D), no Ed25519 certificates (E).
- BouncyCastle cannot be used on Linux: there is no platform certificate verifier there, so
  selecting it fails before connecting (#934).
- Its crypto runs in managed code. #428 states that AES runs on the software `AesLightEngine` on
  Unity players. **Nobody has measured the cost**: #428 is open and has no results.
- 112 tracked files under `Tests/` and `Tools~/` reference BouncyCastle (106 of them code or
  scripts); CI has a `tls-interop` job with BouncyCastle rows.

## 2. Prior art: what Best HTTP 3.x does

Verified in the vendor's documentation:

- Best HTTP **3.2.0 (2026-10-29)** added `TLSHandlers.Native`, "a bundled AWS-LC TLS 1.3 handler".
  The bundled library is **AWS-LC 5.11.0** (`besthttp_awslc`), linked statically on iOS and tvOS.
- It did **not** replace BouncyCastle. BouncyCastle stays the default handler ("Default when Bouncy
  Castle is compiled in") and the same release updated the bundled copy. `Native` is selected per
  host. The documentation gives no reason for keeping it.
- It does document a build without BouncyCastle: defining `BESTHTTP_DISABLE_ALTERNATE_SSL`
  "compiles out Bouncy Castle"; HTTP/2 stays in the build and needs `TLSHandlers.Native`, because
  the default handler is then `SslStream`, which does not advertise ALPN.
- The native handler is TLS 1.3 only, offers `h2` and `http/1.1` through ALPN, checks the server
  certificate against the operating system trust store and verifies the host name. It has no
  client certificates and no 0-RTT. If the library cannot be loaded, the connection fails.
- Binaries: Windows x64 and arm64, Linux x64 and arm64, macOS, iOS, tvOS, Android arm64.

**liboqs is not what Best HTTP uses, and it cannot replace BouncyCastle on its own.** liboqs is
"an open source C library for quantum-safe cryptographic algorithms": key encapsulation and
signatures, no TLS protocol. Its TLS integration is a separate OpenSSL 3 provider (`oqs-provider`),
so it needs a full OpenSSL underneath. Its README states: "WE DO NOT CURRENTLY RECOMMEND RELYING ON
THIS LIBRARY IN A PRODUCTION ENVIRONMENT OR TO PROTECT ANY SENSITIVE DATA." The post-quantum part
that liboqs would add is already inside AWS-LC: its `ssl.h` defines `SSL_GROUP_X25519_MLKEM768`
(0x11EC), and Best HTTP's notices list `mlkem-native` as compiled into its AWS-LC build.

## 3. Library choice

| Candidate | Licence | Verified facts that decide | Verdict |
| --- | --- | --- | --- |
| **AWS-LC** | Apache-2.0 OR ISC, with BoringSSL and OpenSSL parts | TLS 1.0–1.3 in libssl. CI-tested on Android aarch64, iOS aarch64, Linux, macOS, Windows x86-64; "other platforms" include Android arm32 and Windows aarch64. Assembly for x86 and Arm. ML-KEM and hybrid groups. Pausable verification (`SSL_CTX_set_custom_verify`, `ssl_verify_retry`), `SSL_set_alpn_protos`, `BIO_new_bio_pair`, symbol prefixing ("experimental"), `OPENSSL_SMALL`. Best HTTP ships 5.11.0 in a Unity asset for Windows, Linux, macOS, iOS, tvOS and Android arm64. | **recommended**, to be confirmed by 26.0 |
| BoringSSL | Apache-2.0 (older code ISC) | README: "not intended for general use ... We don't recommend that third parties depend upon it ... no guarantees of API or ABI stability." | rejected: upstream says not to |
| OpenSSL 3.5+ | Apache-2.0 | 3.5 added ML-KEM, ML-DSA, SLH-DSA and prefers hybrid KEM groups. Mobile build and size not evaluated. | fallback candidate |
| Mbed TLS | Apache-2.0 OR GPL-2.0-or-later | Three libraries on PSA crypto. #429 names it as the smaller option. Size, TLS 1.3 feature set and post-quantum support were not evaluated. | second spike candidate if AWS-LC misses the size budget |
| rustls-ffi | not checked | Default crypto provider is `aws-lc-rs`, with post-quantum key exchange, so it runs on the same crypto as the recommendation. Needs the Rust toolchain and `cargo-c` for every target. | not chosen: a second toolchain over the same crypto |
| wolfSSL | GPLv3 or commercial | A customer who ships a player containing it must license the combined work under GPLv3 or buy the commercial licence. | rejected as a default dependency of an MIT package |
| liboqs (+ oqs-provider + OpenSSL) | MIT (liboqs) | Section 2: not a TLS library, not recommended for production by its authors. | rejected |
| BouncyCastle protocol engine + native `TlsCrypto` | — | Would address only the #428 performance question and keeps the 681 files. Not evaluated. | not evaluated |

### 3.1 Platform TLS per operating system (#429 option 2)

Network.framework, Android `SSLEngine` over JNI and SChannel would each be a separate
implementation with its own I/O model, and the API claims in #429 were not re-verified here. It is
not recommended as the first step for that reason. It has one property the bundled option lacks:
the platform's own stack verifies the certificate, so non-negotiable 3 holds by construction
instead of by a bridge we write (section 4.3). If the 26.0 spike or the 4.3 design fails, this
option is the next one to evaluate, not OpenSSL.

AWS-LC's `main` is at 5.19.0 (API version 38). The pinned version is chosen in step 26.1, and every
AWS-LC behaviour quoted below is re-checked against that tag.

## 4. Design

### 4.1 Shape

```
RawSocketTransport ── ITlsProvider ──┬─ SslStreamTlsProvider      (Transport, built in)
                                     ├─ BouncyCastleTlsProvider   (opt-in, until 26.9)
                                     └─ NativeTlsProvider         (new, opt-in assembly)
                                              │ P/Invoke, about 20 functions
                                        turbohttp_tls  (C shim, our ABI)
                                              │ static link, prefixed symbols
                                           AWS-LC libssl + libcrypto
```

- **Managed side:** new assembly `TurboHTTP.Transport.NativeTls` in `Runtime/Transport/NativeTls/`.
  It references Core and Transport and excludes WebGL. It is **not** engine-free: like the
  BouncyCastle glue it needs `UnityEngine` for `[RuntimeInitializeOnLoadMethod]`, `[Preserve]`,
  `[assembly: AlwaysLinkAssembly]` and the Editor `InitializeOnLoadMethod`
  (`[ModuleInitializer]` is not supported, `platform.md`). It registers with
  `TlsProviderSelector.Register`, no by-name lookup (#186).
- **Public API:** `TlsBackend.Native = 3` in Core; a public `EnsureRegistered` entry point (as
  BouncyCastle has, for `TURBOHTTP_NO_BOOTSTRAP` projects); one new field on the public
  `TlsPlatformCapabilitySummary`. All with XML docs.
- **Existing code that must change with it:** the registry array sized `BouncyCastle + 1` and
  `SlotOf` (`TlsProviderSelector.cs`); `GetProvider`, whose `default:` case sends any unknown enum
  value to `Auto` and must throw instead; `RawSocketTransport.ProbeCapabilities`, which knows only
  SslStream and BouncyCastle, so a Native-only project would report no HTTP/2; `InternalsVisibleTo`
  in Transport and its pin test; the `check_repo.py` tables (`ASMDEF_EXPECTED`, `ALLOWED_REFS`,
  `VERSION_DEFINES`); the unit-test harness references.
- **Native side:** one library, `turbohttp_tls`, that links AWS-LC statically and exposes only
  `th_tls_*`. It is **our** ABI: AWS-LC's C++ libssl, its version-dependent API and its
  OpenSSL-named symbols never reach C# or the application's link line.

### 4.2 Why a shim instead of P/Invoking AWS-LC directly

1. **Symbol collisions.** On iOS the library is linked statically into the application. A game
   that also links another OpenSSL or BoringSSL copy would get duplicate `SSL_*` symbols. Hidden
   visibility does not prevent this in a static archive (two archives with the same hidden symbol
   fail with "multiple definition" under GNU ld; ld64 not tested). The build therefore **requires**
   AWS-LC's symbol prefixing, which upstream calls experimental, leaves the symbol list to the
   caller and cannot be combined with symbol versioning. The list is regenerated on every version
   bump.
2. **No callbacks into managed code.** The shim uses a memory BIO pair and never calls back. The
   managed stream pumps ciphertext between the socket and the shim, the structure
   `BouncyCastleTlsStream` already has. IL2CPP needs `[MonoPInvokeCallback]` only for
   native-to-managed calls; this design has none.
3. **A small audit surface.** The shim fixes the whole policy in C (versions, suites, groups,
   signature algorithms, verify mode, limits), so the managed side cannot weaken it.

Shim API (final names in 26.1): `th_tls_abi_version`, `th_tls_library_version`,
`th_tls_new(sni_or_null, alpn_wire, alpn_len)`, `th_tls_free`, `th_tls_handshake` (done,
want-read, want-write, want-verify, error), `th_tls_feed` (ciphertext in, returns bytes taken),
`th_tls_feed_eof`, `th_tls_take` (ciphertext out), `th_tls_read`, `th_tls_write`,
`th_tls_has_pending`, `th_tls_peer_chain` (DER certificates), `th_tls_leaf_identity` (SAN entries,
EKU, validity as length-prefixed bytes), `th_tls_set_verify_result`, `th_tls_shutdown`,
`th_tls_info` (version, IANA suite id, group id, ALPN), `th_tls_error` (reason code and alert
stored in the session by the failing call).

AWS-LC's error queue is per thread and async continuations change threads, so an error is captured
inside the failing call, never fetched later. The shim exports no function that adds a trust
anchor (#924).

### 4.3 Certificate verification (non-negotiable 3)

No path may accept a certificate the platform would reject. This is the part of the design with
the least margin, so it is specified in full.

**Mechanics in the shim**

- `SSL_CTX_set_custom_verify(ctx, SSL_VERIFY_PEER, cb)`. With `SSL_VERIFY_NONE` AWS-LC turns an
  invalid verdict into success, so the mode is fixed in C and tested.
- AWS-LC has no "set result" call: on resume it invokes the callback again. The shim keeps a
  per-session verdict with three states. It starts as *pending* (the callback returns
  `ssl_verify_retry`), is set once by `th_tls_set_verify_result`, is bound to a SHA-256 of the
  exported chain, and is consumed by the next callback. A call outside the paused state fails.
  There is no default of "ok" anywhere.
- AWS-LC's own X.509 verifier does not run when a custom callback is set. Nothing in this design
  relies on it, and `X509_check_host` is never used (it falls back to the subject CN).
- `SSL_CTX_set_max_cert_list` is set to 32 KiB, the cap BouncyCastle has today (AWS-LC's default is
  100 KB). `th_tls_peer_chain` has a stated size contract.

**Checks, in the order `TurboTlsAuthentication` runs them today**

1. An empty chain is rejected.
2. The chain is no longer than `ServerCertificateVerifier.MaxChainLength`.
3. Leaf: host identity from subjectAltName only (`TlsCertificateNameMatcher`), EKU serverAuth,
   validity. The leaf is parsed **in the shim by AWS-LC** and exported as length-prefixed bytes,
   never C strings (embedded NUL). A malformed or duplicate extension rejects; it never reads as
   "no names". No new hand-written DER parser.
4. Path validation through `ServerCertificateVerifier.Verify` (Windows crypt32, macOS and iOS
   SecTrust, the Android trust manager). Any bridge failure, timeout or exception rejects.
5. The signature-algorithm check on the platform-built path (`CheckPathSignatureAlgorithms`, today
   BouncyCastle's `CheckPeerSigAlgs`). It needs a native equivalent.

BouncyCastle also bounds RSA peer moduli to 2048–8192 bits and whitelists curves and SHA-256/384/512
(`BouncyCastle/README.md`, "Other bounds", E1, E7). AWS-LC accepts SHA-1 certificate signatures
(only MD4 and MD5 are refused) and its default handshake signature list ends with
`SSL_SIGN_RSA_PKCS1_SHA1`. Each of these is either reproduced in the shim or recorded as an owner
decision (D10); none is dropped silently.

**Android verifier.** `AndroidTrustManagerVerifier` lives in the BouncyCastle glue because it needs
JNI. It cannot move into Transport (engine-free) and optional modules may not reference each other.
A second copy would be refused: the process-wide verifier slot is first-wins and
`RequirePlatformVerifier` throws for a different delegate. Decision D9 picks its home before 26.3:
a new internal engine-referencing assembly both backends reference (a documented exception in
`architecture.md` and `ALLOWED_REFS`), or a hook registered from `TurboHTTP.Unity`. #937 is
reshaped either way.

**Linux.** There is no platform verifier API, so "what the platform would reject" has no oracle.
AWS-LC's verifier is not a safe substitute as shipped: its default trust locations are compiled in
as `/etc/ssl/cert.pem` and `/etc/ssl/certs`, the unprivileged environment variables `SSL_CERT_FILE`
and `SSL_CERT_DIR` override them, and the serverAuth purpose is applied only on the code path that
a custom callback replaces. Recommendation (D6): **Native is unavailable on Linux in the first
release**, as BouncyCastle is (#934). The Linux binary exists for CI and the harnesses, where test
anchors are served by `X509Chain` (`ServerCertificateVerifier.cs`), which means Linux CI exercises
the shim and the verdict plumbing but not a production trust path. A later Linux verifier would
need explicit store paths, no environment lookup, the `ssl_server` purpose, managed host matching,
a signature policy and a test seam that does not ship.

### 4.4 Protocol policy, all set explicitly in the shim

- Versions: `SSL_CTX_set_min_proto_version(TLS1_2_VERSION)` (AWS-LC's default floor is TLS 1.0);
  maximum TLS 1.3. Best HTTP's native handler is TLS 1.3 only (decision D4).
- TLS 1.2 suites: the six ECDHE + AEAD suites `TurboTlsClient` offers today. TLS 1.3: the three
  AEAD suites.
- Verify signature algorithms: `SSL_CTX_set_verify_algorithm_prefs` without SHA-1 and without
  ML-DSA (parity with BouncyCastle).
- Groups: X25519, P-256, P-384, P-521 (BouncyCastle offers secp521r1; in TLS 1.2 the list also
  limits ECDSA certificate curves). `X25519MLKEM768` (RFC 10024, IANA 4588, "Recommended: Y") is
  decision D8; with it first, AWS-LC also sends an X25519 share. Its client share is 1,216 bytes.
- No session cache, no tickets, no 0-RTT, no client certificates (the transport has none today:
  `SslStreamTlsProvider` passes `clientCertificates: null`). If resumption is added later, sessions
  are keyed by host and policy and re-verified on resume.
- Renegotiation: never (AWS-LC's default). A TLS 1.2 HelloRequest ends the connection with a fatal
  alert, where BouncyCastle answers with a warning and continues. This behaviour change is recorded
  in D10.
- SNI: `th_tls_new` receives `TlsHostName.ToSniHostName(host)` or NULL; AWS-LC checks only the
  length and would send an IP literal. The shim never derives the verification identity from it.
- ALPN: `SSL_set_alpn_protos` returns zero on success; a ClientHello capture test covers it.
- `TlsResult.CipherSuite` keeps the `0x1301` format (`SSL_CIPHER_get_protocol_id`).

### 4.5 Packaging

| Platform | Form | Notes |
| --- | --- | --- |
| Windows x64 (arm64: D7) | `.dll` | NASM needed at build time; Windows arm64 is in AWS-LC's "other platforms" tier |
| macOS x64 + arm64 | universal `.dylib` or `.bundle` | built per architecture, then merged |
| Linux x64 | `.so` | CI and harnesses only in the first release (4.3) |
| iOS arm64 device **and simulator** | static `.a`, `DllImport("__Internal")` | Unity links iOS plug-ins statically. Without a simulator slice every simulator build with the glue compiled fails at the Xcode link, so the slice is mandatory. An x86_64 simulator is not in AWS-LC's platform lists. |
| Android arm64-v8a (armeabi-v7a, x86_64: D7) | `.so` per ABI | Google Play requires apps targeting Android 15 (API 35)+ to support 16 KB pages on 64-bit devices; from 2027-02-01 updates that do not cannot be released. arm32 is in AWS-LC's "other platforms" tier; Android x86_64 is not listed at all. The C++ runtime linkage is decided in 26.1. |
| WebGL | none | the socket transport does not exist there |
| tvOS, visionOS, UWP, consoles | none in the first release | these stay on `SslStream` (HTTP/1.1) |

"Glue compiled" must not be confused with "binary present for this target". 26.2 delivers a table
per platform and ABI: compiled or not, registered or not, and the error an explicit
`TlsBackend.Native` gives.

**Where the binaries live (D3, decided after 26.0 has sizes).** Both options are workable; neither
is free:

- *In this package* (`Plugins/NativeTls/`, define `TURBOHTTP_NATIVETLS`, the Editor plugin gate
  because Unity 2021.3 ignores importer define constraints per `check_repo.py`): one package for
  the user and the existing `native` check works, since the C sources sit under `Plugins/`. Cost:
  every AWS-LC update adds a full set of binaries to this repository's history, which UPM Git URL
  installs clone.
- *A separate package and repository* (as the strip lives in `fatal10110/bc-csharp`): the main
  package stays pure C#. Cost: users install two packages (a UPM package cannot declare a Git
  dependency: not verified); the glue asmdef needs a `versionDefines` entry **and** a matching
  `defineConstraints` entry; `shadow_build.py` must fetch the pinned binary package the way it
  fetches UniTask, or the glue is not compiled, analysed or tested; `check_repo.py` `native` must
  learn that the `extern "C"` definitions are in another repository.

**Other rules**

- Binaries are built only by CI from a pinned AWS-LC tag and commit, with recorded toolchain
  versions and committed SHA-256 checksums. `Third-Party Notices.md` gains AWS-LC and what it
  bundles (Best HTTP's notices list mlkem-native, s2n-bignum and Jitter Entropy). A security
  release of AWS-LC triggers a rebuild and a patch release: a standing obligation the project does
  not have with SslStream.
- P/Invoke passes blittable arguments (a design choice: no marshalling stubs or copies; IL2CPP
  supports `MarshalAs` at compile time). Whether sessions are passed as `SafeHandle` or as `IntPtr`
  under the stream's lock is a 26.0 spike item, because SafeHandle marshalling under IL2CPP was not
  checked.
- Editor: a loaded native plug-in stays loaded across domain reloads, and upgrading the package may
  need an Editor restart (not verified for 2022.3). The ABI check below catches new glue on an old
  library.

### 4.6 Stream, ownership, concurrency

- `NativeTlsStream : Stream, ITlsBufferedInput`. The native session has one owner and is freed
  exactly once on success, failure, cancellation and dispose, including while paused in
  verification. Dispose and an in-flight shim call are serialised (lock or handle reference count;
  26.0). The inner stream follows the #933 ownership rule.
- A native session is not thread-safe. All shim calls for one session run under the stream's
  protocol lock; socket I/O happens outside it (the existing pattern: protocol lock, write gate,
  one reader). One immutable `SSL_CTX` is created at registration; there is no other global state.
- **Writes.** AWS-LC commits to the data of a failed `SSL_write`, and a retry must present the same
  bytes (and the same pointer unless `SSL_MODE_ACCEPT_MOVING_WRITE_BUFFER` is set). The design
  states the BIO sizes (at least one maximum record per direction), the mode flags and the
  partial-`th_tls_feed` contract. A write is not cancellable after its first shim call, and a
  failed inner write poisons the stream, as on BouncyCastle. The 64 KiB output-backlog bound
  (`DefaultMaxPendingOutputBytes`) is kept.
- **End of stream (#926).** AWS-LC reports an unexpected EOF only when the read BIO signals it,
  which a BIO pair does only after its write side is shut down. On inner EOF the stream calls
  `th_tls_feed_eof`, drains `th_tls_read` (a `close_notify` may still be undecrypted), then
  decides. `SSL_OP_IGNORE_UNEXPECTED_EOF` is never set. A read that ends without `close_notify`
  fails.
- `ITlsBufferedInput.HasBufferedInput` is `th_tls_has_pending` or any undecrypted ciphertext
  (#1173), and stays conservative.
- Post-handshake: KeyUpdate is handled by the library and its acknowledgement goes out with the
  next write. No KeyUpdate count limit was found in AWS-LC; the flood case is a test.
- Buffers come from `TransportBufferPool`. Handshake cancellation and the 30 s cap stay in managed
  code.

### 4.7 Selection

| Situation | Result |
| --- | --- |
| `TlsBackend.Native`, glue not compiled or package absent | `TlsHandshakeException`, `Configuration`, message names the remedy (as BouncyCastle today) |
| Glue compiled, library missing or wrong ABI (`th_tls_abi_version`) | not registered; same `Configuration` failure. Probed once at registration and never changed afterwards |
| Registered, platform has no verifier (Linux) | `Configuration`, before any socket (as #934) |
| An undefined `TlsBackend` value | throws; never treated as `Auto` |
| `Auto`, stage A | SslStream, unchanged |

`DllNotFoundException` and `EntryPointNotFoundException` are recognised by `IsPlatformTlsException`
only for SslStream diagnostics; the native provider classifies its own failures and never lets one
become a retryable `IOException`.

**`Auto` selecting Native (D5)** changes the verification oracle for existing users from UnityTls
to crypt32, SecTrust or the Android trust manager, and turns on HTTP/2. `TlsBackend.cs` documents
that the macOS, iOS and Android verifiers are not device-validated (#33, #239, #447). So it is
conditional on those rows **passing**, ships in a minor release, never a patch, and keeps the rule
that a failed handshake is never retried on another provider in either direction (#34, #110).
On Android the verifier is registered lazily and can throw, so "has a verifier" must be settled at
registration for `Auto` to use it.

## 5. Replacing BouncyCastle

Releases v1.0.0, v1.0.1, v1.1.0 and v1.1.1 (and the pre-release v1.0.0-pre.2) ship
`TlsBackend.BouncyCastle`, so removing it is a breaking change.

| Stage | Release | Change |
| --- | --- | --- |
| 1 | v1.2 | Native backend ships opt-in next to BouncyCastle. |
| 2 | a later minor release | After device validation passes: documentation recommends Native for HTTP/2; `Auto` may select it (D5); `TlsBackend.BouncyCastle` becomes `[Obsolete]` (new warnings, so not in a patch). |
| 3 | v2.0 | BouncyCastle removed. |

Removed in stage 3: `Runtime/Transport/BouncyCastle/` (glue and `Lib/`), `TURBOHTTP_BOUNCYCASTLE`,
its `link.xml` and `AlwaysLinkAssembly`, `IsBouncyCastleAvailable` (selector and the public summary
field), `LinuxUnsupportedDetail`, the BouncyCastle half of `ProbeCapabilities`, the XML docs of
`ITlsProvider`, `TlsResult` and `TlsFailureCategory` that name it, the Transport
`InternalsVisibleTo` and its pin test, the `check_repo.py` tables, the public API baseline, the
unit-harness references, the BouncyCastle fixtures and their rows in `Tools~/tls-interop` and
`Tools~/h2-interop`, the shadow-build variants, `run-tests.sh`, `run-device-tests.sh`,
`build-player.sh`, the CodeQL exclusion, `Third-Party Notices.md`, `README.md`, the vendored-code
rules in `CLAUDE.md` and `architecture.md`, and the customer documentation. The enum value 2 stays
reserved and throws, so a stored `(TlsBackend)2` never becomes `Auto`. `fatal10110/bc-csharp` can
then be archived.

**What is lost:** HTTP/2 on every platform without a native binary (section 4.5: Linux, tvOS,
visionOS, UWP, consoles, and any Android ABI or Windows architecture left out of D7). Those
platforms use SslStream and HTTP/1.1. This is the main cost of full replacement.

## 6. Work breakdown

Each step becomes one issue after approval (#429 acceptance criterion 2).

| Step | Content | Exit criterion |
| --- | --- | --- |
| 26.0 | Evidence. Run #428. Spike: AWS-LC + minimal shim for Linux x64, Android arm64, iOS arm64 (device and simulator); binary size with and without `OPENSSL_SMALL`; handshake time and throughput against the #428 rows; SafeHandle versus `IntPtr` under IL2CPP; a static link next to a second OpenSSL copy. | The owner sets size, handshake and throughput budgets on #429 **before** the spike; the result is pass or fail against them. D1 and D3 are decided from the numbers. |
| 26.1 | Shim C API and build: CMake, pinned AWS-LC, prefixed symbols, policy of 4.3–4.4 in C, 16 KB alignment, CI build matrix, checksums, notices. | Two CI builds of the same commit give identical checksums per platform, or the differing inputs are listed. `nm` per artifact type shows no unprefixed AWS-LC symbol and no export other than `th_tls_*`. |
| 26.2 | Packaging and tooling skeleton, before any provider code: asmdef, importer metas, defines per D3, plugin gate, `link.xml`, `check_repo.py` and `shadow_build.py` changes, `InternalsVisibleTo`, the per-platform table of 4.5, D9 (Android verifier home). | `check.sh --full` passes with an empty provider that fails every handshake. |
| 26.3 | Provider, stream and certificate verification **together** (no handshake succeeds before the verdict path exists): `TlsBackend.Native`, selector and capability edits of 4.1, `NativeTlsProvider`, `NativeTlsStream`, sections 4.3, 4.4, 4.6. Alert classification moves from the BouncyCastle glue to shared `Transport/Tls`. | Loopback handshake with ALPN `h2` on the unit-test runner, plus every verdict-plumbing test of section 7 passing. |
| 26.4 | Remaining tests of section 7, `tls-interop` and `h2-interop` rows, WebSocket, CONNECT tunnel `h2` (22c), allocation gate for the record path, shim fuzzing. | Every BouncyCastle fixture has a Native twin or a shared parametrized fixture. |
| 26.5 | Documentation; player builds with and without the backend, run on the host editor (PR CI has no Unity licence, #188). | Build logs recorded; a player without the backend contains neither the glue nor the library. |
| 26.6 | Device validation (`needs-device-validation`): Android arm64 IL2CPP and iOS arm64, Stripping High, ALPN `h2`, certificate rejection rows on the real platform verifiers, suspend/resume. | Every row **passes** and is recorded in the journal; a failing row blocks 26.7. |
| 26.7 | `Auto` policy (D5), in a minor release. | #33, #239 and #447 rows pass; selector tests. |
| 26.8 | `[Obsolete]` on `TlsBackend.BouncyCastle`; migration guide. | Release notes of that minor release. |
| 26.9 | Remove BouncyCastle (v2.0), section 5 list. | Shadow build and CI without BouncyCastle. |

26.1–26.3 are sequential. 26.4 and 26.5 can run in parallel after 26.3. 26.6 needs devices.

## 7. Verification

Existing fixtures that get Native rows: `TlsNegativeSuiteTests` (self-signed, untrusted root,
expired, not yet valid, wrong host, CN-only with and without SAN, IP host without an iPAddress
entry, missing intermediate, TLD wildcard, server below TLS 1.2), the wrong-EKU test in
`BouncyCastleChainValidationTests` and the overlong-chain test in `ServerCertificateVerifierTests`.

New cases this design needs:

- **Verdict plumbing:** an invalid verdict fails the handshake; no verdict means no application
  data in either direction; a verdict set twice or outside the paused state is refused; a bridge
  timeout or exception rejects; cancel and dispose while paused.
- **Proof of possession:** a valid chain with a wrong CertificateVerify fails.
- **Algorithms and versions:** SHA-1 handshake signature; SHA-1 or RSA-1024 on the path; a TLS 1.1
  server; the TLS 1.3 downgrade sentinel.
- **Names:** NUL inside a dNSName; malformed or duplicate SAN.
- **Limits:** an oversized Certificate message; a chain of eleven certificates.
- **ClientHello capture:** versions, suites, groups, signature algorithms, ALPN present, no SNI
  for IP literals, A-label SNI.
- **Stream:** FIN at a record boundary, mid-record and during the handshake; HelloRequest; a
  KeyUpdate flood; data after the response in a later record (#1173); a stalled-write backlog.
- **Selection:** every row of the 4.7 table; `Auto` never switches provider after a failure.
- **Shim:** fuzzing of `th_tls_feed` with a sanitizer build; an export-table check that no
  trust-injection symbol exists.
- **Differential:** no chain accepted by Native that SslStream rejects on the same machine.

The Linux binary lets the unit-test runner and CI run real handshakes without Unity, with the limit
stated in 4.3: test anchors go through `X509Chain`, so the production verifiers are covered only by
the host editor run (Windows, macOS) and by 26.6 (iOS, Android). Not verifiable from the Editor:
ALPN on devices, IL2CPP marshalling, Stripping High, the iOS static link, Android page alignment.

## 8. Risks

| Risk | Mitigation |
| --- | --- |
| A mistake in the shim's verify mode or verdict state accepts an unverified certificate. | Fixed in C, specified in 4.3, verdict-plumbing and differential tests, no default of "ok". |
| Binary size is unknown and may exceed what BouncyCastle costs after stripping. | 26.0 measures against budgets set beforehand; Mbed TLS is the second candidate. |
| The project becomes a distributor of native crypto and must react to AWS-LC advisories. | CI-only builds, pinned versions, documented patch process. |
| Symbol clashes with other native SDKs on iOS. | Mandatory prefixing, checked with `nm` and a link against a second OpenSSL copy (26.0, 26.1). |
| A larger ClientHello with ML-KEM fails behind some middleboxes. | Not verified. D8 keeps the hybrid group off until 26.4 has data from `[Category("ExternalNetwork")]` rows. |
| Windows arm64 and Android arm32 are in AWS-LC's lower support tier; Android x86_64 and an x86_64 iOS simulator are not listed. | D7 decides per target; anything shipped gets its own 26.6 row. |
| App-store export or encryption declarations may change when a native crypto library is bundled. | Not verified. The owner checks before the first release with binaries. |
| Two opt-in TLS backends during stages 1–2 double the test matrix. | Shared parametrized fixtures (26.4); stage 3 ends it. |

## 9. Owner decisions

| | Decision | Recommendation |
| --- | --- | --- |
| D0 | What is approved now | Only the 26.0 spike and its budgets. Everything else is decided with its numbers. |
| D1 | Library | AWS-LC (not liboqs, section 2), confirmed or replaced after 26.0. |
| D2 | Replacement path | Staged (section 5); removal in v2.0. |
| D3 | Where binaries live | Decide after 26.0: in-package if the size is acceptable for Git URL installs, otherwise a separate package with the tooling work listed in 4.5. |
| D4 | TLS versions | 1.3 and 1.2 (ECDHE + AEAD). |
| D5 | `Auto` | Explicit only in v1.2. `Auto` may pick Native in a later minor release, only after #33, #239 and #447 rows pass. |
| D6 | Linux | Native unavailable on Linux in the first release. |
| D7 | First binary matrix | Windows x64, macOS universal, iOS arm64 device and simulator, Android arm64-v8a; Linux x64 for CI only. Others on demand. |
| D8 | Post-quantum key share | Off in the first release; offer `X25519MLKEM768` once 26.4 shows no interop failures. |
| D9 | Home of the Android verifier | A new internal engine-referencing assembly shared by both backends. |
| D10 | Differences from BouncyCastle | Reproduce the RSA size, curve and hash bounds in the shim; accept "renegotiation ends the connection". |

## 10. Not measured or not verified

- Performance of BouncyCastle on IL2CPP arm64 (#428 has no results) and of AWS-LC in Unity.
- Binary size of AWS-LC plus shim on any platform.
- SafeHandle and `ref byte` marshalling under IL2CPP; any Unity Editor or player build of this design.
- ld64 behaviour for duplicate hidden symbols (tested with GNU ld only); Android NDK C++ runtime linkage.
- Whether Unity 2022.3 accepts an `.xcframework`; whether 2022.3 ignores importer define constraints as 2021.3 does; native plug-in unloading in the 2022.3 Editor.
- Whether a UPM package can declare a Git dependency.
- The platform-TLS API claims in #429 option 2.
- Mbed TLS size, TLS 1.3 feature set and post-quantum support; the rustls-ffi licence.
- Which CA paths Linux distributions use, and what Unity's SslStream trusts on Linux.
- Middlebox behaviour with the larger ClientHello.
- Export-compliance consequences of bundling native crypto.
- AWS-LC behaviour was read from `main` (5.19.0), not from the tag that will be pinned.
- `Development~/docs/agents/project-status.md` says no release tag is cut; the remote has five. That file needs a correction outside this phase.

## 11. Sources

- Best HTTP changelog (3.2.0): https://bestdocshub.pages.dev/HTTP/changelog/
- Best HTTP TLS handlers: https://bestdocshub.pages.dev/HTTP/intermediate-topics/tls-handlers/
- Best HTTP third-party notices (AWS-LC 5.11.0): https://bestdocshub.pages.dev/HTTP/third-party-notices/
- liboqs README: https://github.com/open-quantum-safe/liboqs/blob/main/README.md
- oqs-provider README: https://github.com/open-quantum-safe/oqs-provider/blob/main/README.md
- AWS-LC README, LICENSE, BUILDING.md, `crypto/fipsmodule/PQREADME.md`: https://github.com/aws/aws-lc
- AWS-LC headers `include/openssl/ssl.h`, `bio.h`, `base.h`: https://github.com/aws/aws-lc/tree/main/include/openssl
- AWS-LC sources read for sections 4.3–4.6: `ssl/handshake.cc` (verify mode and callback), `ssl/extensions.cc` (default signature algorithms), `ssl/ssl_versions.cc` (default floor), `ssl/s3_pkt.cc` (write retry), `ssl/ssl_lib.cc` (SNI), `crypto/bio/pair.c` (EOF), `crypto/x509/x509_def.c` and `by_file.c` (trust paths and environment), `crypto/x509/algorithm.c` (digests), `crypto/x509/v3_utl.c` (CN fallback), `ssl/ssl_x509.cc` (purpose)
- BoringSSL README and LICENSE: https://github.com/google/boringssl
- OpenSSL 3.5 NEWS: https://github.com/openssl/openssl/blob/openssl-3.5/NEWS.md
- Mbed TLS README (licence): https://github.com/Mbed-TLS/mbedtls/blob/development/README.md
- wolfSSL LICENSING: https://github.com/wolfSSL/wolfssl/blob/master/LICENSING
- rustls-ffi README: https://github.com/rustls/rustls-ffi/blob/main/README.md
- IANA TLS Supported Groups (4588 X25519MLKEM768, RFC 10024): https://www.iana.org/assignments/tls-parameters/tls-parameters.xhtml#tls-parameters-8
- Android 16 KB page sizes: https://developer.android.com/guide/practices/page-sizes
- Unity 2022.3 manual, native plug-ins (iOS static linking, `__Internal`): https://docs.unity3d.com/2022.3/Documentation/Manual/NativePlugins.html
- Unity 2022.3 manual, scripting restrictions (`MonoPInvokeCallback`, `MarshalAs`): https://docs.unity3d.com/2022.3/Documentation/Manual/ScriptingRestrictions.html
- Unity 2022.3 manual, assembly definitions (`versionDefines`, define constraints): https://docs.unity3d.com/2022.3/Documentation/Manual/ScriptCompilationAssemblyDefinitionFiles.html

## 12. Review record

Revision 1 was reviewed by three independent reviewers (Unity infrastructure, TLS and security,
and a fact-check of every cited claim). Each finding was re-checked against the code or the source
before this revision. What changed:

- **Security:** the verify mode and verdict state are specified (4.3); two dropped checks and the
  key and hash bounds are restored; AWS-LC defaults that are weaker than today's policy are
  overridden (4.4); the Linux recommendation changed from "AWS-LC verifier with the system bundle"
  to "unavailable"; truncation, write retry and error capture are designed (4.6); `Auto` is
  conditional on passing device rows (4.7).
- **Infrastructure:** the assembly is not engine-free; the selector, capability and tooling edits
  are listed (4.1); the Android verifier's home is a decision (D9); symbol prefixing is mandatory
  and hidden visibility is no longer relied on (4.2); the iOS simulator slice is mandatory; D3 no
  longer claims the separate package is free; the steps are reordered so packaging precedes the
  provider and verification is not a later step (6); exit criteria are pass or fail.
- **Facts corrected:** source size (5.1 MB, not 9.7 MB), release tags (five, not three), the rows
  of the negative suite, the wolfSSL and BoringSSL licence wording, the Android 16 KB scope, and
  the unsupported claim about why Best HTTP kept BouncyCastle.
- **Not adopted:** nothing was rejected as wrong. Two suggestions are recorded as open instead of
  decided: a second library spike (Mbed TLS) and a native `TlsCrypto` under BouncyCastle (3).
