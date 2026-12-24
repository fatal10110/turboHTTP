# Phase 26: Native TLS Backend (AWS-LC), Replacing BouncyCastle

**Milestone:** v1.2: Features & performance for the backend (#429); the removal of BouncyCastle is a breaking change and belongs to v2.0
**Status:** proposed. No code until the owner decisions in section 9 are recorded on #429.
**Dependencies:** Phase 3C (TLS providers), #933 (provider registry), #428 (BouncyCastle benchmark, not run yet)
**Estimated Complexity:** Very High (native build pipeline for five operating systems, a new shipped crypto dependency)
**Compatibility:** Additive until step 26.9. Step 26.9 removes `TlsBackend.BouncyCastle` and `TURBOHTTP_BOUNCYCASTLE`.

This is the design document #429 asks for. It records what was verified, what was not, the
recommended design, and the split into follow-up issues. Every external fact below has a source in
section 11 (fetched 2026-12-24). Section 10 lists what is still unmeasured or unverified.

## 1. Why

Facts from this repository at `4b57c3e`:

- Unity's `SslStream` cannot negotiate ALPN (mono#12880, #418), so `TlsBackend.Auto` and
  `TlsBackend.SslStream` are HTTP/1.1 only. HTTP/2 needs `TlsBackend.BouncyCastle`
  (`Runtime/Core/TlsBackend.cs`, `Development~/docs/agents/platform.md`).
- BouncyCastle is 681 vendored C# files, 9.7 MB of source in `Runtime/Transport/BouncyCastle/Lib/`,
  plus 2,248 lines of glue. It is maintained through a scripted strip in a separate fork
  (`fatal10110/bc-csharp`, `Runtime/Transport/BouncyCastle/README.md`).
- The strip removed features to keep it small: no ML-KEM hybrid groups (decision C), no session
  resumption (F), no OCSP stapling (D), no Ed25519 certificates (E).
- BouncyCastle cannot be used on Linux: there is no platform certificate verifier there, so
  selecting it fails before connecting (#934).
- Its crypto runs in managed code. #428 states that AES runs on the software `AesLightEngine` on
  Unity players. **Nobody has measured the cost**: #428 is open and has no results.
- 106 files under `Tests/` and `Tools~/` reference BouncyCastle; CI has a `tls-interop` job built around it.

## 2. Prior art: what Best HTTP 3.x does

Verified in the vendor's documentation:

- Best HTTP **3.2.0 (2026-10-29)** added `TLSHandlers.Native`, "a bundled AWS-LC TLS 1.3 handler".
  The bundled library is **AWS-LC 5.11.0** (`besthttp_awslc`), linked statically on iOS and tvOS.
- It did **not** replace BouncyCastle. BouncyCastle stays the default handler ("Default when Bouncy
  Castle is compiled in") and the same release updated the bundled copy. `Native` is selected per host.
- The native handler is TLS 1.3 only, offers `h2` and `http/1.1` through ALPN, checks the server
  certificate against the operating system trust store and verifies the host name. It has no
  client certificates and no 0-RTT. If the library cannot be loaded, the connection fails.
- Binaries: Windows x64 and arm64, Linux x64 and arm64, macOS, iOS, tvOS, Android arm64 only.

**liboqs is not what Best HTTP uses, and it cannot replace BouncyCastle on its own.** liboqs is
"an open source C library for quantum-safe cryptographic algorithms": key encapsulation and
signatures, no TLS protocol. Its TLS integration is a separate OpenSSL 3 provider (`oqs-provider`),
so it needs a full OpenSSL underneath. Its README states: "WE DO NOT CURRENTLY RECOMMEND RELYING ON
THIS LIBRARY IN A PRODUCTION ENVIRONMENT OR TO PROTECT ANY SENSITIVE DATA." The post-quantum part
that liboqs would add is already inside AWS-LC: its `ssl.h` defines `SSL_GROUP_X25519_MLKEM768`
(0x11EC), and Best HTTP's notices list `mlkem-native` as compiled into its AWS-LC build.

## 3. Library choice

| Candidate | TLS stack | Licence | Verified facts that decide | Verdict |
| --- | --- | --- | --- | --- |
| **AWS-LC** | yes (libssl, TLS 1.0–1.3 constants in `ssl.h`) | Apache-2.0 OR ISC, with BoringSSL (ISC/Apache-2.0) and OpenSSL (Apache-2.0) parts | CI-tested on Android aarch64, iOS aarch64, Linux, macOS, Windows x86-64; "other platforms" include Android arm32 and Windows aarch64. Assembly for x86 and Arm. ML-KEM and hybrid groups. `SSL_CTX_set_custom_verify` with `ssl_verify_retry` (pausable verification), `SSL_set_alpn_protos`, `BIO_new_bio_pair`, symbol prefixing (`BORINGSSL_PREFIX`, "experimental"), `OPENSSL_SMALL`. Shipped in a Unity asset on these platforms by Best HTTP. | **recommended** |
| BoringSSL | yes | Apache-2.0 / ISC | README: "not intended for general use ... We don't recommend that third parties depend upon it ... no guarantees of API or ABI stability." | rejected: upstream says not to |
| OpenSSL 3.5+ | yes | Apache-2.0 | 3.5 added ML-KEM, ML-DSA, SLH-DSA and prefers hybrid KEM groups. Mobile build and size not evaluated here. | fallback candidate if AWS-LC fails the spike |
| Mbed TLS | yes | Apache-2.0 OR GPL-2.0-or-later | Three libraries on PSA crypto. Post-quantum key exchange support not verified. | not evaluated further |
| wolfSSL | yes | GPLv3 or commercial | The GPL cannot be combined with this MIT package for customers. | rejected: licence |
| rustls-ffi | yes (TLS only) | not checked | Needs the Rust toolchain and `cargo-c` for every target; its crypto backend was not checked. | rejected: second toolchain |
| liboqs (+ oqs-provider + OpenSSL) | no | MIT (liboqs) | Section 2: not a TLS library, not recommended for production by its authors. | rejected |
| Platform TLS per OS (#429 option 2) | yes | none bundled | Three or four separate implementations (Network.framework, Android `SSLEngine` over JNI, SChannel), each with its own I/O model. The API claims in #429 were not re-verified. | rejected for now: three stacks to validate instead of one |

AWS-LC's `main` is at 5.19.0 (API version 38). The pinned version is chosen in step 26.1.

## 4. Design

### 4.1 Shape

```
RawSocketTransport ── ITlsProvider ──┬─ SslStreamTlsProvider      (Transport, built in)
                                     ├─ BouncyCastleTlsProvider   (opt-in, until 26.9)
                                     └─ NativeTlsProvider         (new, opt-in assembly)
                                              │ P/Invoke, 15–20 functions
                                        turbohttp_tls  (C shim, our ABI)
                                              │ static link, hidden + prefixed symbols
                                           AWS-LC libssl + libcrypto
```

- **Managed side:** new assembly `TurboHTTP.Transport.NativeTls` in `Runtime/Transport/NativeTls/`,
  references Core and Transport, excludes WebGL, `noEngineReferences`, compiled only when the
  native binaries are present (4.5). It registers with `TlsProviderSelector.Register` at startup,
  exactly like `BouncyCastleModuleRegistration` (no by-name lookup, #186).
- **Public API:** `TlsBackend.Native = 3` in Core, with XML docs. Nothing else public.
- **Native side:** one library, `turbohttp_tls`, that links AWS-LC statically and exports only
  `th_tls_*` functions. It is **our** ABI: AWS-LC's C++ libssl, its version-dependent API and its
  OpenSSL-named symbols never reach C# or the application's link line.

### 4.2 Why a shim instead of P/Invoking AWS-LC directly

1. **Symbol collisions.** On iOS the library is linked statically into the application. A game
   that also links another OpenSSL or BoringSSL copy would get duplicate `SSL_*` symbols. The shim
   build prefixes AWS-LC's symbols and hides them; only `th_tls_*` is exported.
2. **No callbacks into managed code.** The shim uses a memory BIO pair and never calls back. The
   managed stream pumps ciphertext between the socket and the shim, which is the structure
   `BouncyCastleTlsStream` already has (`ProcessCiphertext`, `TakeOutput`). IL2CPP needs
   `[MonoPInvokeCallback]` only for native-to-managed calls; this design has none.
3. **A small audit surface.** The shim fixes the policy (versions, suites, groups) in C, so the
   managed side cannot be used to weaken it.

Shim API (final names in 26.1): `th_tls_abi_version`, `th_tls_library_version`,
`th_tls_new(host, alpn_wire, alpn_len)`, `th_tls_free`, `th_tls_handshake` (returns done, want-read,
want-write, want-verify or error), `th_tls_feed` (ciphertext in), `th_tls_take` (ciphertext out),
`th_tls_read`, `th_tls_write` (plaintext), `th_tls_has_pending`, `th_tls_peer_chain` (DER
certificates), `th_tls_set_verify_result(ok, alert)`, `th_tls_shutdown`, `th_tls_info` (version,
IANA suite id, group id, ALPN), `th_tls_last_error` (code, alert, text).

### 4.3 Certificate verification (non-negotiable 3)

No path may accept a certificate the platform would reject. The native backend reuses the verifier
stack BouncyCastle uses today; none of it depends on BouncyCastle:

1. The shim registers a C verify callback that returns `ssl_verify_retry`. The handshake pauses and
   `th_tls_handshake` returns want-verify.
2. Managed code reads the peer chain as DER (`th_tls_peer_chain`), bounded by
   `ServerCertificateVerifier.MaxChainLength`.
3. It runs the same checks, in the same order, as `TurboTlsAuthentication`: host identity from
   subjectAltName only (`TlsCertificateNameMatcher`), leaf EKU serverAuth, leaf validity, then
   path validation through `ServerCertificateVerifier.Verify` (Windows crypt32, macOS and iOS
   SecTrust, Android trust manager). The leaf fields are read by the shim (AWS-LC X.509 accessors)
   or by a small DER reader; that choice is made in 26.3.
4. `th_tls_set_verify_result` resumes the handshake or sends the alert. Any bridge failure rejects.

`AndroidTrustManagerVerifier` lives in the BouncyCastle glue today because it needs JNI. Step 26.3
moves it to a place both backends can use. This reshapes #937 (the verifier stack would no longer
be "BouncyCastle-only").

**Linux** has no platform verifier API. Two options (decision D6): verify with AWS-LC's X.509
verifier against the system CA bundle (what OpenSSL-based clients on Linux do), or keep the native
backend unavailable on Linux as BouncyCastle is today.

### 4.4 Protocol policy

- TLS 1.3 and TLS 1.2. TLS 1.2 with ECDHE + AEAD suites only, the same list `TurboTlsClient` offers
  today. (Best HTTP's native handler is TLS 1.3 only; decision D4.)
- Groups: `X25519MLKEM768` (RFC 10024, IANA 4588, "Recommended: Y"), X25519, P-256, P-384
  (decision D8). The ML-KEM-768 public key is 1,184 bytes, so the ClientHello grows.
- No session resumption and no 0-RTT in the first release (parity with strip decision F). No client
  certificates (the transport has none today: `SslStreamTlsProvider` passes `clientCertificates: null`).
- `TlsResult.CipherSuite` keeps the `0x1301` format (`SSL_CIPHER_get_protocol_id`).

### 4.5 Packaging

| Platform | Form | Notes |
| --- | --- | --- |
| Windows x64 (arm64: D7) | `.dll` | NASM needed at build time |
| macOS x64 + arm64 | universal `.dylib` or `.bundle` | built per architecture, then merged |
| Linux x64 (arm64: D7) | `.so` | also what CI uses for real handshakes without Unity |
| iOS arm64 (simulator: D7) | static `.a`, `DllImport("__Internal")` | Unity links iOS plug-ins statically into the executable; AWS-LC's iOS build takes one architecture per CMake run |
| Android arm64-v8a (armeabi-v7a, x86_64: D7) | `.so` per ABI | 16 KB page alignment is mandatory: Google Play requires it for apps targeting Android 15+, and blocks updates without it from 2027-02-01. arm32 is not in AWS-LC's CI-tested list. |
| WebGL | none | the socket transport does not exist there |
| tvOS, visionOS, UWP, consoles | none in the first release | these stay on `SslStream` (HTTP/1.1) |

- **Where the binaries live (decision D3).** Recommended: a separate UPM package in its own
  repository (as the BouncyCastle strip already lives in `fatal10110/bc-csharp`), holding the shim
  source, the build scripts and the binaries. The glue asmdef in this repository gets a
  `versionDefines` entry for that package, so it compiles only when the binaries are installed and
  no scripting define is needed. This keeps the main package pure C# and keeps binary history out
  of its git repository (UPM Git URL installs clone it). Alternative: `Plugins/NativeTls/` in this
  package behind a `TURBOHTTP_NATIVETLS` define, with the Editor plugin gate (Unity 2021.3 ignores
  importer define constraints, `Tools~/ci/check_repo.py` `native`).
- **Supply chain.** Binaries are built only by CI from a pinned AWS-LC tag and commit, with
  recorded toolchain versions and committed SHA-256 checksums. A human never uploads a binary.
  `Third-Party Notices.md` gains the AWS-LC notice. A security release of AWS-LC triggers a rebuild
  and a patch release; this is a standing obligation the project does not have with SslStream.
- **Stripping.** `link.xml` roots only the registration entry point and the provider, as for
  BouncyCastle. P/Invoke signatures use blittable types only (IL2CPP does not reflect `MarshalAs`
  at runtime).

### 4.6 Stream, ownership, concurrency

- `NativeTlsStream : Stream, ITlsBufferedInput`. One `SafeHandle` owns the native session; it is
  freed exactly once on success, failure, cancellation and dispose. The inner stream follows the
  #933 ownership rule.
- A native session is not thread-safe. All shim calls for one session run under the stream's
  protocol lock; socket I/O happens outside it (the existing BouncyCastle stream pattern: protocol
  lock, write gate, one reader).
- Buffers come from `TransportBufferPool`; P/Invoke passes `ref byte` from pooled arrays, so no
  per-record allocation and no unsafe code is required.
- `ITlsBufferedInput.HasBufferedInput` maps to `th_tls_has_pending` plus undelivered ciphertext
  (#1173). A read that ends without `close_notify` fails, as on BouncyCastle (#926).
- Handshake cancellation and the 30 s cap stay in managed code, as today.
- Editor: the native library survives domain reloads. The shim keeps no global session state, and
  sessions are released through their handles.

### 4.7 Selection

- Stage A: explicit only (`TlsBackend.Native`). `Auto` is unchanged.
- Stage B (decision D5, after device validation): `Auto` selects Native when its assembly is
  registered, its library loads and the platform has a verifier; otherwise SslStream. The choice is
  made before the handshake and a failed handshake is never retried on another provider (#34, #110).
- A missing or unloadable library is `TlsFailureCategory.PlatformCapability` for an explicit
  selection (`DllNotFoundException` and `EntryPointNotFoundException` are already classified).
- An ABI check at registration (`th_tls_abi_version`) refuses a binary from another release.

## 5. Replacing BouncyCastle

Releases v1.0.1, v1.1.0 and v1.1.1 already ship `TlsBackend.BouncyCastle`, so removing it is a
breaking change.

| Stage | Release | Change |
| --- | --- | --- |
| 1 | v1.2 | Native backend ships opt-in next to BouncyCastle. |
| 2 | v1.2.x | After device validation: documentation recommends Native for HTTP/2; `Auto` may select it (D5); `TlsBackend.BouncyCastle` becomes `[Obsolete]`. |
| 3 | v2.0 | BouncyCastle removed. |

Removed in stage 3: `Runtime/Transport/BouncyCastle/` (glue and `Lib/`), `TlsBackend.BouncyCastle`,
`TURBOHTTP_BOUNCYCASTLE`, its `link.xml`, the BouncyCastle test fixtures and their rows in
`Tools~/tls-interop` and `Tools~/h2-interop`, the shadow-build variants, the CodeQL exclusion, the
vendored-code rules in `CLAUDE.md` and `architecture.md`, and the customer documentation
(`Documentation~/PlatformNotes.md`, `Modules/Transport.md`, `Troubleshooting.md`,
`MigrationGuide.md`). `fatal10110/bc-csharp` can then be archived.

**What is lost:** HTTP/2 on every platform without a native binary (section 4.5: tvOS, visionOS,
UWP, consoles, and any Android ABI or Windows architecture left out of D7). Those platforms fall
back to SslStream and HTTP/1.1. This is the main cost of full replacement and the reason Best HTTP
kept BouncyCastle.

## 6. Work breakdown

Each step becomes one issue after approval (#429 acceptance criterion 2).

| Step | Content | Exit criterion |
| --- | --- | --- |
| 26.0 | Evidence. Run #428 (BouncyCastle vs SslStream). Spike: build AWS-LC + a minimal shim for Linux x64, Android arm64, iOS arm64; record binary size with and without `OPENSSL_SMALL`, handshake time and throughput against the #428 rows. | Numbers recorded; go/no-go and D1 confirmed. |
| 26.1 | Shim C API and build: CMake, pinned AWS-LC, symbol prefix, hidden visibility, 16 KB alignment, CI build matrix, checksums, notices. | Reproducible binaries for the D7 matrix; exported symbols are only `th_tls_*`. |
| 26.2 | Managed provider: `TlsBackend.Native`, `NativeTlsProvider`, `NativeTlsStream`, handles, registration, capabilities, alert and error mapping. Alert classification moves from the BouncyCastle glue to shared `Transport/Tls`. | Loopback handshake with ALPN `h2` under the unit-test runner on Linux. |
| 26.3 | Certificate verification through `ServerCertificateVerifier`; leaf checks without BouncyCastle; Android verifier re-homed; Linux per D6. | `TlsNegativeSuiteTests` passes for Native with positive controls. |
| 26.4 | Tests: provider contract, truncation, cancel/dispose, duplex, fatal alerts, WebSocket, CONNECT tunnel `h2` (22c), `tls-interop` and `h2-interop` rows, allocation gate for the record path. | Every BouncyCastle fixture has a Native twin or a shared parametrized fixture. |
| 26.5 | Packaging: importer metas, asmdef and `versionDefines` (or define + plugin gate), `link.xml`, `check_repo.py` rules for non-`__Internal` imports, documentation. | `check.sh --full` passes; player builds with and without the package. |
| 26.6 | Device validation (`needs-device-validation`): Android arm64 IL2CPP and iOS arm64, Stripping High, ALPN `h2`, certificate rejection rows, suspend/resume. | Rows recorded in the journal. |
| 26.7 | `Auto` policy (D5) and documentation of the HTTP/2 recommendation. | Selector tests; docs. |
| 26.8 | `[Obsolete]` on `TlsBackend.BouncyCastle`; migration guide. | v1.2.x release notes. |
| 26.9 | Remove BouncyCastle (v2.0), section 5 list. | Shadow build and CI without BouncyCastle. |

26.1–26.3 are sequential. 26.4 and 26.5 can run in parallel after 26.3. 26.6 needs devices.

## 7. Verification

- Deterministic NUnit tests under `Tests/Runtime/Transport/Tls/`; the Linux binary lets the
  unit-test runner and CI do real handshakes without Unity.
- The negative certificate suite is the gate for non-negotiable 3: expired, wrong host, untrusted
  root, wrong EKU, CN-only, IP literal without an iPAddress entry, chain too long.
- Interop: `Tools~/tls-interop` (OpenSSL server) and `Tools~/h2-interop` rows for Native.
- Fuzzing: the existing `fuzz.yml` covers parsers; the shim boundary gets length and state checks
  with a sanitizer build of the shim in CI.
- Not verifiable from the Editor: ALPN on devices, IL2CPP marshalling, Stripping High, iOS static
  link, Android page alignment. These are 26.6 rows.

## 8. Risks

| Risk | Mitigation |
| --- | --- |
| Binary size is unknown and may exceed what BouncyCastle costs after stripping. | 26.0 measures before any commitment. |
| The project becomes a distributor of native crypto and must react to AWS-LC advisories. | CI-only builds, pinned versions, documented patch process. |
| Symbol clashes with other native SDKs on iOS. | Prefixed and hidden symbols; the prefix feature is "experimental" upstream, so 26.1 tests a link against a second OpenSSL copy. |
| A larger ClientHello with ML-KEM fails behind some middleboxes. | Not verified. 26.4 tests against public hosts under `[Category("ExternalNetwork")]`; D8 can ship the hybrid group off by default. |
| Android arm32 is outside AWS-LC's CI-tested platforms. | D7 decides whether to ship it. |
| App-store export or encryption declarations may change when a native crypto library is bundled. | Not verified. The owner checks before the first release with binaries. |
| Two opt-in TLS backends during stages 1–2 double the test matrix. | Shared parametrized fixtures (26.4); stage 3 ends it. |

## 9. Owner decisions

| | Decision | Recommendation |
| --- | --- | --- |
| D1 | Library | AWS-LC (not liboqs, section 2), confirmed after the 26.0 spike. |
| D2 | Replacement path | Staged (section 5); removal in v2.0. |
| D3 | Where binaries live | Separate UPM package and repository, glue here behind `versionDefines`. |
| D4 | TLS versions | 1.3 and 1.2 (ECDHE + AEAD). |
| D5 | `Auto` | Explicit only in v1.2; `Auto` may pick Native after 26.6. |
| D6 | Linux trust | AWS-LC X.509 verifier against the system CA bundle. |
| D7 | First binary matrix | Windows x64, macOS universal, Linux x64, iOS arm64, Android arm64-v8a. Others on demand. |
| D8 | Post-quantum key share | Offer `X25519MLKEM768` first once 26.4 shows no interop failures. |

## 10. Not measured or not verified

- Performance of BouncyCastle on IL2CPP arm64 (#428 has no results) and of AWS-LC in Unity.
- Binary size of AWS-LC plus shim on any platform.
- Whether Unity 2022.3 accepts an `.xcframework` for iOS device and simulator slices.
- The platform-TLS API claims in #429 option 2.
- Mbed TLS post-quantum support; the rustls-ffi licence.
- Middlebox behaviour with the larger ClientHello.
- Export-compliance consequences of bundling native crypto.
- `Development~/docs/agents/project-status.md` says no release tag is cut; the remote has
  `v1.0.1`, `v1.1.0` and `v1.1.1`. That file needs a correction outside this phase.

## 11. Sources

- Best HTTP changelog (3.2.0): https://bestdocshub.pages.dev/HTTP/changelog/
- Best HTTP TLS handlers: https://bestdocshub.pages.dev/HTTP/intermediate-topics/tls-handlers/
- Best HTTP third-party notices (AWS-LC 5.11.0): https://bestdocshub.pages.dev/HTTP/third-party-notices/
- liboqs README: https://github.com/open-quantum-safe/liboqs/blob/main/README.md
- oqs-provider README: https://github.com/open-quantum-safe/oqs-provider/blob/main/README.md
- AWS-LC README (platforms, post-quantum): https://github.com/aws/aws-lc/blob/main/README.md
- AWS-LC LICENSE: https://github.com/aws/aws-lc/blob/main/LICENSE
- AWS-LC BUILDING.md (Android, iOS, prefixed symbols, `OPENSSL_SMALL`): https://github.com/aws/aws-lc/blob/main/BUILDING.md
- AWS-LC `include/openssl/ssl.h`, `bio.h`, `base.h` (APIs and version named above): https://github.com/aws/aws-lc/tree/main/include/openssl
- AWS-LC PQREADME (ML-KEM sizes): https://github.com/aws/aws-lc/blob/main/crypto/fipsmodule/PQREADME.md
- BoringSSL README: https://github.com/google/boringssl/blob/main/README.md
- OpenSSL 3.5 NEWS: https://github.com/openssl/openssl/blob/openssl-3.5/NEWS.md
- Mbed TLS README (licence): https://github.com/Mbed-TLS/mbedtls/blob/development/README.md
- wolfSSL LICENSING: https://github.com/wolfSSL/wolfssl/blob/master/LICENSING
- rustls-ffi README: https://github.com/rustls/rustls-ffi/blob/main/README.md
- IANA TLS Supported Groups (4588 X25519MLKEM768, RFC 10024): https://www.iana.org/assignments/tls-parameters/tls-parameters.xhtml#tls-parameters-8
- Android 16 KB page sizes: https://developer.android.com/guide/practices/page-sizes
- Unity 2022.3 manual, native plug-ins (iOS plug-ins are statically linked, `__Internal`): https://docs.unity3d.com/2022.3/Documentation/Manual/NativePlugins.html
- Unity 2022.3 manual, scripting restrictions (`MonoPInvokeCallback`, `MarshalAs`): https://docs.unity3d.com/2022.3/Documentation/Manual/ScriptingRestrictions.html
