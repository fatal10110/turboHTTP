# Phase 26: Native TLS Backend (AWS-LC), Replacing BouncyCastle

**Milestone:** v1.2: Features & performance for the backend (#429); the removal of BouncyCastle is a breaking change and belongs to v2.0
**Status:** proposed, revision 3 (after two rounds of independent review, section 12). The only approval asked for now is decision D0: run the 26.0 spike.
**Dependencies:** Phase 3C (BouncyCastle TLS fallback), #933 (provider registry), #428 (BouncyCastle benchmark, not run yet), #937 (v1.1; its acceptance criteria conflict with this design, decision D11)
**Estimated Complexity:** Very High (native build pipeline for five operating systems, a new shipped crypto dependency, a second certificate-verification call path)
**Compatibility:** Additive for defined enum values until 26.7. 26.2 makes an undefined `TlsBackend` value throw instead of meaning `Auto`; 26.7 changes what `Auto` selects; 26.8 adds obsolete warnings; 26.9 removes `TlsBackend.BouncyCastle` and `TURBOHTTP_BOUNCYCASTLE`.

This is the first version of the design document #429 asks for. It does **not** yet meet #429
acceptance criterion 1: there are no #428 numbers and no binary sizes (step 26.0 produces them).
External facts carry a source in section 11 (fetched 2026-12-24); what was not verified is listed
in section 10. "The TLS rule" below means the first non-negotiable of `CLAUDE.md` section 3: no
path may accept a certificate the platform would reject.

## 1. Why

Facts from this repository (`main` at `4b57c3e`):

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
- 117 tracked files under `Tests/` and `Tools~/` reference BouncyCastle or its define (112 by
  name); CI has a `tls-interop` job with BouncyCastle rows.

## 2. Prior art: what Best HTTP 3.x does

Verified in the vendor's documentation:

- Best HTTP **3.2.0 (2026-10-29)** added `TLSHandlers.Native`, "a bundled AWS-LC TLS 1.3 handler".
  The bundled library is **AWS-LC 5.11.0** (`besthttp_awslc`), linked statically on iOS and tvOS.
- It did **not** replace BouncyCastle. BouncyCastle stays the default handler ("Default when Bouncy
  Castle is compiled in") and the same release updated the bundled copy. `Native` is selected per
  host. The three pages cited give no reason for keeping it.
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
| BoringSSL | Apache-2.0 | README: "not intended for general use ... We don't recommend that third parties depend upon it ... no guarantees of API or ABI stability." | rejected: upstream says not to |
| Mbed TLS | Apache-2.0 OR GPL-2.0-or-later | Three libraries on PSA crypto. #429 names it as the smaller option. Size, TLS 1.3 feature set and post-quantum support were not evaluated. | second spike candidate if AWS-LC misses the size budget |
| OpenSSL 3.5+ | Apache-2.0 | 3.5 added ML-KEM, ML-DSA, SLH-DSA and prefers hybrid KEM groups. Mobile build and size not evaluated. | last fallback (order below) |
| rustls-ffi | not checked | Default crypto provider is `aws-lc-rs`, with post-quantum key exchange, so it runs on the same crypto as the recommendation. Needs the Rust toolchain and `cargo-c` for every target. | not chosen: a second toolchain over the same crypto |
| wolfSSL | GPLv3 or commercial | Reading of its LICENSING file: a customer who ships a player containing it must license the combined work under GPLv3 or buy the commercial licence. | rejected as a default dependency of an MIT package |
| liboqs (+ oqs-provider + OpenSSL) | MIT (liboqs) | Section 2: not a TLS library, not recommended for production by its authors. | rejected |
| BouncyCastle protocol engine + native `TlsCrypto` | — | Would address only the #428 performance question and keeps the 681 files. Not evaluated. | not evaluated |

### 3.1 Platform TLS per operating system (#429 option 2), and the fallback order

Network.framework, Android `SSLEngine` over JNI and SChannel would each be a separate
implementation with its own I/O model, and the API claims in #429 were not re-verified here. It is
not recommended as the first step for that reason. It has one property the bundled option lacks:
the platform's own stack verifies the certificate, so the TLS rule holds by construction instead of
by a bridge we write (section 4.3).

**If 26.0 fails**, the next option depends on which row failed:

- the size budget: an Mbed TLS spike;
- the verification pause-and-resume row, or the iOS link rows: platform TLS;
- OpenSSL only if both of those are rejected.

AWS-LC's `main` is at 5.19.0 (API version 38). The pinned version is chosen in step 26.1, and every
AWS-LC behaviour quoted below is re-checked against that tag. This is not a formality: the
end-of-stream behaviour in 4.6 differs between 5.0.0, 5.11.0 and `main`.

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
  It references Core, Transport and the verifier assembly of D9, and excludes WebGL. It is **not**
  engine-free: like the BouncyCastle glue it needs `UnityEngine` for
  `[RuntimeInitializeOnLoadMethod]`, `[Preserve]`, `[assembly: AlwaysLinkAssembly]` and the Editor
  `InitializeOnLoadMethod` (`[ModuleInitializer]` is not supported, `platform.md`). It registers
  with `TlsProviderSelector.Register`, no by-name lookup (#186). It contains no unsafe code (only
  Transport may): buffers cross the boundary as `ref byte`.
- **Public API:** `TlsBackend.Native = 3` in Core; a public `EnsureRegistered` method (as
  BouncyCastle has: it registers itself at startup and the method allows doing so by hand); one new
  field on the public `TlsPlatformCapabilitySummary`. All with XML docs.
- **Existing code that must change with it:**
  - `TlsProviderSelector.cs`: the registry array sized `BouncyCastle + 1`; `SlotOf`;
    `GetProvider`, whose `default:` case sends any unknown enum value to `Auto` and must throw
    `InvalidOperationException` (the type `ResolveProvider` maps to `Configuration`);
    `ResolveProvider(backend, platform)`, which special-cases only BouncyCastle;
    `IsBouncyCastleUsable`, which needs a Native counterpart including the test-anchor exception
    (4.7).
  - `RawSocketTransport.ProbeCapabilities`, which knows only SslStream and BouncyCastle, so a
    Native-only project would report no HTTP/2.
  - User-facing strings that name `TlsBackend.BouncyCastle` and that Native would report:
    `ServerCertificateVerifier.LinuxUnsupportedDetail` and the detail in `AppleTrustVerifier.cs`.
  - `InternalsVisibleTo` in Transport and its pin (`ShippedFriendAssembliesTests`); the `link.xml`
    pins in `LinkXmlByNameTargetTests`.
  - Tooling: `check_repo.py` (`ASMDEF_EXPECTED`, `ALLOWED_REFS`, `VERSION_DEFINES`),
    `shadow_build.py` (`OPT_IN_DEFINES`), a new file under `Tools~/ci/api-baseline`,
    `Tools~/unit-tests` (`TurboHTTP.UnitTests.csproj`, `UnitHarnessStartup.cs`) and the interop
    project files.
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
`th_tls_has_pending`, `th_tls_peer_chain` (DER certificates), `th_tls_leaf_identity` (4.3),
`th_tls_check_path` (the platform-built path in, signature-algorithm and key bounds applied, 4.3),
`th_tls_set_verify_result(session, verdict, chain_sha256)`, `th_tls_shutdown`, `th_tls_info`
(version, IANA suite id, group id, ALPN), `th_tls_error` (reason code and alert stored in the
session by the failing call).

There is no function that creates a context. The single immutable `SSL_CTX` is a C-side static,
initialised once and thread-safely on first use. Managed registration runs again after every
Editor domain reload while the library stays loaded (the Unity 2022.3 manual: "A native plug-in
cannot be unloaded ... To unload the plug-in, you must restart Unity"), so a context created per
registration would leak.

AWS-LC's error queue is per thread and async continuations change threads, so an error is captured
inside the failing call, never fetched later. The shim exports no function that adds a trust
anchor (#924).

**Which `SSL_METHOD`.** `TLS_with_buffers_method` "avoids all use of crypto/x509" and makes every
client connection fail unless a custom verifier is installed, which matches this design; the shim
would still call AWS-LC's X.509 parser itself for the leaf. `TLS_method` links the X.509 verifier,
including the environment-variable trust paths 4.3 calls unsafe. Which one is used, and what each
costs in size, is a 26.0 measurement.

### 4.3 Certificate verification (the TLS rule)

This is the part of the design with the least margin.

**Mechanics in the shim**

- `SSL_CTX_set_custom_verify(ctx, SSL_VERIFY_PEER, cb)`. With `SSL_VERIFY_NONE` AWS-LC turns an
  invalid verdict into success, so the mode is fixed in C and tested.
- AWS-LC has no call that delivers the verdict of a paused verification: when the paused handshake
  continues, it invokes the callback again. (`SSL_set_verify_result` only overwrites what
  `SSL_get_verify_result` reports; the shim never uses it.)
- AWS-LC's own X.509 verifier does not run when a custom callback is set, and in this design it
  checks no certificate signature at all. Nothing relies on it, and `X509_check_host` is never used
  (it falls back to the subject CN when the certificate has no dNSName entry).
- `SSL_CTX_set_max_cert_list` is set to 32 KiB. BouncyCastle's 32 KiB cap is on any single
  handshake message; for a client AWS-LC applies `max_cert_list` the same way during the handshake.
  AWS-LC's default is 100 KB. `th_tls_peer_chain` has a stated size contract.

**Verdict state.** Revision 2 said the verdict is "bound to a SHA-256 of the exported chain"
without saying who computes it; a digest the shim computes twice over the same chain always
matches and protects nothing. The state is:

1. The callback returns `ssl_verify_retry` until a verdict exists. There is no default of "ok".
2. `th_tls_set_verify_result` is accepted only while paused, only once, and only after the whole
   chain was exported during this pause.
3. The managed side passes the SHA-256 of the exact bytes it handed to the platform verifier
   (each certificate length-framed). The shim compares it with its own digest of
   `SSL_get0_peer_certificates`; a mismatch is an invalid verdict.
4. "ok" is one non-zero constant. Zero and every other value mean invalid (the #278 convention of
   `CertificateVerificationStatus`).
5. The callback consumes the verdict; afterwards the state is terminal, never "pending" again.
6. The shim keeps an `authenticated` flag, set only when its callback returned `ssl_verify_ok`.
   `th_tls_handshake` reports done only if it is set, and `th_tls_read` and `th_tls_write` refuse
   otherwise.

Point 6 exists because AWS-LC finishes some handshakes without calling the callback: a resumed
session unless `SSL_CTX_set_reverify_on_resume` is set (TLS 1.2 and 1.3), and a cipher suite
without certificate authentication. Neither is reachable with the 4.4 policy (no session is ever
offered, no such suite is enabled), but the flag keeps the shim fail-closed if that changes, and
`SSL_CTX_set_reverify_on_resume(ctx, 1)` is set as well. For a client that offers no session, with
renegotiation off, the TLS reviewer found no TLS 1.2 or 1.3 sequence in which the callback runs
twice with a verdict, runs on a different chain, or is skipped.

In TLS 1.3 the callback runs **before** the server's CertificateVerify is checked. An "ok" verdict
therefore does not mean the peer holds the key; only a finished handshake does. No application
data moves before `th_tls_handshake` reports done.

**Checks, in the order `TurboTlsAuthentication` runs them today**

1. An empty chain is rejected.
2. The chain is no longer than `ServerCertificateVerifier.MaxChainLength`.
3. Leaf: host identity from subjectAltName only (`TlsCertificateNameMatcher`); extended key usage,
   when present, contains serverAuth or anyExtendedKeyUsage (absent passes, as today; present and
   empty, or malformed, rejects); validity.
4. Path validation through `ServerCertificateVerifier.Verify` (Windows crypt32, macOS and iOS
   SecTrust, the Android trust manager). Only `IsTrusted` is accepted; any bridge failure, timeout
   or exception rejects. One `now` is used for the leaf and the path.
5. The signature-algorithm check on the platform-built path (`CheckPathSignatureAlgorithms`, today
   BouncyCastle's `CheckPeerSigAlgs`, which skips the anchor's own signature): `th_tls_check_path`.

Also carried over: the alert chosen per failure, and no server-controlled text in exception
messages (#916).

**Leaf export (`th_tls_leaf_identity`).** The leaf is parsed in the shim by AWS-LC and exported as
length-prefixed bytes, never C strings (embedded NUL). No new hand-written DER parser.

- AWS-LC's `X509V3_get_d2i` returns NULL for an absent, a duplicate and a malformed extension
  alike; the header marks its wrapper `X509_get_ext_d2i` "difficult to use correctly". The shim
  distinguishes the three through the `out_critical` value; duplicate and malformed reject.
  Neither ever reads as "no names".
- Every GeneralName is exported with its type tag; only dNSName and iPAddress are used.
- Validity is exported as POSIX seconds, not ASN.1 time text.
- On Android this export is the **only** host-name check: the trust manager takes the host for
  per-domain configuration and does not match it (`AndroidTrustManagerVerifier.cs`). Windows and
  Apple also apply host policy in the platform verifier, so a parser disagreement fails closed
  there. The SAN test vectors of section 7 therefore run on the Android row of 26.6.

**Bounds BouncyCastle has today** (`BouncyCastle/README.md`, "Other bounds", E1, E5): RSA peer
moduli 2048–8192 bits with a public exponent of at most 64 bits; a whitelist of curves and of
SHA-256/384/512; ASN.1 nesting depth 64. AWS-LC's default handshake signature list ends with
`SSL_SIGN_RSA_PKCS1_SHA1`. Each of these is either reproduced in the shim or recorded as an owner
decision (D10); none is dropped silently.

**Android verifier (D9).** `AndroidTrustManagerVerifier` lives in the BouncyCastle glue because it
needs JNI. It cannot move into Transport (engine-free) and optional modules may not reference each
other. A second copy would be refused: the process-wide verifier slot is first-wins and
`RequirePlatformVerifier` throws for a different delegate. The workable home is a new internal
engine-referencing assembly that both backends reference. It needs: `InternalsVisibleTo` from
Transport (and the pin), `defineConstraints` `TURBOHTTP_BOUNCYCASTLE || TURBOHTTP_NATIVETLS`, WebGL
excluded, entries in `ASMDEF_EXPECTED` and `ALLOWED_REFS` for all three assemblies, and a
documented exception in `architecture.md`. Revision 2's alternative, a hook registered from
`TurboHTTP.Unity`, is not implementable: that assembly may reference only Core and also builds for
WebGL, where Transport does not exist.

**#937 (D11).** Its acceptance criteria put `ServerCertificateVerifier`, the Windows, macOS and
Apple verifiers and the iOS SecTrust bridge behind `TURBOHTTP_BOUNCYCASTLE`. Native needs all of
them without that define. #937 is in v1.1, before this work, so its condition must become
`TURBOHTTP_BOUNCYCASTLE || TURBOHTTP_NATIVETLS` (plug-in gate included) or it must wait.

**Linux (D6).** There is no platform verifier API. What Unity's `SslStream` trusts is the oracle since
#1970: the system bundle file only (`Development~/docs/agents/platform.md`). AWS-LC's verifier is not a safe substitute as shipped: its default trust locations are
compiled in as `/etc/ssl/cert.pem` and `/etc/ssl/certs`, the unprivileged environment variables
`SSL_CERT_FILE` and `SSL_CERT_DIR` override them, the serverAuth purpose is applied only on the
code path that a custom callback replaces, and it accepts SHA-1 certificate signatures.
Recommendation: **Native is unavailable on Linux in the first release**, as BouncyCastle is (#934),
with the same exception BouncyCastle has: test and harness builds that register test trust anchors
(4.7). The Linux binary exists for those builds only and is not shipped to players.

### 4.4 Protocol policy, all set explicitly in the shim

Any configuration call that fails leaves the provider unusable; there is no fallback to defaults.

- **Versions:** `SSL_CTX_set_min_proto_version(TLS1_2_VERSION)` (AWS-LC's default floor is
  TLS 1.0); maximum TLS 1.3. Best HTTP's native handler is TLS 1.3 only (decision D4).
- **Suites:** the nine `TurboTlsClient.OfferedCipherSuites`. TLS 1.2 through
  `SSL_CTX_set_strict_cipher_list`, TLS 1.3 through `SSL_CTX_set_ciphersuites`. The second call
  parses non-strictly, so the shim checks that the resulting list has exactly nine suites.
  BouncyCastle offers ChaCha20-Poly1305 first in both versions because its AES is software (strip
  decision G); AWS-LC takes AES hardware into account when it builds the TLS 1.3 list. The order
  is a D10 decision, measured in 26.0 and asserted by the ClientHello capture test.
- **Verify signature algorithms:** `SSL_CTX_set_verify_algorithm_prefs` with ECDSA P-256/384/521,
  `rsa_pss_rsae` and RSA PKCS#1, each with SHA-256/384/512. No SHA-1, no Ed25519, no ML-DSA. This
  is **not** exact parity: BouncyCastle also offers `rsa_pss_pss_sha256/384/512`, for which AWS-LC
  has no code point, so servers whose certificate key is RSASSA-PSS stop working (D10).
- **Groups:** X25519, P-256, P-384, P-521, the set and order BouncyCastle offers (in TLS 1.2 the
  list also limits ECDSA certificate curves). AWS-LC's **default** list is hybrid-first, so the
  list is always set. `X25519MLKEM768` (RFC 10024, IANA 4588, "Recommended: Y") is decision D8.
  Its client share is 1,216 bytes, and ordering does not avoid it: AWS-LC sends one post-quantum
  and one classical share whenever the list contains both kinds.
- **Sessions:** `SSL_OP_NO_TICKET` and `SSL_SESS_CACHE_OFF` are set, and `SSL_set_session` is never
  called. The client cache is off by default, but the TLS 1.2 `session_ticket` extension is sent
  unless that option is set. In TLS 1.3 `psk_key_exchange_modes` is always sent, so servers send
  NewSessionTicket messages; AWS-LC parses and drops each one. Their count is peer-controlled; the
  size of each is capped by `max(16384, max_cert_list)`. No 0-RTT, no client certificates (the
  transport has none today: `SslStreamTlsProvider` passes `clientCertificates: null`).
- **Renegotiation:** never (AWS-LC's default). A TLS 1.2 HelloRequest ends the connection with a
  fatal alert, where BouncyCastle answers with a warning and continues (D10).
- **RFC 9113 section 9.2:** nothing further to set. Renegotiation is off, no block-listed suite is
  offered, and AWS-LC's `ssl.h` has no TLS-level compression (only certificate-compression hooks,
  which the shim does not install).
- **SNI:** `th_tls_new` receives `TlsHostName.ToSniHostName(host)` or NULL; AWS-LC checks only the
  length and would send an IP literal. The shim never derives the verification identity from it.
- **ALPN:** `SSL_set_alpn_protos` returns zero on success; a ClientHello capture test covers it.
- `TlsResult.CipherSuite` keeps the `0x1301` format (`SSL_CIPHER_get_protocol_id`).

### 4.5 Packaging

| Platform | Form | Notes |
| --- | --- | --- |
| Windows x64 (arm64: D7) | `.dll` | NASM needed at build time; Windows arm64 is in AWS-LC's "other platforms" tier |
| macOS x64 + arm64 | universal `.dylib` or `.bundle` | built per architecture, then merged |
| Linux x64 | `.so` | test and harness builds only; not in the package that players are built from |
| iOS arm64 device, and simulator (below) | static `.a`, `DllImport("__Internal")` | Unity links iOS plug-ins statically |
| Android arm64-v8a (armeabi-v7a, x86_64: D7) | `.so` per ABI | Google Play requires apps targeting Android 15 (API 35)+ to support 16 KB pages on 64-bit devices; from 2027-02-01 updates that do not cannot be released. arm32 is in AWS-LC's "other platforms" tier; Android x86_64 is not listed at all. The C++ runtime linkage is decided in 26.1. |
| WebGL | none | the socket transport does not exist there |
| tvOS, visionOS, UWP, consoles | none in the first release | these stay on `SslStream` (HTTP/1.1) |

**iOS simulator: not designed yet, a 26.0 row.** Unity links iOS plug-ins statically, so a
simulator build with the glue compiled and no matching library fails at the Xcode link. What is
known:

- Unity 2022.3 builds the simulator player as ARM64, X86_64 or Universal (Player settings).
- The "Arm64 Simulator" architecture option of the plug-in importer was added in 2022.3.54f1.
  `package.json` allows any 2022.3 patch.
- `.xcframework` is not in the 2022.3 list of plug-in file types; Unity 6000.0 added it.
- An x86_64 iOS simulator is not in AWS-LC's platform lists.
- `Tools~/unity/build-ios-test-player.sh` says the pinned 2022.3.62f3 builds an x86_64-only
  simulator player. That contradicts the two Unity sources above and was not settled here.

D7 must therefore state: the minimum 2022.3 patch for Native, which simulator architectures get a
slice, how Unity selects the slice, and what a simulator build without a slice does (glue compiled
out, or a documented link failure).

"Glue compiled" must not be confused with "binary present for this target". 26.2 delivers a table
per platform and ABI: compiled or not, registered or not, and the error an explicit
`TlsBackend.Native` gives.

**Where the binaries live (D3, decided after 26.0 has sizes).** Neither option is free:

- *In this package* (`Plugins/NativeTls/`, define `TURBOHTTP_NATIVETLS`): one package for the user.
  Costs:
  - `check_repo.py` `native` cannot check it today. It finds exports only as `extern "C"` in
    `.mm`, `.m`, `.c` and `.cpp` files and never reads the importer of a `.a`, `.so`, `.dll` or
    `.dylib`. It needs binary-importer checks (platform, CPU, define) and export resolution from a
    committed symbol list.
  - The shim's C sources must stay outside the imported folders (for example under `Tools~/`):
    Unity treats `.c` files as plug-ins and would compile them into the Xcode project beside the
    static library.
  - `TurboHttpBackgroundPluginGate` applies one define and needs a second. Its reason is Unity
    2021.3 behaviour, which the package no longer targets; 26.2 checks what 2022.3 does.
  - Every AWS-LC update adds a full set of binaries to this repository's history.
- *A separate package and repository* (as the strip lives in `fatal10110/bc-csharp`): the main
  package stays pure C#. Costs:
  - Users install two packages. Unity's manual: "You can't specify Git dependencies in a
    `package.json` file because the Package Manager doesn't support Git dependencies between
    packages."
  - The glue asmdef needs a `versionDefines` entry **and** a matching `defineConstraints` entry.
  - Compiling and analysing the glue needs only the define in `OPT_IN_DEFINES`; fetching the
    binary package is needed only to run handshakes in CI.
  - `check_repo.py` `native` must resolve exports from the other repository's symbol list.
- Git LFS for the binaries is not an option to rely on: if the LFS client is missing, the Package
  Manager checks out pointer files instead of the binaries (same manual page).

**Other rules**

- Binaries are built only by CI from a pinned AWS-LC tag and commit, with recorded toolchain
  versions and committed SHA-256 checksums; a `check_repo.py` check ties each committed binary to
  its checksum. `Third-Party Notices.md` gains AWS-LC and what it bundles (Best HTTP's notices list
  mlkem-native, s2n-bignum and Jitter Entropy among others).
- A security release of AWS-LC requires a rebuild and a patch release: a standing obligation the
  project does not have with SslStream (D12).
- P/Invoke passes blittable arguments (a design choice: no marshalling stubs or copies; IL2CPP
  supports `MarshalAs` at compile time). The session handle is a `SafeHandle` or has an equivalent
  finalizer, so a stream that is never disposed does not leak native memory; which of the two is a
  26.0 item, because SafeHandle marshalling under IL2CPP was not checked.
- Editor: upgrading the package needs an Editor restart, because a loaded native plug-in cannot be
  unloaded. The ABI check catches new glue on an old library.

### 4.6 Stream, ownership, concurrency

- `NativeTlsStream : Stream, ITlsBufferedInput`. The native session has one owner and is freed
  exactly once on success, failure, cancellation and dispose, including while paused in
  verification. The handle is reference-counted against in-flight calls: today's provider abandons
  a handshake that keeps running after the stream is disposed (#344), which with a native session
  would otherwise be a use-after-free. The inner stream follows the #933 ownership rule.
- A native session is not thread-safe. All shim calls for one session run under the stream's
  protocol lock; socket I/O happens outside it (the existing pattern: protocol lock, write gate,
  one reader).
- **Initialisation.** Registration only stores the provider, as today (`ProbeCapabilities` is
  lazy so that "registration at startup does not initialize the TLS providers"). The library is
  loaded, `th_tls_abi_version` checked and the context created on first use; the outcome is cached
  and never changes afterwards.
- **Writes.** AWS-LC commits to the data of a failed `SSL_write`, and a retry must present the same
  bytes and not fewer. `SSL_MODE_ACCEPT_MOVING_WRITE_BUFFER` is set so the pointer may differ.
  `SSL_MODE_ENABLE_FALSE_START` is never set. The BIO pair's default size is 17 KiB, less than one
  chunk the current stream writes (2^14 + 1024 bytes of plaintext, two records), so the retry path
  is reached in normal use; the pair is sized for one such chunk plus record overhead per
  direction, with the numbers fixed in 26.1. A write is not cancellable after its first shim call,
  and a failed inner write poisons the stream, as on BouncyCastle. Pending output is bounded by
  the BIO size; AWS-LC suppresses further KeyUpdate acknowledgements until the pending one is
  written, so a peer cannot grow it. Revision 2's separate 64 KiB backlog bound had nothing to
  bound and is dropped.
- **End of stream (#926).** A read ends cleanly **only** when `SSL_get_error` is
  `SSL_ERROR_ZERO_RETURN` (a `close_notify` was read). Every other non-retry outcome after
  `th_tls_feed_eof` is a truncation and fails. The rule is a whitelist because the error shape
  depends on the AWS-LC version: `main` reports an unexpected EOF only when the read BIO signals
  it (which a BIO pair does only after its write side is shut down), 5.11.0 has no such condition,
  and the read path of 5.0.0 (`ssl_buffer.cc`) has no unexpected-EOF handling at all. During the
  handshake an EOF is never reported as an unexpected EOF, so that case has its own mapping to a
  handshake failure. Order: local dispose
  is checked first (#915); all unfed ciphertext is fed before `th_tls_feed_eof`; `th_tls_read` is
  drained (a `close_notify` may still be undecrypted); then the decision.
  `SSL_OP_IGNORE_UNEXPECTED_EOF` is never set.
- `ITlsBufferedInput.HasBufferedInput` is `th_tls_has_pending` or any undecrypted ciphertext
  (#1173), and stays conservative. It can be true for undecrypted non-application records, which
  BouncyCastle processes eagerly, so fewer connections may be reused; 26.4 measures it.
- Post-handshake: KeyUpdate is handled by the library and its acknowledgement goes out with the
  next write. No KeyUpdate count limit was found in AWS-LC; the flood case is a test.
- Buffers come from `TransportBufferPool`. Handshake cancellation and the 30 s cap stay in managed
  code.

### 4.7 Selection

Results are as `ResolveProvider` reports them (`TlsHandshakeException`); the public `GetProvider`
throws `InvalidOperationException` for the same cases.

| Situation | Result |
| --- | --- |
| `TlsBackend.Native`, glue not compiled or package absent | `Configuration`, message names the remedy (as BouncyCastle today) |
| Glue compiled, library missing or wrong ABI | same `Configuration` failure, decided on first use and cached |
| Linux, no test trust anchors | `Configuration`, before any socket (as #934) |
| Linux, test trust anchors registered (test and harness builds only) | allowed |
| Another platform with no verifier registered | the handshake fails with `NoVerifier` |
| An undefined `TlsBackend` value | throws; never treated as `Auto` |
| `Auto` in v1.2 | SslStream, unchanged |

`DllNotFoundException` and `EntryPointNotFoundException` are recognised by `IsPlatformTlsException`
only on the SslStream path (its diagnostics and its `PlatformCapability` classification); the
native provider classifies its own failures and never lets one become a retryable `IOException`.

**`Auto` selecting Native (D5)** changes the verification oracle for existing users from UnityTls
to crypt32, SecTrust or the Android trust manager, and turns on HTTP/2. It ships in a minor
release, never a patch, and keeps the rule that a failed handshake is never retried on another
provider in either direction (#34, #110). Its gate is a named list of rows recorded in 26.6 with
the Native backend on each shipped platform: a public chain accepted; an untrusted root, an
expired certificate and a wrong host rejected.

Revision 2 named #33, #239 and #447 as that gate. That was wrong: #33 and #239 were closed on
2026-12-12 and #447 is a handshake stall on the iOS simulator. What the issue records show for the
existing verifiers: Android rows on a physical arm64 phone (2026-11-08) and iOS rows on the
simulator, all on Unity 2021.3.45f2 or Unity 6, with BouncyCastle. No physical-iOS verifier row
was found in the comments read. `TlsBackend.cs`, `TlsProviderSelector.cs` and `platform.md` still
say the mobile and macOS verifiers are not device-validated.

On Android the verifier delegate is installed at module registration and again on the handshake
path, and installation throws if another verifier holds the slot; the JNI trust manager is created
on first use. `Auto` needs "has a verifier" settled before it selects Native.

## 5. Replacing BouncyCastle

Releases v1.0.0, v1.0.1, v1.1.0 and v1.1.1 (and the pre-release v1.0.0-pre.2) ship
`TlsBackend.BouncyCastle`, so removing it is a breaking change.

| Stage | Release | Change |
| --- | --- | --- |
| 1 | v1.2 | Native backend ships opt-in next to BouncyCastle. |
| 2 | a later minor release | After device validation passes: documentation recommends Native for HTTP/2; `Auto` may select it (D5); `TlsBackend.BouncyCastle` becomes `[Obsolete]` (new warnings, so not in a patch). |
| 3 | v2.0 | BouncyCastle removed. |

Deleting the glue folder also deletes `AndroidTrustManagerVerifier` and the leaf checks in
`TurboTlsAuthentication`, so D9 and the native equivalents of 4.3 must have landed first.

Removed in stage 3, by area (a case-insensitive search finds references in each):

- **Runtime:** `Runtime/Transport/BouncyCastle/` (glue and `Lib/`), `TURBOHTTP_BOUNCYCASTLE`, its
  `link.xml` and `AlwaysLinkAssembly`, `IsBouncyCastleAvailable` (selector and the public summary
  field), `LinuxUnsupportedDetail`, the BouncyCastle half of `ProbeCapabilities`, the XML docs
  that name it (`ITlsProvider`, `TlsResult`, `TlsFailureCategory`, `TlsBackend`,
  `UHttpClientOptions`), the Transport `InternalsVisibleTo`, `Editor/TurboHttpLinkerProcessor.cs`,
  the comment in the `Plugins/iOS` bridge.
- **Tests:** the BouncyCastle fixtures in `Tests/Runtime`, the pins in `Tests/Editor`.
- **Tooling:** `Tools~/ci` (`check_repo.py` tables, `check.sh`, `api_baseline.py` and the
  baseline, `check_unity_modules.py`, `shadow_build.py` variants, and their own tests),
  `Tools~/unit-tests`, `Tools~/tls-interop`, `Tools~/h2-interop`, `Tools~/test-certs`,
  `Tools~/unity` (`run-tests.sh`, `run-device-tests.sh`, `build-player.sh`, the player smoke and
  test-player scripts), `Tools~/agent-tools`, `.editorconfig`, `.githooks/pre-commit`, the
  workflows and the CodeQL exclusion.
- **Documentation and agent files:** `Third-Party Notices.md`, `README.md`, `CHANGELOG.md` (new
  entry only), `Documentation~/`, the vendored-code rules in `CLAUDE.md` and `architecture.md`,
  `platform.md`, `testing.md`, `tooling.md`, `.claude/skills`, `.lanewright`.

The enum value 2 stays reserved and throws, so a stored `(TlsBackend)2` never becomes `Auto`.
`fatal10110/bc-csharp` can then be archived.

**What is lost:** HTTP/2 on every platform without a native binary (section 4.5: Linux, tvOS,
visionOS, UWP, consoles, and any Android ABI or Windows architecture left out of D7), and servers
with RSASSA-PSS certificate keys (4.4). Those platforms use SslStream and HTTP/1.1. This is the
main cost of full replacement.

## 6. Work breakdown

Each step becomes one issue after approval (#429 acceptance criterion 2).

**26.0, the spike (the only step proposed for approval).** It needs resources that PR CI and
agent sessions do not have: a Mac with Xcode, a licensed Unity 2022.3 editor with iOS and Android
build support, one arm64 iPhone and one arm64 Android phone. The owner or a host-editor run does
it.

- *Spike shim:* the full 4.2 API including `th_tls_check_path`, TLS 1.2 and 1.3, the 4.4 policy
  applied. A shim on AWS-LC defaults would negotiate hybrid groups and other suites and would not
  be comparable with the #428 rows; a shim with only handshake, read and write would understate
  the size.
- *Measurements:* #428 itself; binary size for Android arm64, iOS arm64, Windows x64 and macOS
  universal, with and without `OPENSSL_SMALL`, for `TLS_method` and `TLS_with_buffers_method`;
  handshake time and throughput against the #428 rows. Each row records the negotiated version,
  suite and group. Handshake time is reported with and without the platform-verifier call, and
  the first handshake (library initialisation) separately.
- *Pass or fail rows, beside the budgets:*
  1. Verification pause, verdict and continue (4.3) through P/Invoke under IL2CPP on both phones.
  2. A Unity export that links for an iOS device and for each simulator architecture D7 will
     support, with the slice-selection mechanism named.
  3. A static link next to a second OpenSSL copy.
  4. Dispose during an abandoned handshake without a crash (4.6); `SafeHandle` or `IntPtr`.
- *Exit:* the owner sets size, handshake and throughput budgets on #429 **before** the spike; the
  result is pass or fail against them and against rows 1–4. D1, D3 and D7 are decided from it.

| Step | Content | Exit criterion |
| --- | --- | --- |
| 26.1 | Shim C API and build: CMake, pinned AWS-LC, prefixed symbols, policy of 4.3–4.4 in C, BIO sizes, 16 KB alignment, CI build matrix, checksums, notices. A command-line adapter over `th_tls_*` for the protocol test runner (section 7). | Two CI builds of the same commit give identical checksums per platform, or the differing inputs are listed. Shared libraries export only `th_tls_*`; static archives contain no unprefixed AWS-LC global symbol. `readelf` shows 16 KB alignment for the Android libraries. |
| 26.2 | Packaging and tooling skeleton, before any provider code: `TlsBackend.Native`, registry size and `SlotOf` (needed to register anything), asmdef, importer metas (generated by a licensed Editor, `tooling.md`), defines per D3, plugin gate, `link.xml`, the `check_repo.py`, `shadow_build.py` and pin-test changes of 4.1 and 4.5, the per-platform table of 4.5, D9 and D11. | `check.sh --full` passes with an empty provider that fails every handshake. Host-editor run: the EditMode pins pass, and one player build per platform contains the library with the define and neither glue nor library without it. |
| 26.3 | Provider, stream and certificate verification **together** (no handshake succeeds before the verdict path exists): the remaining selector and capability edits of 4.1, the Linux test-anchor exception, `NativeTlsProvider`, `NativeTlsStream`, sections 4.3, 4.4, 4.6. Alert classification moves from the BouncyCastle glue to shared `Transport/Tls`. The step that brings `libturbohttp_tls.so` to the `unit`, `tls-interop` and `h2-interop` jobs. | Loopback handshake with ALPN `h2` on the unit-test runner, plus every verdict-plumbing test of section 7 passing, TLS 1.2 and 1.3. |
| 26.4 | Remaining tests of section 7, `tls-interop` and `h2-interop` rows, WebSocket, CONNECT tunnel `h2` (22c), allocation gate for the record path, shim fuzzing, connection-reuse comparison. | Every BouncyCastle fixture has a Native twin or a shared parametrized fixture. |
| 26.5 | Documentation; player builds with and without the backend, run on the host editor (PR CI has no Unity licence, #188). | Build logs recorded; a player without the backend contains neither the glue nor the library. |
| 26.6 | Device and player validation (`needs-device-validation`), one row per shipped target of D7: Android arm64 IL2CPP, iOS arm64 device, each supported iOS simulator architecture, Windows x64 and macOS players. Stripping High, ALPN `h2`, the certificate rows of 4.7 on the real platform verifiers, the SAN vectors on Android, suspend/resume on mobile. | Every row **passes** and is recorded in the journal; a failing row blocks 26.7 for that platform. |
| 26.7 | `Auto` policy (D5), in a minor release. | The 4.7 gate rows of 26.6 pass on every platform where `Auto` would select Native; selector tests. |
| 26.8 | `[Obsolete]` on `TlsBackend.BouncyCastle`; migration guide. | Release notes of that minor release. |
| 26.9 | Remove BouncyCastle (v2.0), section 5 list. | Shadow build and CI without BouncyCastle. |

26.1–26.3 are sequential. 26.4 and 26.5 can run in parallel after 26.3. 26.6 needs devices.

## 7. Verification

**The test peer.** The repository's loopback TLS server is an `SslStream` server pinned to TLS 1.2
(`BouncyCastleLoopbackServer`), so it cannot produce the TLS 1.3 cases or a misbehaving peer.
AWS-LC ships BoringSSL's protocol test runner (`ssl/test/runner`, Go; `ssl/test/PORTING.md`
describes integrating other stacks), whose `ProtocolBugs` include an invalid ServerKeyExchange or
CertificateVerify signature and a HelloRequest before application data. 26.1 adds an adapter over
`th_tls_*` so that suite runs against the shim on Linux in CI. Whether the runner's other cases
fit the shim's narrow API was not checked.

Existing fixtures that get Native rows: `TlsNegativeSuiteTests` (self-signed, untrusted root,
expired, not yet valid, wrong host, CN-only with and without SAN, IP host without an iPAddress
entry, missing intermediate, TLD wildcard, server below TLS 1.2), the wrong-EKU test in
`BouncyCastleChainValidationTests` and the overlong-chain test in `ServerCertificateVerifierTests`.

New cases this design needs:

- **Verdict plumbing:** an invalid verdict fails the handshake; an unknown verdict value is
  invalid; a chain-digest mismatch is invalid; a verdict before the chain was exported, set twice
  or set outside the paused state is refused; "done" is never reported without an ok verdict (test
  build); no verdict means no application data in either direction; a bridge timeout or exception
  rejects; cancel and dispose while paused.
- **Proof of possession:** a valid chain with a wrong CertificateVerify (TLS 1.3) and with a wrong
  ServerKeyExchange signature (TLS 1.2) fails, although the verdict was ok.
- **Algorithms and versions:** SHA-1 handshake signature; SHA-1 or RSA-1024 on the path; a TLS 1.1
  server; the TLS 1.3 downgrade sentinel.
- **Names and usage:** NUL inside a dNSName; malformed or duplicate SAN; a SAN holding only an
  rfc822Name or URI equal to the host; an empty EKU; a malformed EKU.
- **Limits:** an oversized Certificate message; a chain of eleven certificates; a NewSessionTicket
  flood.
- **ClientHello capture:** versions, the nine suites and their order, groups, signature
  algorithms, ALPN present, no SNI for IP literals, A-label SNI, and no `session_ticket`,
  `pre_shared_key` or `early_data` extension.
- **Stream:** FIN at a record boundary, mid-record and during the handshake; `close_notify`
  followed by more data; HelloRequest; a KeyUpdate flood; data after the response in a later
  record (#1173); a stalled write and its retry.
- **Selection:** every row of the 4.7 table; `Auto` never switches provider after a failure.
- **Shim:** fuzzing of `th_tls_feed` with a sanitizer build; an export-table check that no
  trust-injection symbol exists.
- **Public bad-certificate hosts** (`[Category("ExternalNetwork")]`, host editor and 26.6): Native
  rejects each. This replaces revision 2's "no chain accepted by Native that SslStream rejects",
  which could not run: SslStream cannot trust a test root, and the two backends use different
  oracles. The platform verifier is the oracle, not SslStream.

**What each environment proves.** Linux CI proves the shim, the verdict plumbing, the leaf export,
the managed leaf checks and `X509Chain` with test anchors. It proves no production path builder,
no platform host policy and no real root store. On the Windows and macOS host editor the
production verifier runs with the test anchors as its only roots, so the real trust store is
covered only by the external-network rows there and by 26.6. Not verifiable from the Editor: ALPN
on devices, IL2CPP marshalling, Stripping High, the iOS static link, Android page alignment.

## 8. Risks

| Risk | Mitigation |
| --- | --- |
| A mistake in the shim's verify mode or verdict state accepts an unverified certificate. | Fixed in C, the `authenticated` flag of 4.3, verdict-plumbing tests against a hostile peer, no default of "ok". |
| A handshake path that skips the verify callback becomes reachable later (resumption). | The `authenticated` flag and `SSL_CTX_set_reverify_on_resume`; a test that "done" needs an ok verdict. |
| An AWS-LC version bump changes behaviour the shim depends on (seen for end of stream). | Whitelist rules instead of error-shape matching (4.6); the runner suite and section 7 run on every bump. |
| Binary size is unknown and may exceed what BouncyCastle costs after stripping. | 26.0 measures the full shim against budgets set beforehand; Mbed TLS is the second candidate. |
| The iOS simulator cannot be supported on every 2022.3 patch or architecture. | 26.0 row 2 and D7 decide before any packaging work. |
| The project becomes a distributor of native crypto and must react to AWS-LC advisories. | CI-only builds, pinned versions, documented patch process (D12). |
| Symbol clashes with other native SDKs on iOS. | Mandatory prefixing, checked with `nm` and a link against a second OpenSSL copy (26.0, 26.1). |
| A larger ClientHello with ML-KEM fails behind some middleboxes. | Not verified. D8 keeps the hybrid group off until 26.4 has data from `[Category("ExternalNetwork")]` rows. |
| Windows arm64 and Android arm32 are in AWS-LC's lower support tier; Android x86_64 and an x86_64 iOS simulator are not listed. | D7 decides per target; anything shipped gets its own 26.6 row. |
| App-store export or encryption declarations may change when a native crypto library is bundled. | Not verified. The owner checks before the first release with binaries. |
| Two opt-in TLS backends during stages 1–2 double the test matrix. | Shared parametrized fixtures (26.4); stage 3 ends it. |

## 9. Owner decisions

| | Decision | Recommendation |
| --- | --- | --- |
| D0 | What is approved now | Only the 26.0 spike, its budgets and the resources it needs (section 6). Everything else is decided with its results. |
| D1 | Library | AWS-LC (not liboqs, section 2), confirmed or replaced after 26.0 in the order of 3.1. |
| D2 | Replacement path | Staged (section 5); removal in v2.0. |
| D3 | Where binaries live | Decide after 26.0 from the sizes and the tooling costs listed in 4.5. |
| D4 | TLS versions | 1.3 and 1.2 (ECDHE + AEAD). |
| D5 | `Auto` | Explicit only in v1.2. `Auto` may pick Native in a later minor release, per platform, only after the 4.7 gate rows pass there. |
| D6 | Linux | Native unavailable on Linux in the first release, except with test trust anchors. |
| D7 | First binary matrix | Windows x64, macOS universal, iOS arm64 device, Android arm64-v8a; Linux x64 for tests only. iOS simulator architectures and the minimum Unity 2022.3 patch are decided from 26.0 row 2. Others on demand. |
| D8 | Post-quantum key share | Off in the first release; offer `X25519MLKEM768` once 26.4 shows no interop failures. |
| D9 | Home of the Android verifier | A new internal engine-referencing assembly shared by both backends (4.3). |
| D10 | Differences from BouncyCastle | Reproduce the RSA size and exponent, curve and hash bounds in the shim. Accept: renegotiation ends the connection; no RSASSA-PSS certificate keys. Decide the suite order (ChaCha20 or AES-GCM first) from 26.0. State whether the ASN.1 depth bound is reproduced or left to AWS-LC's parser. |
| D11 | #937 | Change its condition to "BouncyCastle or Native" before it is implemented in v1.1. |
| D12 | Maintenance obligation | Accept that every AWS-LC security release needs a rebuild and a patch release of this package. |

## 10. Not measured or not verified

- Performance of BouncyCastle on IL2CPP arm64 (#428 has no results) and of AWS-LC in Unity.
- Binary size of AWS-LC plus shim on any platform, and the size difference between the two
  `SSL_METHOD`s.
- SafeHandle and `ref byte` marshalling under IL2CPP; any Unity Editor or player build of this
  design.
- ld64 behaviour for duplicate hidden symbols (tested with GNU ld only); Android NDK C++ runtime
  linkage.
- How Unity 2022.3 selects between a device and a simulator static library, whether both arm64
  slices can be delivered without `.xcframework`, and whether 2022.3.62f3 builds an arm64
  simulator player (the Unity sources and the repository script disagree).
- Whether Unity 2022.3 ignores a native plug-in's importer define constraints as 2021.3 does.
- Whether Unity compiles shim `.c` sources placed under `Plugins/` into a conflicting duplicate
  (reasoned from the plug-in file-type list, not built).
- Whether a UPM Git URL install fetches the repository's full history.
- The platform-TLS API claims in #429 option 2.
- Mbed TLS size, TLS 1.3 feature set and post-quantum support; the rustls-ffi licence.
- Which CA paths Linux distributions other than Ubuntu use. What Unity's SslStream trusts on Ubuntu is recorded in
  `Development~/docs/agents/platform.md` (#1970).
- Middlebox behaviour with the larger ClientHello.
- Export-compliance consequences of bundling native crypto.
- AWS-LC behaviour was read from `main` (5.19.0), not from the tag that will be pinned; nothing was
  built or run. Not read: whether AWS-LC's X.509 parser rejects duplicate extensions at parse
  time, and whether the protocol test runner's cases fit the shim's API.
- Behaviour of crypt32, SecTrust and the Android trust manager themselves (only the glue was read).
- Whether the existing platform verifiers were run on a physical iOS device (4.7).
- `Development~/docs/agents/project-status.md` says no release tag is cut; the remote has five.
  `Tools~/unity/build-ios-test-player.sh` may be stale about the simulator architecture. Both
  need a correction outside this phase.

## 11. Sources

- Best HTTP changelog (3.2.0): https://bestdocshub.pages.dev/HTTP/changelog/
- Best HTTP TLS handlers: https://bestdocshub.pages.dev/HTTP/intermediate-topics/tls-handlers/
- Best HTTP third-party notices (AWS-LC 5.11.0): https://bestdocshub.pages.dev/HTTP/third-party-notices/
- liboqs README: https://github.com/open-quantum-safe/liboqs/blob/main/README.md
- oqs-provider README: https://github.com/open-quantum-safe/oqs-provider/blob/main/README.md
- AWS-LC README, LICENSE, BUILDING.md, `crypto/fipsmodule/PQREADME.md`: https://github.com/aws/aws-lc
- AWS-LC headers `include/openssl/ssl.h`, `bio.h`, `base.h`, `x509.h`: https://github.com/aws/aws-lc/tree/main/include/openssl
- AWS-LC sources read for sections 4.2–4.6: `ssl/handshake.cc` (verify mode, callback, message size cap), `ssl/handshake_client.cc` and `ssl/tls13_client.cc` (where the callback runs and where it is skipped, tickets), `ssl/tls13_both.cc` (KeyUpdate), `ssl/extensions.cc` (default groups and signature algorithms, key shares, ticket extension), `ssl/ssl_versions.cc` (default floor), `ssl/s3_pkt.cc` (write retry), `ssl/ssl_buffer.cc` at `main`, v5.11.0 and v5.0.0 (EOF), `ssl/ssl_lib.cc` (SNI, cipher-suite calls), `ssl/internal.h` (session cache and renegotiation defaults), `crypto/bio/pair.c` (size, EOF), `crypto/x509/x509_def.c`, `by_file.c` and `by_dir.c` (trust paths and environment), `crypto/x509/algorithm.c` (digests), `crypto/x509/v3_utl.c` (CN fallback), `ssl/ssl_x509.cc` (purpose), `ssl/test/runner/common.go` and `ssl/test/PORTING.md` (test runner)
- BoringSSL README and LICENSE: https://github.com/google/boringssl
- OpenSSL 3.5 NEWS: https://github.com/openssl/openssl/blob/openssl-3.5/NEWS.md
- Mbed TLS README (licence): https://github.com/Mbed-TLS/mbedtls/blob/development/README.md
- wolfSSL LICENSING: https://github.com/wolfSSL/wolfssl/blob/master/LICENSING
- rustls-ffi README: https://github.com/rustls/rustls-ffi/blob/main/README.md
- IANA TLS Supported Groups (4588 X25519MLKEM768, RFC 10024): https://www.iana.org/assignments/tls-parameters/tls-parameters.xhtml#tls-parameters-8
- Android 16 KB page sizes: https://developer.android.com/guide/practices/page-sizes
- Unity 2022.3 manual, native plug-ins (iOS static linking, `__Internal`): https://docs.unity3d.com/2022.3/Documentation/Manual/NativePlugins.html
- Unity 2022.3 manual, plug-in inspector (file types, "cannot be unloaded"): https://docs.unity3d.com/2022.3/Documentation/Manual/PluginInspector.html
- Unity 2022.3 manual, iOS Player settings (simulator architecture): https://docs.unity3d.com/2022.3/Documentation/Manual/class-PlayerSettingsiOS.html
- Unity 2022.3 manual, Git dependencies (no Git dependencies between packages, Git LFS): https://docs.unity3d.com/2022.3/Documentation/Manual/upm-git.html
- Unity 2022.3.54f1 release notes (Arm64 Simulator plug-in option): https://unity.com/releases/editor/whats-new/2022.3.54f1
- Unity 6000.0.0f1 release notes (`.xcframework` plug-ins): https://unity.com/releases/editor/whats-new/6000.0.0f1
- Unity 2022.3 manual, scripting restrictions (`MonoPInvokeCallback`, `MarshalAs`): https://docs.unity3d.com/2022.3/Documentation/Manual/ScriptingRestrictions.html
- Unity 2022.3 manual, assembly definitions (`versionDefines`, define constraints): https://docs.unity3d.com/2022.3/Documentation/Manual/ScriptCompilationAssemblyDefinitionFiles.html
- Issue records for the existing verifiers: comments on #99, #239 and #33 (read 2026-12-24)

## 12. Review record

Each revision was reviewed by three independent reviewers (Unity infrastructure, TLS and security,
and a fact-check of every cited claim), and each finding was re-checked against the code or the
source before the next revision. No finding of either round was rejected as wrong.

**Round 1 (revision 1 to 2)**

- **Security:** the verify mode is specified; two dropped checks and the key and hash bounds are
  restored; AWS-LC defaults that are weaker than today's policy are overridden (4.4); the Linux
  recommendation changed from "AWS-LC verifier with the system bundle" to "unavailable";
  truncation and write retry (4.6) and error capture (4.2) are designed.
- **Infrastructure:** the assembly is not engine-free; the selector, capability and tooling edits
  are listed (4.1); the Android verifier's home is a decision (D9); symbol prefixing is mandatory
  (4.2); packaging precedes the provider and verification is not a later step (6).
- **Facts corrected:** source size (5.1 MB, not 9.7 MB), release tags (five, not three), the rows
  of the negative suite, the wolfSSL licence wording, the Android 16 KB scope, and the unsupported
  claim about why Best HTTP kept BouncyCastle.

**Round 2 (revision 2 to 3).** The AWS-LC behaviour stated in revision 2 held against the source.
The errors were in what revision 2 said about this repository and Unity, and in gaps it left:

- **Affecting D0:** the iOS simulator slice was called mandatory without a design, and for the
  wrong set of architectures (4.5); the spike's pass rule covered only size and speed, used an
  undefined "minimal shim" and AWS-LC defaults, built no Windows or macOS binary and named no
  resources (26.0).
- **Security:** the verdict's digest binding protected nothing and there was no positive
  "authenticated" state; the paths where AWS-LC skips the callback are now listed (4.3); the leaf
  export is specified, with Android as the only host-name check; EKU semantics corrected; session
  tickets are switched off explicitly rather than assumed (4.4); the end-of-stream rule no longer
  depends on one AWS-LC version (4.6); signature-algorithm "parity" was not exact; the
  differential test could not run and section 7 named no hostile peer.
- **Infrastructure:** the claim that the existing `native` check works for the in-package option
  was wrong; the `TurboHTTP.Unity` hook for D9 is not implementable; #937 conflicts with a
  Native-only build (D11); 26.2 needed edits assigned to 26.3; 26.6 did not cover every shipped
  target; the static-library exit criterion of 26.1 could not hold; the context is created in C
  on first use, not at registration; the stage 3 list was incomplete.
- **Facts corrected:** the `Auto` gate cited closed or unrelated issues (4.7); the Android
  verifier is registered at startup, not lazily; the BoringSSL licence is Apache-2.0; three
  different fallback orders are now one (3.1); "additive until 26.9" (header); two items listed as
  unverified are now verified (Git dependencies between packages, plug-in unloading).
