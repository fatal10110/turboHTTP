# 2026-11: Phase 9 device matrix (#99)

The one record #99 asks for: every matrix row with PASS, FAIL, N/A or OPEN (not run, with the issue that owns
it). The run details are in the linked records and #99 comments; this file only collects them. All runs used
Unity 2021.3.45f2 unless noted.

## Devices and configurations

| Id | Target | Device | OS | Backend | Stripping | Record |
| --- | --- | --- | --- | --- | --- | --- |
| iOS-H | iOS arm64 | iPhone 13 Pro Max (iPhone14,3) | iOS 27.0.1 | IL2CPP | High | `2026-11-ios-device-run.md` (2026-11-22/23) |
| iOS-L | iOS arm64 | same | same | IL2CPP | Low | same |
| iOS-sim | iOS simulator x86_64 (Rosetta) | iPhone 17 Pro sim | iOS 26.4 | IL2CPP | High | same; earlier 2021.3 and Unity 6 sim rows on #99 |
| And-H | Android arm64 | OnePlus 7 (GM1903) | Android 12 / API 31 | IL2CPP | High | `2026-11-android-device-run.md`, #99 comments 2026-11-08/09; full-suite rerun 2026-11-28 (`2026-11-unity-host-run.md`) |
| And-L | Android arm64 | same | same | IL2CPP | Low | `2026-11-unity-host-run.md` (2026-11-28, main da42982) |
| And-emu | Android x86_64 emulator | AVD `default;x86_64` images on a Ryzen 7 5800X host | Android 6.0 / API 23, Android 13 / API 33 | IL2CPP | High | `2026-11-android-emulator-matrix.md`, #99 comments |
| mac | macOS arm64 standalone + Editor | Apple M2 | macOS 26.7.1 | Mono, IL2CPP | Disabled (Mono), High (IL2CPP; Mono High in #450) | `2026-11-macos-sectrust-validation.md`, `2026-11-ios-device-run.md` |
| win | Windows x86_64 standalone | Windows host editor driven from WSL2 | Windows version not recorded in the run record | Mono (IL2CPP: #1225) | Disabled | `2026-11-host-run-win64-standalone.md` |
| linux | Linux x86_64 standalone (WSL2) | WSL2 on the Windows host | WSL2 distribution not recorded in #411/#436 | Mono | Disabled | #411, #436 |

## Scenarios

| Scenario (#99) | iOS device | Android device | Emulator / simulator / standalone |
| --- | --- | --- | --- |
| Transport + WebSocket transport auto-registration (#1) | PASS: test player `DefaultTransportRegistrationTests` 9/9, `TransportBootstrapTests` (iOS-H, iOS-L). The iOS player smoke does not exist (`build-player.sh` has no iOS target). | PASS: player smoke, both builds (And-H) | PASS (all full suites) |
| link.xml / linker preservation (#8) | PASS at Stripping High in the test player (full suite incl. OAuth, JSON, coroutine bridges). Smoke not available on iOS. | PASS: smoke with and without `TURBOHTTP_BOUNCYCASTLE`, `ManagedStripped` checked (#258) | PASS: Mono High macOS ExternalNetwork after #453 |
| SslStream ALPN; Auto never falls back to unvalidated BouncyCastle (#34) | PASS: SslStream `reported=False negotiated=none` (HTTP/1.1); `HttpClient_Auto_SelectsCorrectProvider` passed | PASS (same lines, And-H) | PASS (sim, emulators) |
| BouncyCastle HTTP/2 (ALPN h2) (#36, #103) | PASS: `negotiated=h2`, `BouncyCastleProviderTests` 7/7. Through CONNECT: v1.1 (#103, default off) | PASS: h2, smoke `tls-bouncycastle` h2 | PASS: HTTP/2 rows over h2 on the API 33 emulator (#1210) |
| HTTP/1.1 and HTTP/2 against real servers | PASS: public hosts (Google, badssl.com, DigiCert, Amazon) on 3 backends, ExternalNetwork 41 passed / 0 failed | PASS: ExternalNetwork 38/0 | PASS: macOS players, emulators |
| Expect: 100-continue concurrent read/write, both TLS providers | PASS: `RawSocketTransportExpect417RetryTests` 12/12, `UHttpRequestExpectContinueTests`, BouncyCastle duplex/backlog suites (full suite) | PASS (full suite) | PASS |
| iOS ATS / Android cleartext and network security config | PASS for the cleartext policy (`CleartextTrafficPolicyTests` 17/17, `RawSocketTransportCleartextTests`, `WebSocketCleartextPolicyTests`). ATS itself does not apply to raw sockets (PlatformNotes). | PASS (`AndroidCleartextPolicyRootTests`, NetworkSecurityPolicy JNI) | N/A |
| IPv6-only network (NAT64) | OPEN: not verified in v1.0, owner decision 2026-11-23; #1283 (v1.1), test ready | OPEN: #1283 | N/A (Editor cannot prove it) |
| Network switch Wi-Fi to LTE, airplane mode | PASS: `DeviceNetworkChangeTests` (iOS-H). HTTP/2 recovery is slow (18.5 s / 26.3 s), tracked as #717 | PARTIAL (2026-12-12, `2026-12-android-phone-run.md`): Wi-Fi off/on and Airplane Mode on/off passed with a local test variant. OPEN: Wi-Fi to cellular (the phone has no mobile service, #1284) | N/A |
| App suspend/resume: WebSocket keep-alive deadlines | PASS: `DeviceSuspendResumeTests` 5/5 launches, real process freezes (#1132). The connection is in memory (`InMemoryWebSocketPeer`): no socket, TLS or HTTP/2 | PASS on the API 33 emulator: `--suspend` smoke with a root freeze (10 s frozen, `max-ping-gap=11.5s`, `resume-signal=yes`; 2026-11-23 and 2026-11-28). PASS on the phone through the test player (2026-12-12): `DeviceSuspendResumeTests`, 5 freezes with `run-as kill -STOP`, 3 with a Ping outstanding. The smoke's `--suspend` row still has no freeze method on this phone (smoke APK not debuggable, no root, cached-apps freezer off) | N/A: the iOS simulator does not freeze a backgrounded app |
| App suspend/resume with real sockets: HTTP/2 PING liveness, pooled reuse, wss | PASS: `DeviceRealSocketSuspendResumeTests` (iOS-H, 2026-11-24): 4 suspensions of 30 s, each freezing the process past the 1 s / 2 s keep-alive deadlines (longest 28.8 s). Each cycle held an h2 download (BouncyCastle, dl.google.com) open across the freeze, so its liveness PINGs were armed; after every resume it delivered 4 MiB more (about 3.6 s). The first GET on the idle pooled h2 connection to www.google.com (still pooled at every resume), sent after its reuse PING, returned 200 in 194-257 ms. The wss connection (echo.websocket.org) echoed. 0 failures, retries or reconnects (#1289) | PASS (2026-12-12, two runs of 4 freezes of 30 s): pooled GET 8/8 without retry, wss echoed or closed and reconnected, no hang. The held h2 download failed fast in 6 of 8 cycles (`2026-12-android-phone-run.md`) | N/A |
| WebSocket (ws/wss, permessage-deflate), background/foreground | PASS: WebSocket suites incl. `WebSocketBouncyCastleTlsTests`, deflate suites. Background/foreground: keep-alive deadlines in memory (#1132) and a real wss socket across four 30 s freezes (#1289). permessage-deflate IL2CPP rows beyond the suite: v1.1 (#104) | PASS (full suite) | PASS |
| SAEA and PollSelect socket modes | PASS: channel suites, `SaeaShutdownOrderTests` 6/6; SAEA Loop384 200×3 on the sim (#1184) | PASS: 34/34 socket-mode filter (#410, #415); `Loop384` NetworkStream and SAEA 200/200 in 3 launches (2026-12-12) | PASS |
| Texture/Audio handlers, MainThreadDispatcher | PASS: handler suites, `UnityReliabilitySuiteTests`, `UnityStressSuiteTests`, `UnityPerformanceBudgetTests` | PASS (full suite) | PASS |
| Allocation/latency benchmarks on device (22a.6) | N/A on 2021.3 iOS: the allocation counter kills the player (#414); the gates skip | FAIL on arm64 budgets, documented for GA (#323, #416) | PASS on the API 33 emulator (0 B/read) |

## Device confirmations owed to other issues

| Issue | iOS | Android |
| --- | --- | --- |
| #1 auto-registration at Stripping High | PASS (test player) | PASS (smoke) |
| #8 IL2CPP smoke with the merged link.xml | PASS in the test player; smoke N/A on iOS | PASS |
| #34 Auto never falls back to BouncyCastle | PASS | PASS |
| #89 APK from a clean project (ARM64) | N/A | PASS (ARM64; ARMv7 #1257) |
| #21 HTTP/2 cancellation stress, IL2CPP ARM64 | PASS: `Http2ConnectionTests` 233/233, `StressTests` 19/19 | PASS (full suite) |
| #36 BouncyCastle concurrent read/write, Expect timeout | PASS (full suite: BouncyCastle duplex/backlog, Expect suites) | PASS |
| #67 OAuth refresh at Stripping High | PASS: `OAuth*` suites | PASS |
| #95 `GetJsonCoroutine<T>` class and struct at High | PASS: coroutine JSON bridge suites | PASS |
| #141 re-vendored BouncyCastle handshakes; AES-GCM/ChaCha20 throughput on Android | PASS (handshakes on iOS-H and iOS-L) | handshakes PASS; throughput recorded 2026-12-12: AES-128-GCM 16.8, AES-256-GCM 15.0, ChaCha20-Poly1305 71.9 MiB/s (`2026-12-android-phone-run.md`) |
| #633 stalled HTTP/1.1 upload ends at the request timeout (`RawSocketTransport_UploadBlockedByPeerNotReading_RequestTimeoutIsTimeout`) | PASS (iOS-H, iOS-L, 2026-11-23) | PASS (And-H, full suite 2026-11-28, main da42982) |
| #162 header, CONNECT and HTTP/2 preface reads honour cancellation (`RawSocketTransportCancellationTests`) | PASS (iPhone full suite, 2026-11-24) | PASS (full suites, 2026-11-28) |
| #344 BouncyCastle handshake bound and `WebSocketBouncyCastleTlsTests` | PASS (iPhone full suite, 2026-11-24), and the simulator | PASS (full suites, 2026-11-28) |
| #821 first-byte bound on retries (`RetrySlowFirstByteTests`, `RetryLeaseFirstByteWatchdogTests`) | PASS (iPhone full suite, 2026-11-24) | PASS (full suites, 2026-11-28) |
| #846 cancellation close order (`SocketCancelCloseSequenceTests`) | PASS (iPhone full suite, 2026-11-24) | PASS (full suites, 2026-11-28) |
| #1290 refused connect classified with raw errno (`RefusingLoopbackPortTests.Connect_IsRefused`) | PASS (iPhone full suite, 2026-11-24) | PASS (full suites, 2026-11-28) |

## Minimum devices
- iOS ARM64 at Stripping Low and High: PASS (iOS-L, iOS-H). The only full-suite failure in both, #1251, was a test defect, since replaced by #1264.
- Oldest supported iOS: OPEN, not verified in v1.0 (owner decision 2026-11-24; #1302, v1.1). Only current iOS ran (iOS 27.0.1 device, iOS 26.4 simulator). Xcode 26.4 offers no older simulator runtime for download.
- Android ARM64 at Stripping Low and High: PASS (And-L, And-H; 2026-11-28 full suites on main da42982, 3775/3798 passed, 0 failed each).

## Certification matrix (#105)
`platform_matrix.py`, run on the full-suite results of 2026-11-24 (main 00bff45 with #1288, plus the #1289 branch):

| Cell | Row | Result |
| --- | --- | --- |
| ios-il2cpp | iPhone 13 Pro Max, iOS 27.0.1, arm64, IL2CPP, Stripping High | **pass**: 3798 tests, 3761 passed, 0 failed, 37 skipped (32 counted against baseline 35; 5 not-selected `[Explicit]`); certification suites and budgets pass |
| standalone-macos | macOS IL2CPP player, Apple M2, macOS 26.7.1, arm64, Stripping High | **pass**: 3798 tests, 3778 passed, 0 failed, 20 skipped (15 counted, baseline 15) |
| standalone-macos | macOS Mono player, same host, Stripping Disabled | **pass**: 3798 tests, 3785 passed, 0 failed, 13 skipped (8 counted) |

- **History:** the 2026-11-23 runs (main 86bf65f) had one failure in each row, `RefusingLoopbackPortTests.Connect_IsRefused` (#1286, a test-helper defect on Darwin, fixed by #1288). The 2026-11-22 iPhone rows (High and Low, main 0065546) failed only on #1251, a test later replaced by #1264.
- Stripping Low on the iPhone ran on 2026-11-22 (main 0065546) and was not rerun here.

Android cells from the 2026-11-28 runs (main da42982, `2026-11-unity-host-run.md`):

| Cell | Row | Result |
| --- | --- | --- |
| android-il2cpp-arm64 | OnePlus 7, Android 12 / API 31, IL2CPP, Stripping High | **pass**: 3798 tests, 3775 passed, 0 failed, 23 skipped (18 counted, baseline 18) |
| android-il2cpp-arm64 | same, Stripping Low | **pass**: 3798 tests, 3775 passed, 0 failed, 23 skipped (18 counted) |
| android-il2cpp-x86_64-emulator | API 23, 26, 29, 33, 36, Stripping High (second round) | **pass**: 3775/3798 each, 0 failed. The first round that day failed 2 tests each on API 29 and 36 (#1305-#1308) |

## Failures and their issues
Every FAIL above has an issue: #323 / #416 (arm64 allocation budgets, documented for GA). #1286 (test helper) was
fixed by #1288; the 2026-11-24 reruns pass. Runtime finding from the same runs: IL2CPP on Darwin reports raw errno values in
`SocketException.SocketErrorCode` (#1287, v1.1, together with NAT64 #1283). The slow HTTP/2 recovery
after a network change is a PASS with a known limitation, #717.

## Sign-off for 1.0.0 (#99)
Owner decision 2026-12-12: 1.0.0 ships without the checks still open above (Wi-Fi to mobile data on Android,
#1284) and without the iOS and benchmark work left on #364, #447, #1265 and #102, which move to v1.1. NAT64
(#1283) and the oldest supported iOS (#1302) were deferred earlier.
