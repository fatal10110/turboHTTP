# 2026-12: Unity host-editor runs

Running log of the periodic host-editor and device runs (testing.md, "Host-editor gates"). The November runs are
in `2026-11-unity-host-run.md`; the December phone rows of the #99 matrix are in `2026-12-android-phone-run.md`.
Unity 2022.3.62f3 (the baseline since #1321), Windows editor driven from WSL, unless a section says otherwise.

## 2026-12-19: Android device and emulator run (main 9277954)

This was the first full Android run since 2026-12-14. Since then, 128 commits had merged, and the suite grew from
3799 to 5972 tests. One Unity process at a time. The full suites below are Managed Stripping High, IL2CPP.

- **Android emulators**, `run-emulator-tests.sh --jobs 1`, x86_64 `default` images:

  | API | Total | Passed | Failed | Skipped | Heartbeat |
  | --- | --- | --- | --- | --- | --- |
  | 23 | 5972 | 5924 | 21 | 27 | none logged (#1300) |
  | 26 | 5972 | 5924 | 22 | 26 | no stall |
  | 29 | 5972 | 5925 | 21 | 26 | no stall |
  | 33 | 5972 | 5924 | 22 | 26 | no stall |
  | 36 | 5972 | 5924 | 22 | 26 | no stall |

  On API 23, `TextureDecodeScheduler_PreviousSessionDecode_ReleasesNoNewSessionSlot` passed. On API 29,
  `Configure_RaisingTheLimit_StartsQueuedDecodesOutsideTheLock` passed. Otherwise the failures are the same set on
  every level.
- **Phone**, `run-device-tests.sh --serial <phone>`: OnePlus 7 (GM1903), Android 12 / API 31, arm64. 5972 total,
  5923 passed, **23 failed**, 26 skipped. Heartbeat: pool probe max 784 ms, no stall. The 23 failures are the
  emulators' 22 plus `DroppedMidBodyResponses_ReleaseTheirPerHostPermits`. That test's GC precondition did not
  hold: no dropped response was finalized. It is intermittent on the phone (2 of the last 6 full runs) and
  tracked in #1326.
- **Skip gate:** `Player-Android` fails on the phone and on every emulator level: 21–22 counted skips against a
  baseline of 18. The three new skips are the #1499 symlink tests, whose helper spawns `ln`, which the player
  cannot start (#1519).
- **Editor, PlayMode:** the 22 failing tests were rerun, filtered. 13 also fail there, so they were already red on
  `main`. PR CI does not run Unity tests (#188).

The failures, by issue:

| Issue | Tests | Fails in the Editor |
| --- | --- | --- |
| #1510 | 6 texture tests: exact-type asserts against `TextureDecodeLimitException`, and the decode-scheduler lock and session tests | yes |
| #1511 | 2 HTTP/1.1 early-final-response upload tests (#1472): "Invalid HTTP status line" | yes |
| #1512 | `TcpConnectionPoolTests.GetConnection_WithPoolKeyOverride_SemaphoreUsesPhysicalEndpoint` (passed 2026-12-14) | yes |
| #1513 | OAuth without JSON, `UHttpException.ToString` frame format, `ErrorLogRecorder` off the main thread, proxy NUL password | yes |
| #1514 | IL2CPP drops NUL and lone surrogates from test string constants (3 tests) | no |
| #1515 | `LiteJsonTypeSupportTests.Enum_OutOfUnderlyingRange_Fraction_OrName_Throws` | no |
| #1516 | `ResilientWebSocketClientRaceTests.CloseAsync_ChildCloseThrows_AbortsChild_AndSecondCloseDoesNotBlock` | no |
| #1517 | `ProxyCredentialScopeTests.DirectHttp11_CallerProxyAuthorization_NeverOnTheWire`: the cleartext policy refuses it | no |
| #1518 | 2 HTTP/2 streaming allocation gates: 435 bytes/read against a budget of 432 | no |
| #1486 | `TempFileSessionSweepTests.OwnerProbe_LiveProcessIsAlive_MissingProcessIsGone`: a missing process reads as Alive | no |

`platform_matrix.py --fresh --gate` over the six Android result files alone exits 1:
- android-il2cpp-arm64: **fail**.
- android-il2cpp-x86_64-emulator: **fail**.
- Certification metrics (dispatcher, temp files, texture and audio frame budgets) pass on every row.

Player smoke, all PASS:
- Phone, `--network`: `tls-sslstream` example.com 200 (9 PASS, 10 SKIP).
- Phone, `--bouncycastle --network`: `tls-bouncycastle` 200 with `alpn=h2`. The four `h2-*-bouncycastle` rows
  PASS over h2: download 2 MiB in 3041 ms, upload 1 MiB in 1605 ms, 100 streams in 268 ms, cancel in 3109 ms.
- API 33 emulator, `--bouncycastle --network --suspend`: 15 PASS, 4 SKIP. The h2 rows: download in 2113 ms,
  upload in 1216 ms, 100 streams in 336 ms, cancel in 2099 ms. `ws-suspend-resume` PASS:
  `freeze=root frozen=10s; background=11.3s max-ping-gap=10.3s`, ping in flight at the pause, `grace-waits=1`,
  `resume-signal=yes`, state Open with a working echo.
- Skipped rows:
  - `h2-*-sslstream`: SslStream cannot trust the row server's test root (#1245).
  - `ws-suspend-resume` on the phone: no freeze method there. The phone has no root, the smoke APK is not
    debuggable, and the cached-apps freezer is off.

Not run: the phone at Stripping Low and the phone network-change row. The Editor, Windows and Linux runs are below.

### Same day: Editor, Windows and Linux (main 9277954)

| Run | Total | Passed | Failed | Skipped | Skip gate |
| --- | --- | --- | --- | --- | --- |
| EditMode | 108 | 108 | 0 | 0 | pass |
| PlayMode | 5976 | 5949 | 14 | 13 | **fail**: 8 counted, baseline 3 |
| ExternalNetwork | 55 | 42 | 0 | 13 | filtered |
| UniTask adapters | 6 | 6 | 0 | 0 | filtered |
| Win64 Mono test player | 5972 | 5941 | 16 | 15 | **fail**: 10 counted, baseline 5 |
| Win64 IL2CPP test player (High) | 5972 | 5935 | 22 | 15 | **fail**: 10 counted, baseline 5 |
| Linux Mono test player (WSL2, incremental GC off) | 5972 | 5922 | 14 | 36 | no baseline |

Failures beyond the 13 that were already red in the Editor (#1510-#1513):

| Issue | Tests | PlayMode | Win64 Mono | Win64 IL2CPP | Linux Mono |
| --- | --- | --- | --- | --- | --- |
| #1518 | 2 HTTP/2 streaming allocation gates, 3-4 bytes/read over; not Android-specific | pass | fail | fail | fail |
| #1521 | `ExecuteAsync_FromWorkerBeforeInitialization_ReturnsFaultedTask`; failed in 5 of 6 Mono runs | fail | fail | pass | pass |
| #1514 | IL2CPP drops NUL and lone surrogates from test constants (3 tests) | pass | pass | fail | pass |
| #1515 | LiteJson enum | pass | pass | fail | pass |
| #1516 | ResilientWebSocket close race | pass | pass | fail | pass |
| #1324 | `Client_Dispose_ContinuesAfterInterceptorDisposeErrors_DoesNotThrow` | pass | pass | fail | pass |
| #1522 | `KeepAlivePong_BeforeMetricsHandlerReturns...`: one 10 s timeout, passed on a filtered rerun | pass | pass | fail | pass |

On Linux, 12 of those 13 failed: `DrainBacklog_SynchronousDecodes_RunOutsideTheLockWithoutRecursion` (#1510) passed in
the complete run and is timing-dependent.

- **Skip gate:** the five extra skips on Windows are #1499 tests: three symlink tests (no Developer Mode) and two
  255-byte file name limit tests (#1519).
- **Player smoke, all PASS:** win64-mono; win64-mono `--stripping High --network`; win64-il2cpp; win64-il2cpp
  `--bouncycastle --network` (h2 rows: download 2 MiB in 1538 ms, upload 1 MiB in 806 ms, 100 streams in 104 ms, cancel
  in 1563 ms).
- **Linux player:** built by the Test Runner on the Windows editor, run with `run-linux-player-tests.sh`. With incremental
  GC on, 2 of 2 launches died with SIGSEGV in `GC_mark_from`: one during discovery (#423), one mid-run after about 5460
  tests. The mid-run crash is recorded on #436. With incremental GC off the suite ran to the end; that is the row above.
  An earlier build is not counted: its project lacked `TURBOHTTP_BOUNCYCASTLE` for Standalone.
- **Interruptions:** the WSL VM rebooted twice during the session (cause not found). The interrupted steps were rerun
  from the start.

`platform_matrix.py --fresh --gate` over all of the day's full-suite files exits 1:
- **pass:** editor-editmode.
- **fail:** editor-playmode, standalone-windows, standalone-linux, android-il2cpp-arm64 and
  android-il2cpp-x86_64-emulator. The certification metrics pass on every row.
- standalone-macos and ios-il2cpp: needs-device-validation. webgl: policy-disabled.

## 2026-12-21: Editor, Windows, Linux and Android run (main 9be530c3)

This was the first full run since 2026-12-19. Since then, 80 commits had merged, and the suite grew from 5976 to 7615
PlayMode tests. One Unity process at a time.

| Run | Total | Passed | Failed | Skipped | Skip gate |
| --- | --- | --- | --- | --- | --- |
| EditMode | 133 | 132 | 1 | 0 | pass |
| PlayMode | 7615 | 7593 | 7 | 15 | **fail**: 10 counted, baseline 3 |
| ExternalNetwork | 55 | 42 | 0 | 13 | filtered |
| UniTask adapters | 14 | 13 | 1 | 0 | filtered |
| Win64 Mono test player | 7611 | 7583 | 11 | 17 | **fail**: 12 counted, baseline 5 |
| Win64 IL2CPP test player (High) | 7611 | 7580 | 14 | 17 | **fail**: 12 counted, baseline 5 |
| Linux Mono test player (WSL2, incremental GC off) | 7611 | 7568 | 9 | 34 | no baseline |

Failures, by issue:

| Issue | Tests | Editor | Win64 Mono | Win64 IL2CPP | Linux Mono |
| --- | --- | --- | --- | --- | --- |
| #1642 (new) | EditMode `HttpMonitorWindowDetailsPanelTests` TearDown: `Close()` on a window never shown (#1546) | fail | - | - | - |
| #1643 (new) | 5 `FileDownloaderLinkRaceTests` (#1629): the `[env]` skip is thrown inside the request and fails the test | fail | fail | fail | pass |
| #1644 (new) | UniTask `Initialization` (and `LastInitialization`) timing returns off the main thread from a worker call, 4 of 4 runs; the adapter or a race in the test | fail | - | - | - |
| #1645 (new) | windows-1252 0x80-0x9F decode to the low byte of the code point (#1635) | pass | pass | fail | pass |
| #1646 (new) | HTTP/2 early final with body: one `ByteArrayPool` array outstanding, 3 variants | pass | pass | pass | fail |
| #1518, #1263 | HTTP/2 allocation gates: 2 read and 2 upload (the upload gates' first player run) | pass | fail | fail | fail |
| #1515 | the probe `Probe_CheckedByteConversion_ThrowsOverflow(-1L)`: IL2CPP throws no `OverflowException` | pass | pass | fail | pass |
| #1513 | proxy NUL password | fail | fail | fail | fail |
| #1511 | `OneShotOverTls_RecordsWithoutPlaintext_UploadFullBody` | fail | fail | fail | fail |
| #1324 | interceptor dispose order | pass | pass | fail | pass |

- **Allocation gates:** Win64 Mono reads 443 bytes/read against 416 (419 on 2026-12-19) and uploads 433-434 against 416.
  Win64 IL2CPP reads 468 against 432 (436) and uploads 474-475 against 448.
- **No longer failing in the Editor, Win64 and Linux:** compared with 2026-12-19, #1510, #1512, #1514, #1516, #1521,
  #1522 and three of the four #1513 tests passed. Android did not complete a run, so those issues stay open for it.
- **Skip gate:** the two new `Http2StreamedUpload_DotNet_AllocatesNothingPerDataFrame` `[env]` skips (#1263) add 2 to
  every target. The rest are the 2026-12-19 set: #1519 symlinks and 255-byte names, the SslStream IP-literal SNI
  limitation and the Linux-only verifier test.
- **Player smoke, all PASS:** win64-mono; win64-mono `--stripping High --network`; win64-il2cpp; win64-il2cpp
  `--bouncycastle --network` (h2 rows: download 2 MiB in 1542 ms, upload 1 MiB in 810 ms, 100 streams in 113 ms, cancel
  in 1566 ms).
- **Linux player:** one launch, no GC crash, with incremental GC off (#423, #436).

`platform_matrix.py --fresh --gate` over the day's full-suite files exits 1:
- **fail:** editor-editmode, editor-playmode, standalone-windows and standalone-linux. The certification metrics pass on
  every row.
- **not-run:** android-il2cpp-x86_64-emulator (every level crashed before writing results, #1648).
- **needs-device-validation:** android-il2cpp-arm64, standalone-macos and ios-il2cpp.
- **policy-disabled:** webgl.

### Android emulators

- **Full suite, crashed:** `run-emulator-tests.sh --api 23,26,29,33 --jobs 1` (x86_64 `default` images, IL2CPP,
  Stripping High). Every level crashed about 7 minutes in, during the WebSocket fixtures, and produced no results.
  - **The crash (#1648):** the test player ends with a stack overflow on an IL2CPP thread-pool thread in
    `WebSocketClientReconnectTests.ReconnectFromOnClosed_NewConnectionReceivesMessages`. API 26, 29 and 33 left a
    tombstone; API 23 died at the same test. The tombstone, symbolized with the build's `libil2cpp.dbg.so`, repeats
    `ConnectCoreAsync` -> `CleanupAfterFailedConnectAsync` -> `RaiseClosedFromConnection` -> the test's `OnClosed`
    handler -> `ConnectAsync`. A connect that fails synchronously raises `OnClosed` before `ConnectAsync` returns,
    so a handler that reconnects recurses without bound.
  - **WebSocket failures before the crash (#1649):** 33 WebSocket tests on every level. They connect to `ws://`
    without `AllowCleartext`, which defaults to false on mobile players and is enforced before any transport since
    #1571. The failure messages were not captured (the device callback logs names only).
  - **Other failures before the crash:**
    - New on Android: #1645 (windows-1252), #1643 (link race) and the #1519 symlink tests.
    - Still failing: #1515 (probe), #1518/#1263 (allocation gates), #1513, #1511 and #1486.
- **Filtered retries, no results; cause not known:** the retries excluded the crashing test with a
  negative-lookahead `--filter`.
  - **API 33:** the player never started a test (`main_ms` about 2400 s after 40 minutes). The stall dump shows
    `UnityMain` idle in `Looper.pollOnce`: the player loop was not running.
  - **API 23:** the guest stopped answering `adb shell` twice.
  - **API 26:** a `com.android.systemui` crash dialog kept the player out of the foreground. That dialog also
    appeared on 2026-12-19.
  - The runner waited without a bound and those runs were stopped by hand (#1658).
- **Player smoke on API 33, all PASS:**
  - **`--bouncycastle --network --suspend`:** 15 PASS, 4 SKIP.
    - h2 rows: download 2 MiB in 2145 ms, upload 1 MiB in 1256 ms, 100 streams in 395 ms, cancel in 2319 ms.
    - `ws-suspend-resume`: `background=11.4s max-ping-gap=10.1s`, ping in flight at the pause, `resume-signal=yes`,
      state Open with a working echo.
  - **`--background`:** the `TurboHttpBackgroundWorker` class, the WorkManager classes and its manifest entries are in
    the APK.

Not run:
- **API 36:** its unfiltered level was replaced by the filtered retry, which never reached it.
- **The phone, until 2026-12-22:** Windows did not see it on USB before then. Its section is below.

### Phone (2026-12-22, same commit)

OnePlus 7 (GM1903), Android 12 / API 31, arm64, IL2CPP Stripping High.

- **Suite, crashed:** `run-device-tests.sh --serial <phone>` ran 19 minutes and produced no results. The player died
  with the same stack overflow at `WebSocketClientReconnectTests.ReconnectFromOnClosed_NewConnectionReceivesMessages`
  (#1648), after the same 33 WebSocket failures (#1649). The heartbeat shows a main probe max of 106 s and a pool
  probe max of 1236 ms.
- **Failures before the crash:** only names were captured, 62 in all.
  - Also failing on the emulators: #1645, #1643, the #1519 symlink tests, #1515, #1518/#1263, #1513, #1511 and #1486.
  - Seen on the phone and on Linux: #1646, 3 variants of `StreamLifecycle_ExpectContinueEarlyFinalWithBody`.
  - Phone only, added to #1646: `TrailingHeaders_WithoutStatus_AreAccepted` (OneByte, Primes) and
    `StreamLifecycle_FrameAfterEndStreamDuringUpload_ResetsStreamClosed` (3 cases).
  - Phone only: #1667 (gzip decompression, proxy absolute-form).
  - Intermittent: #1326.
- **Player smoke, both PASS:**
  - **`--network`:** 9 PASS, 10 SKIP; `tls-sslstream` example.com 200.
  - **`--bouncycastle --network`:** 14 PASS, 5 SKIP; `tls-bouncycastle` 200 with `alpn=h2`.
    - h2 rows: download 2 MiB in 2702 ms, upload 1 MiB in 1437 ms, 100 streams in 266 ms, cancel in 2504 ms.
