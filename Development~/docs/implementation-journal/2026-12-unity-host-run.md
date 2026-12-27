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

## 2026-12-22/23: Editor, Windows, Linux, Android phone and emulators (main c59e81ef)

The first run on every target since 2026-12-19 that finished everywhere: #1648 no longer crashes the Android player. One
Unity process at a time. Android suites are IL2CPP, Stripping High unless the row says Low. The phone is the
OnePlus 7 (GM1903), Android 12 / API 31. ARMv7 ran as a 32-bit process on that arm64 phone.

| Run | Total | Passed | Failed | Skipped | Skip gate |
| --- | --- | --- | --- | --- | --- |
| EditMode | 133 | 133 | 0 | 0 | pass |
| PlayMode | 7898 | 7879 | 1 | 18 | pass (13 of 13) |
| ExternalNetwork (Editor) | 55 | 42 | 0 | 13 | filtered |
| UniTask adapters (Editor) | 15 | 15 | 0 | 0 | filtered |
| Win64 Mono test player | 7894 | 7874 | 0 | 20 | pass (15 of 15) |
| Win64 IL2CPP test player (High) | 7894 | 7873 | 1 | 20 | pass (15 of 15) |
| Linux Mono test player (WSL2, incremental GC off), run 1 | 7894 | 7859 | 3 | 32 | no baseline |
| Linux Mono, run 2 | 7894 | 7857 | 5 | 32 | no baseline |
| Linux Mono, run 3 | 7894 | 7861 | 1 | 32 | no baseline |
| Phone, arm64 | 7894 | 7860 | 9 | 25 | **fail**: 20 counted, baseline 18 |
| Phone, arm64, Stripping Low | 7894 | 7858 | 11 | 25 | **fail**: 20 |
| Phone, ARMv7 | 7894 | 7856 | 13 | 25 | **fail**: 20 |
| Phone, ARMv7, ExternalNetwork | 55 | 42 | 0 | 13 | filtered |
| Emulator API 23 | 7894 | 7859 | 10 | 25 | **fail**: 20 |
| Emulator API 26 | 7894 | 7860 | 9 | 25 | **fail**: 20 |
| Emulator API 29 | 7894 | 7860 | 9 | 25 | **fail**: 20 |
| Emulator API 33 | 7894 | 7860 | 9 | 25 | **fail**: 20 |
| Emulator API 36 | 7894 | 7859 | 10 | 25 | **fail**: 20 |

**The three phone suites do not count toward certification.** Each is flagged `STALL SUSPECTED (main thread
blocked)` during the 100 MB case of `Http2ConnectionSplitReadTests(OneByte)` (#1724), and testing.md says to rerun a
stalled run. They were not rerun, because the same test would flag them again. Emulators API 26 to 36 show no stall.
API 23 has no readable heartbeat (#1300).

API 26 needed a second attempt: a `com.android.systemui` crash dialog held the foreground in the first, which
produced no results.

Failures, by issue:

| Issue | Tests | Where |
| --- | --- | --- |
| #1519 | 3 `FileDownloaderResumeBindingTests.BasePath_*` and 5 `FileDownloaderLinkRaceTests` | every Android suite |
| #1486 | `OwnerProbe_LiveProcessIsAlive_MissingProcessIsGone`: a missing process reads as Alive | every Android suite |
| #1324 | interceptor dispose order | Win64 IL2CPP |
| #1718 (new) | `OverflowingMaxAge_SaturatesToTheFarFuture`: the cookie is dropped | ARMv7 |
| #1719 (new) | `+1 ByteArrayPool arrays outstanding` in HTTP/2 tests, different tests each run | ARMv7 (3), arm64 Low (2) |
| #1720 (new) | `OnClosed_IsRaised_WhenAnOnDisconnectedEventListenerThrows` ends before its log arrives | Editor 4 of 4, Linux 3 of 3 |
| #1721 (new) | the device heartbeat trips `LogAssert.NoUnexpectedReceived` | API 23 (1), API 36 (1) |
| #1722 (new) | `TransportDispose_FailsBufferedRequestMidBodyWithNetworkError` reports `Unknown` | Linux, 1 of 3 |
| #1723 (new) | 2 dispatcher lifecycle tests, `RetryableTerminalException_RecordsRetryExhausted`, `EncoderReleasedByTheHolder`, one throughput benchmark | Linux, 1 of 3 each |

- **#1519 cause:** `symlink(2)` fails with errno 1 (phone, API 29) or 13 (API 23, 26, 33, 36). The test folder is under
  `Application.temporaryCachePath`, which is external storage on Android. The app-internal cache may allow links; that was
  not tried.
- **Android skip gate:** the two skips over the baseline are `Http2Sources_AccessNoLongFieldThroughVolatile` (no sources on
  a player) and `ResolveRootPath_DefaultPlatformOutsideAndroidPlayers_IsTemporaryCachePath` (not for Android players).
- **#1300 cause:** the API 23 log has 28 heartbeat lines, but with wall-clock stamps, because logcat has no `-v epoch` before
  Android 7. `summarize_heartbeats.py` accepts only epoch stamps.
- **Passing on every full run:** the tests of #1510 to #1518, #1645, #1646, #1648, #1649 and #1667.
- **`SslStreamTruncationTests`:** 5 of 5 on every Android suite, so `SslStream` hides a truncation there as on desktop
  (#640, #926). `FileDownloaderDurabilityTests` 4 of 4 and `FileDownloaderExclusionTests` 5 of 5 on Android (#1628).
- **#1007:** `ResolveRootPath_AndroidPlayer_UsesAppInternalCacheDirectory` passes on API 23, 26, 29, 33 and 36 and on the
  phone, so audio temp files are app-internal on the levels where the shared cache was exposed (API 29 and lower).
- **#1326:** `DroppedMidBodyResponses_ReleaseTheirPerHostPermits` passed in all eight Android suites. It is
  intermittent, so this closes nothing.
- **Linux:** 3 launches, no GC crash with incremental GC off (#436). The runs took 13, 10 and 9 minutes, against about 6
  before; other runs loaded the host.

Allocation gates, all pass (bytes per DATA frame or read, observed / budget):

| Target | HTTP/2 uploads | HTTP/2 reads |
| --- | --- | --- |
| Win64 Mono | 434 / 448 | 387 / 400 |
| Win64 IL2CPP | 475 / 488 | 404 / 416 |
| Linux Mono | 433 / 448 | 386 / 400 |
| Android arm64 (High, Low) and x86_64 | 474 / 488 | 403 / 416 |
| Android ARMv7 | 302 / 488 | 234 / 416 |

Three checks in the Editor used temporary test code that was not committed:
- **#566:** in Play Mode, `Application.isPlaying` read from a pool thread throws `UnityException: get_isPlaying can only be
  called from the main thread.` The property is main-thread only, so the captured flag is needed.
- **#1263:** with a deliberate `new byte[64]` per DATA frame, both upload gates fail (96 bytes against a budget of 32).
- **#610:** a MonoBehaviour in the QuickStart shape (client created in `Awake`) got a 200 from example.com, and the monitor
  history held that one request. The HTTP Monitor window was not seen: the headless Editor has no graphics device.

`platform_matrix.py --fresh --gate` over the day's 13 full-suite files (Linux run 3) exits 1. The certification metrics
pass on every row.
- **pass:** editor-editmode.
- **fail:** editor-playmode, standalone-windows (IL2CPP; the Mono row passes), standalone-linux, android-il2cpp-arm64 and
  android-il2cpp-x86_64-emulator, from the failures above.
- **needs-device-validation:** standalone-macos and ios-il2cpp.
- **policy-disabled:** webgl.

Player smoke, all PASS (h2 rows: download 2 MiB / upload 1 MiB / 100 streams / cancel, in ms):

| Player | PASS / SKIP | h2 rows |
| --- | --- | --- |
| Phone, `--network` | 9 / 10 | - |
| Phone, `--bouncycastle --network` | 14 / 5 | 3338 / 1643 / 300 / 2786 |
| API 33 emulator, `--bouncycastle --network --suspend` | 15 / 4 | 2404 / 1231 / 425 / 2221 |
| API 33 emulator, `--background` | 8 / 11 | - |
| win64-mono; win64-mono `--stripping High --network`; win64-il2cpp | all pass | - |
| win64-il2cpp, `--bouncycastle --network` | 13 / 6 | 1573 / 903 / 150 / 1688 |

`ws-suspend-resume` on API 33: a real process freeze of 10 s, `background=11.5s max-ping-gap=11.1s`, ping in flight at the
pause, `resume-signal=yes`.

Not run:
- **iOS and macOS:** no Mac on this host.
- **Wi-Fi to cellular (#1284):** the phone has no mobile service.
- **ARMv7 smoke and ARMv7 Stripping Low (#1257):** `build-player.sh` has no ARMv7 target.
- **UniTask on a player (#1644):** `run-tests.sh --with-unitask` covers the Editor only.
- **The FileDownloader disk-sync trace (#1628).**

## 2026-12-25: Editor, Windows, Linux and Android emulators (main fb8fa732)

At fb8fa732 no IL2CPP test player can be built: UnityLinker crashes on a `const` local of a generic type in the test
assembly (#1898). The IL2CPP suites therefore ran from f4a658c3, which is fb8fa732 plus the one-line fix. The same fix is on
`main` as #1902 (b5eefaf2). Everything else ran from fb8fa732. One Unity process at a time. Android suites are Stripping High.

**No phone suite finished.** The phone was offline and then had to be disconnected, so no phone result certifies anything.

| Run | Commit | Total | Passed | Failed | Skipped | Skip gate |
| --- | --- | --- | --- | --- | --- | --- |
| EditMode | fb8fa732 | 161 | 161 | 0 | 0 | pass |
| PlayMode | fb8fa732 | 10101 | 10070 | 8 | 23 | **fail**: 18 counted, baseline 15 |
| ExternalNetwork (Editor) | fb8fa732 | 55 | 40 | 0 | 15 | filtered |
| UniTask adapters (Editor) | fb8fa732 | 15 | 15 | 0 | 0 | filtered |
| #1812 filter (Editor) | fb8fa732 | 271 | 271 | 0 | 0 | filtered |
| Win64 Mono test player | fb8fa732 | 10047 | 10015 | 7 | 25 | **fail**: 20, baseline 17 |
| Win64 IL2CPP test player (High) | f4a658c3 | 10041 | 10002 | 14 | 25 | **fail**: 20, baseline 17 |
| Linux Mono test player (WSL2, incremental GC off), run 1 | fb8fa732 | 10047 | 10006 | 6 | 35 | no baseline |
| Linux Mono, run 2 | fb8fa732 | 10047 | 10007 | 5 | 35 | no baseline |
| Linux Mono, run 3 | fb8fa732 | 10047 | 10006 | 6 | 35 | no baseline |
| Emulator API 23 | f4a658c3 | 10076 | 10036 | 13 | 27 | **fail**: 22, baseline 19 |
| Emulator API 26 | f4a658c3 | 10076 | 10038 | 11 | 27 | **fail**: 22 |
| Emulator API 29 | f4a658c3 | 10076 | 10036 | 13 | 27 | **fail**: 22 |
| Emulator API 33 | f4a658c3 | 10076 | 10037 | 12 | 27 | **fail**: 22 |
| Emulator API 36 | f4a658c3 | 10076 | 10036 | 13 | 27 | **fail**: 22 |
| Phone, arm64 High | f4a658c3 | - | - | - | - | stopped partway, no result |

No emulator level shows a stall.

Failures, by issue. All but #1324 and #1720 are new. The causes marked "likely" were not proven.

| Issue | Tests | Where |
| --- | --- | --- |
| #1903 | `Rule_Decides("example.com:+443")`: the port is parsed with the current culture | Editor, Win64 (both) |
| #1904 | `RepeatedNames_KeepTheLastValue`: the first value is kept since #1805 | everywhere |
| #1905 | `FreshHit_EntryReplaced_*`, `FreshHit_ReplacedByAStaleEntry_*`; likely the Windows clock tick | Editor, Win64 (both) |
| #1906 | 6 tests whose data does not survive an IL2CPP build (likely) | Win64 IL2CPP, all emulators |
| #1907 | 3 socket tests without the cleartext opt-in | all emulators |
| #1908 | `Startup_CreatesNothing_UntilAWorkerUsesTheDispatcher`; cause unknown | everywhere |
| #1908 | `FeatureStartedOnTheMainThread_CreatesTheDispatcher_*("clip")` | Linux run 1 only |
| #1909 | `ManagedDecode_DecodedImageOverMaxPixels_*` does not wait for the decode (likely) | everywhere but API 26 |
| #1910 | the pooled buffer check in `UHttpResponseSegmentedBodyStringTests` | Editor, Win64 (both), Linux 3 of 3, API 23 and 36 |
| #1911 | `HandlerFailsAfterCancelledUploadAndDisposedBody_*` hit its 15 s watchdog; cause unknown | API 29 |
| #1913 | `StreamLifecycle_StreamingResponseHeadersFirst_*`: stream still counted as active (likely a test race) | Linux run 3 only |
| #1912 | skip gate: 3 new `[env]` skips everywhere, 2 more on Windows | PlayMode, Win64, all emulators |
| #1324 | interceptor dispose order | Win64 IL2CPP |
| #1720 | `OnClosed_IsRaised_WhenAnOnDisconnectedEventListenerThrows` | Editor 3 of 3, Linux 3 of 3 |

Two filtered Editor reruns of the failing fixtures (172 tests each) gave the same 6 failures. `FreshHit_EntryReplaced_*` and
the pooled buffer check passed there.

Targeted issues:
- **#1519:** the eight link tests pass on all five emulator levels and on Linux. The skip gate still fails, now from #1912.
- **#1486:** the owner probe passes on all five emulator levels, Win64 IL2CPP and Linux Mono.
- **#1812:** on each emulator level (IL2CPP) 267 pass, 0 fail and 4 are opt-in skips. The Editor run does not exercise the
  zero-byte wait, because Windows keeps the pooled buffer.
- **#1300:** the API 23 heartbeat is readable: 36 samples, no stall.
- **#1524:** the Linux player came from `build-linux-test-player.sh`. In three
  runs of one launch each it reports `incrementalGc=False`, reaches the `finished` marker and exits on its own, with no
  crash.
- **#1701:** `SAMPLES_FRESH=1 run-samples.sh` passes all six samples. Sample 06 logs `Final status: ServiceUnavailable`, then
  `Slow endpoint: Timeout after all attempts`. The same two lines appear in a Win64 IL2CPP player (Stripping
  High) built from the imported sample with a throwaway build script (not committed), and the player exits with code 0.
- **#1718, #1719, #1721 to #1724:** no failure on the finished Android and Windows suites. #1718 and #1719 were
  seen on the phone only, so this says nothing about them. The tests of #1722 and #1723 passed in all three Linux runs,
  except for #1908.
- **#1312 (also #1314) and #1644:** not run, they need the phone.

ExternalNetwork: 13 of the 15 skips are the usual ones. The other two are `TlsPublicHostTests` over SslStream whose badssl.com
hosts did not answer. In a rerun the expired certificate was rejected as it should be; `wrong.host` timed out in all three
attempts over SslStream and passes over BouncyCastle and Auto.

Allocation gates, all pass (bytes per DATA frame or read, observed / budget):

| Target | HTTP/2 uploads | HTTP/2 reads |
| --- | --- | --- |
| Win64 Mono | 434 / 448 | 208 / 400 |
| Win64 IL2CPP | 482 to 483 / 488 | 217 / 416 |
| Linux Mono | 432 to 433 / 448 | 207 / 400 |
| Android x86_64, all levels | 482 to 483 / 488 | 217 / 416 |

Reads fell from 386 to 404 on 2026-12-22. IL2CPP uploads rose from 474 or 475, which leaves 5 bytes of the budget.

`platform_matrix.py --fresh --gate` over the day's ten full-suite files (Linux run 1) exits 1. The certification metrics pass on
every row.
- **pass:** editor-editmode.
- **fail:** editor-playmode, standalone-windows, standalone-linux and android-il2cpp-x86_64-emulator, from the failures above.
- **needs-device-validation:** android-il2cpp-arm64, standalone-macos and ios-il2cpp.
- **policy-disabled:** webgl.

Player smoke, from fb8fa732 (the test assembly is not in these players, so #1898 does not affect them):

| Player | Result (rows PASS / SKIP) | h2 rows: download / upload / 100 streams / cancel, ms |
| --- | --- | --- |
| win64-mono | PASS, 7 / 12 | - |
| win64-mono, `--stripping High --network` | PASS, 8 / 11 | - |
| win64-il2cpp | PASS, 7 / 12 | - |
| win64-il2cpp, `--bouncycastle --network` | PASS on the rerun, 13 / 6 (below) | 302 / 207 / 62 / 331 |
| API 33 emulator, `--bouncycastle --network --suspend` | PASS, 15 / 4 | 678 / 508 / 305 / 862 |
| API 33 emulator, `--background` | PASS, 8 / 11 | - |
| Phone, `--network` | **incomplete**: 8 offline rows PASS, `tls-sslstream` FAIL, no DNS | - |
| Phone, `--bouncycastle --network` | **incomplete**: h2 and offline rows PASS, both TLS rows FAIL, no DNS | 1277 / 835 / 199 / 1219 |

`ws-suspend-resume` on API 33: a real process freeze of 11 s, `background=11.4s max-ping-gap=12.1s`, ping in flight at the
pause, `resume-signal=yes`.

The first run of `win64-il2cpp --bouncycastle --network` failed: the TLS handshake of `h2-download-bouncycastle` with the
local row server timed out after 30 s, and the next three HTTP/2 rows passed (#1914). The full rerun passed, and so did 20 of 20
launches of the same player with a new server each. Ten more launches did not start, because the WSL interop link was down.
The Windows-to-WSL loopback is the likely cause, not proven.

Not run:
- **iOS and macOS:** no Mac on this host.
- **Wi-Fi to cellular (#1284):** the phone has no mobile service.
- **Phone:** the suites (arm64 High and Low, ARMv7), UniTask on a player (#1644), the #1812 filter, the suspend cycles (#1312) and
  the network rows of both smokes.
- **ARMv7 smoke (#1257):** `build-player.sh` has no ARMv7 target.

### Reported from a cloud session, not run on this host (main 8581005b)

Linux x86_64, .NET 8. Recorded as reported.
- **Autobahn:** 517 of 517 cases ran, 0 FAILED: 433 OK, 72 UNIMPLEMENTED (13.3 to 13.6, by design), 9 NON-STRICT,
  3 INFORMATIONAL. Run in 13 case groups with a fresh server each, after a single full run died when `wstest` ran out of memory.
- **Soak:** 1 h, seed 114, 8 workers, 5 profiles: 57,690 operations, 0 failures. Heap grew 1.99 MiB (limit 10). No pooled buffer or
  connection was left after dispose.

## 2026-12-26: Editor, Windows, Linux and Android emulators (main 84e50909)

Everything ran from 84e50909. One Unity process at a time. Android suites are IL2CPP, Stripping High. No phone run was
asked for.

| Run | Total | Passed | Failed | Skipped | Skip gate |
| --- | --- | --- | --- | --- | --- |
| EditMode | 161 | 161 | 0 | 0 | pass |
| PlayMode | 10439 | 10415 | 3 | 21 | pass (16 of 16) |
| ExternalNetwork (Editor) | 55 | 41 | 0 | 14 | filtered |
| UniTask adapters (Editor) | 15 | 15 | 0 | 0 | filtered |
| Win64 Mono test player, vsync off (below) | 10385 | 10358 | 4 | 23 | pass (18 of 18) |
| Win64 IL2CPP test player (High), vsync off | 10385 | 10358 | 4 | 23 | pass (18 of 18) |
| Linux Mono test player (WSL2, incremental GC off), run 1 | 10385 | 10349 | 3 | 33 | no baseline |
| Linux Mono, run 2 | 10385 | 10349 | 3 | 33 | no baseline |
| Linux Mono, run 3 | 10385 | 10346 | 6 | 33 | no baseline |
| Emulator API 23 | 10420 | 10391 | 4 | 25 | pass (20 of 20) |
| Emulator API 26, second attempt | 10420 | 10391 | 4 | 25 | pass |
| Emulator API 29 | 10420 | 10391 | 4 | 25 | pass |
| Emulator API 33 | 10420 | 10391 | 4 | 25 | pass |
| Emulator API 36 | 10420 | 10391 | 4 | 25 | pass |

No emulator level shows a stall.

Failures, by issue. Causes marked "likely" come from reading the code and were not proven.

| Issue | Tests | Where |
| --- | --- | --- |
| #1938 (new) | `IdleClose_LongestTimeout_IsWaitedForInSteps` in 3 fixtures: the test expects a clamp that a 10 MHz `Stopwatch` does not reach; the product is not affected | everywhere |
| #1940 (new) | `StartupReplayedWithinOneFrame_IsUndoneByTheRemovedHook` reads a stack trace that is empty there | all emulators |
| #1941 (new) | `IdleTimers_DisposedConnection_*` and `IdleTimers_StalledReader_*`; likely races with the virtual test clock | Linux run 3 only |
| #1719 | `SendRequest_Authority_IsAsciiAndSingleBracketed`: `+1 ByteArrayPool arrays outstanding`, the first time off the phone | Linux run 3 only |
| #1942 (new) | `StreamedClip_PlaysToTheEnd_WhileItsFileIsKept`; likely one slow frame. 3 of 3 filtered reruns pass | Win64 Mono, 1 of 4 |
| #1324 | interceptor dispose order | Win64 IL2CPP |

**Two Win64 runs were stopped without a result (#1939).** The player's window was fully covered, so with vsync on it
drew about one frame per second, and the Test Framework sends one result message per frame. The Mono run was stopped
after 49 minutes and the IL2CPP run after 28. The results above are from the reruns with `vSyncCount: 0` in the
throwaway test project, which took 7.7 and 12 minutes. The package was not changed.

API 26 also needed a second attempt: a `com.android.systemui` crash dialog held the foreground in the first, as on
2026-12-22.

The failures of 2026-12-25 under #1903 to #1911, #1913 and #1720 did not occur in any run, and the skip gate of #1912
passes on every gated target. #1910, #1911 and #1913 were intermittent before, so for them this is no proof.

ExternalNetwork: 13 of the 14 skips are the usual ones. The other is `WrapAsync_ExpiredCert_ThrowsFatalAlert`, because
`expired.badssl.com` did not answer.

Allocation gates, all pass (bytes per DATA frame or read, observed / budget):

| Target | HTTP/2 uploads | HTTP/2 reads |
| --- | --- | --- |
| Win64 Mono | 417 to 418 / 448 | 208 / 400 |
| Win64 IL2CPP | 474 to 475 / 488 | 217 / 416 |
| Linux Mono | 416 to 417 / 448 | 207 / 400 |
| Android x86_64, all levels | 473 to 474 / 488 | 217 / 416 |

`platform_matrix.py --fresh --gate` over the day's ten full-suite files (Linux run 1) exits 1. The certification
metrics pass on
every row.
- **pass:** editor-editmode.
- **fail:** editor-playmode, standalone-windows, standalone-linux and android-il2cpp-x86_64-emulator, from the
  failures above.
- **needs-device-validation:** android-il2cpp-arm64, standalone-macos and ios-il2cpp.
- **policy-disabled:** webgl.

Player smoke, all PASS on the first run:

| Player | PASS / SKIP | h2 rows: download / upload / 100 streams / cancel, ms |
| --- | --- | --- |
| win64-mono | 7 / 12 | - |
| win64-mono, `--stripping High --network` | 8 / 11 | - |
| win64-il2cpp | 7 / 12 | - |
| win64-il2cpp, `--bouncycastle --network` | 13 / 6 | 299 / 204 / 73 / 357 |
| API 33 emulator, `--bouncycastle --network --suspend` | 15 / 4 | 684 / 465 / 250 / 752 |
| API 33 emulator, `--background` | 8 / 11 | - |

`ws-suspend-resume` on API 33: a real process freeze of 10 s, `background=11.5s max-ping-gap=11.2s`, no ping in flight
at the
pause, `resume-signal=yes`. The TLS timeout of #1914 did not occur in this one run.

Not run:
- **Phone:** the suites, both smokes, UniTask on a player (#1644), the suspend cycles (#1312) and the idle-close check
  of #717.
- **iOS and macOS:** no Mac on this host.
- **Samples:** last run on 2026-12-25.

## 2026-12-26: Android phone (main 7c023a1d)

OnePlus 7 (GM1903), Android 12 / API 31, IL2CPP, Unity 2022.3.62f3. ARMv7 ran as a 32-bit process on this arm64 phone.
Everything ran from 7c023a1d. From the second ARMv7 run on, one test was skipped on 32-bit, and the suspend rerun used
the fixed timer of `run-device-tests.sh`; both changes are in the PR of this record.

| Run | Total | Passed | Failed | Skipped | Skip gate |
| --- | --- | --- | --- | --- | --- |
| arm64, High | 10610 | 10573 | 12 | 25 | pass (20 of 20) |
| arm64, Low | 10610 | 10580 | 5 | 25 | pass (20 of 20) |
| ARMv7, High, in three parts | 10610 | 10588 | 1 | 21 | filtered |
| ARMv7, Low, in three parts | 10610 | 10585 | 4 | 21 | filtered |
| ExternalNetwork, arm64 | 55 | 42 | 0 | 13 | filtered |
| ExternalNetwork, ARMv7 | 55 | 42 | 0 | 13 | filtered |
| UniTask adapters, arm64 | 15 | 15 | 0 | 0 | filtered |
| Suspend cycles, arm64 (rerun) | 2 | 2 | 0 | 0 | filtered |

**No full suite counts toward certification.** Both arm64 suites and the Transport part on ARMv7 are flagged
`STALL SUSPECTED (main thread blocked)`. The 100 MB case of #1724 is no longer the cause: the flags fall in the
`Http2ConnectionSplitReadTests` fixtures, where many synchronous tests run one after another (main probe up to 91 s on
High and 95 s on Low), and on ARMv7 also in the `Loop384_*` tests, which the filter of the split selects.

Failures:

| Issue | Tests | Where |
| --- | --- | --- |
| #1719 | `+1 ByteArrayPool arrays outstanding` in HTTP/2 connection tests, different tests each run | arm64 High 9, arm64 Low 5, ARMv7 Low 3, ARMv7 High 0 |
| none | 3 tests that need the internet: the phone was offline. They pass in the arm64 Low run | arm64 High |
| none | `DeviceSuspendResumeTests` without its driver: an `[Explicit]` test the filter of the split selects | ARMv7 High and Low |

**#1719, first runs with the holder named (#1949).** In all 17 failures the array is the 256-byte buffer of the
connection's `HpackEncoder`, and the connection is disposed. In 13 it was still out about 5 s after the verdict, 10 s after
the test. There the connection's resources were not released yet, because at least one background task had not ended: the
read loop, the maintenance loop or the keep-alive loop. In the other 4 the array came back about 50 ms after the 5 s
bound. The longest gap between two checks was under 100 ms, so the process was not paused. Why the loops do not end is
not known.

**ARMv7 no longer fits the whole suite in one process.** Three runs gave no result:
- **Run 1** crashed (SIGSEGV, null) in
  `RecordReplayRedactionParityTests.InvalidUtf8_ThatOutgrowsTheParserLimit_IsThePlaceholder`. The decoded stack ends in
  an array allocation of the regex in `TreeBodyRedaction`, the test's reference implementation, at about 1.3 GB. The
  package does not contain that code. The test is now skipped on 32-bit.
- **Run 2** was stopped by the runner: the phone's Settings app was opened, which paused the player.
- **Run 3** ended near the end of the suite: Unity's allocator ran out of memory under `JsonUtility.ToJson`, at about
  1.4 GB. The caller is likely the Test Framework sending its results; the symbols of that build were gone. 23 HTTP/2
  connection tests had failed by then; their messages are lost with the result file.

The suite has 10610 tests, against 7894 on 2026-12-22. The three filters of the split are in testing.md; checked against
the arm64 result file, they select every test exactly once.

Player smoke, both PASS (h2 rows: download / upload / 100 streams / cancel, in ms):

| Player | PASS / SKIP | h2 rows |
| --- | --- | --- |
| `--network` | 9 / 10 | - |
| `--bouncycastle --network` | 14 / 5 | 939 / 775 / 170 / 1034 |

The first try of both failed only in the example.com rows, because the phone was offline.

**Suspend cycles (#1312):**
- **First run, not valid:** 0 of 9 cycles froze the process. The `adb shell` call that starts the resume timer on the
  phone did not return before the timer ended, so it hit its 10 s limit and the driver sent no `kill -STOP`. With
  `setsid` the call returns at once (136 ms), and the timer still fires.
- **Rerun:** 9 of 9 cycles froze the process and both tests pass. Real sockets: 4 freezes, the longest 49.8 s, the first
  GET 200 in 285 to 350 ms, wss echo 4 of 4. Keep-alive: the connection stayed open through 5 resumes, 2 freezes with a
  Ping outstanding.
- **#1314:** the held HTTP/2 download failed with `NetworkError` within 3 ms of the resume in 4 of 4 cycles of the rerun.
  It also failed in 4 of 4 cycles of the first run, where the app was only in the background and never frozen. So the
  freeze is not needed for the failure. Which side closes the connection is still not established.

By issue, on arm64 High and Low and on ARMv7 High and Low:
- **#1950:** `TurboHTTP.Tests.RateLimit` 83 of 83 on each.
- **#1718:** `OverflowingMaxAge_SaturatesToTheFarFuture` passes on each.
- **#1486, #1519, #1628:** the owner probe and session sweep (16), the symlink tests (11) and the durability and exclusion
  tests (9) pass on each.
- **#1812:** the filter of the issue passes: 274 passed and 4 not-selected `[Explicit]` tests on arm64; 278 of 278 on
  ARMv7, with the `Loop384_*` tests.
- **#1940:** `LazyStartupTests` 9 of 9 on each.

Not run:
- **Wi-Fi to cellular (#1284):** the phone had no mobile service when last checked (2026-12-12).
- **Idle HTTP/2 connection after a silent network drop (#717)** and **the rate limiter across a device sleep (#1950):**
  they need a test of their own, and the phone does not sleep while it is attached over USB.
- **ARMv7 player smoke (#1257):** `build-player.sh` has no ARMv7 target.
- **Allocation per pending SAEA read (#1812)** and **the FileDownloader disk-sync trace (#1628).**
- **iOS and macOS:** no Mac on this host.

## 2026-12-27: Editor, Windows, Linux, Android emulators and phone (main ce2a1433)

Everything ran from ce2a1433 except one phone suite and the last suspend run (1922f40c), one Unity process at a time.
Besides the suites, this run covers the open issues that waited for a player or a device; their checks were throwaway
tests that are not in the repository.

| Run | Total | Passed | Failed | Skipped | Skip gate |
| --- | --- | --- | --- | --- | --- |
| EditMode | 162 | 162 | 0 | 0 | pass |
| PlayMode | 10870 | 10848 | 1 | 21 | pass |
| ExternalNetwork (Editor) | 55 | 42 | 0 | 13 | filtered |
| UniTask adapters (Editor) | 15 | 15 | 0 | 0 | filtered |
| Win64 Mono test player | 10816 | 10793 | 0 | 23 | pass |
| Win64 IL2CPP test player (High) | 10816 | 10792 | 1 | 23 | pass |
| Linux Mono test player (WSL2), run 1 | 10816 | 10778 | 5 | 33 | no baseline |
| Linux Mono, run 2 | 10816 | 10778 | 5 | 33 | no baseline |
| Linux Mono, run 3 | 10816 | 10782 | 1 | 33 | no baseline |
| Linux IL2CPP test player (WSL2, High) | 10816 | 10780 | 3 | 33 | no baseline |
| Emulator API 23 | 10851 | 10823 | 3 | 25 | pass (20 of 20) |
| Emulator API 26, third attempt | 10851 | 10823 | 3 | 25 | pass (20 of 20) |
| Emulator API 29 | 10851 | 10824 | 2 | 25 | pass (20 of 20) |
| Emulator API 33 | 10851 | 10824 | 2 | 25 | pass (20 of 20) |
| Emulator API 36 | 10851 | 10823 | 3 | 25 | pass (20 of 20) |
| Phone arm64, High | 10851 | 10817 | 9 | 25 | pass (20 of 20) |
| Phone arm64, High, **main 1922f40c** | 10873 | 10840 | 8 | 25 | pass (20 of 20) |
| Phone arm64, Low | 10851 | 10820 | 6 | 25 | pass (20 of 20) |
| Phone ExternalNetwork, ARMv7 Low | 55 | 41 | 0 | 14 | filtered |
| Phone suspend cycles, arm64, run 1 | 2 | 2 | 0 | 0 | filtered |
| Phone suspend cycles, arm64, run 2 | 2 | 1 | 1 | 0 | filtered |
| Phone suspend cycles, real sockets only, PING every 3 s | 1 | 1 | 0 | 0 | filtered |
| Phone HTTP/2 tests, arm64, 3 runs | 2307 | 2306, 2305, 2306 | 0, 1, 0 | 1 | filtered |

**The phone suite of 1922f40c is the only device suite without a stall flag:** #1997 gives a frame back between the
split-read tests. It still fails, by #1719. The emulator suites and the two phone suites of ce2a1433 are flagged
`STALL SUSPECTED (main thread blocked)` and do not count toward certification: the emulators in one test that #2000
slows down (below), the phone in the `Http2ConnectionSplitReadTests` fixtures, as on 2026-12-26.

Failures, by issue:

| Issue | Tests | Where |
| --- | --- | --- |
| #1719 | `+1 ByteArrayPool arrays outstanding` in HTTP/2 connection tests, different tests each run | Linux, phone; no emulator, Editor or Windows run |
| #2000 (new) | `MaxHeaderListSize_IntMax_HeaderBlockAboveCeiling_IsEnhanceYourCalm`, `OneByte` and `Primes` | every emulator level |
| #1988 (new) | `GrownBlock_KeepsItsBytes_AndReturnsEveryBufferOnce` | Editor, API 26, API 36 |
| #1324 | interceptor dispose order | Win64 IL2CPP |
| none | `LostArray_FailureNamesItsRentSiteAndSaysItStaysOut`: 1 of 3 runs, cause not known | API 23 |

**#2000: the read-loop trace of #1949 is expensive on the emulators.** It runs before and after every stream read.
With single-byte reads the large streaming download takes 68 s on API 23, against 1.1 s on 2026-12-26 and 0.96 s today
with the two calls removed. With them removed the two failing tests pass too. Builds without `UNITY_INCLUDE_TESTS` do
not contain the trace.

**API 26 needed three attempts.** Its System UI crashes with a `NullPointerException` in
`NavigationBarFragment.onKeyguardOccludedChanged` when the player starts, and its dialog held the foreground in the
first two attempts. In the third the tests started with the dialog on screen. Android's `hide_error_dialogs`
setting did not remove the dialog.

### Player smoke

All PASS (h2 rows: download / upload / 100 streams / cancel, in ms):

| Player | PASS / SKIP | h2 rows |
| --- | --- | --- |
| win64-mono | 7 / 12 | - |
| win64-mono, `--stripping High --network` | 8 / 11 | - |
| win64-il2cpp | 7 / 12 | - |
| win64-il2cpp, `--bouncycastle --network` | 13 / 6 | 320 / 243 / 74 / 366 |
| API 33 emulator, `--bouncycastle --network --suspend` | 15 / 4 | 700 / 500 / 300 / 835 |
| API 33 emulator, `--background` | 8 / 11 | - |
| phone arm64, High, `--network` | 9 / 10 | - |
| phone arm64, High, `--bouncycastle --network` | 14 / 5 | 1308 / 670 / 235 / 1418 |
| phone ARMv7, `--network` | 9 / 10 | - |
| phone ARMv7, `--bouncycastle --network` | 14 / 5 | 866 / 673 / 234 / 977 |
| phone arm64, `--background --network`, Unity 2022.3, 6.3 and 6.7 | 9 / 10 each | - |

The two Unity 6 APKs passed on their second launch. The first named `UnityPlayerActivity`, but Unity 6 projects use
`UnityPlayerGameActivity` by default. `build-player.sh` now asks the device for the launcher activity, and finds the
assemblies of 6.7 in the linker's folder per CPU architecture.

`ws-suspend-resume` on API 33: `background=11.5s max-ping-gap=12.0s`, one ping in flight at the pause,
`resume-signal=yes`.

### Issues that waited for a player or a device

| Issue | Checked on | Result |
| --- | --- | --- |
| #103 | API 33, phone arm64 and ARMv7 | CONNECT proxy: HTTP/1.1 in the tunnel by default, h2 with the option on |
| #266, #989 | API 33, phone arm64 | Pause of 3 s: the request finishes. Pause over the 5 s budget: GETs are queued, a one-shot POST is cancelled and not queued. On the phone the WorkManager job ran and is gone after the replay or the dispose. iOS not run |
| #531 | all | Next connect after a cancelled read: 0.5 to 3.9 ms |
| #554, #1950 | phone arm64 and ARMv7 | Clock and rate limiter tests pass. `Stopwatch` equals `uptimeMillis`: it stops while the phone sleeps, so a pause gets longer, never shorter |
| #580 | all IL2CPP players | windows-1252 comes from the package's own table; other legacy code pages are missing and `TryGetCharsetEncoding` returns false |
| #717 | API 33, link really cut | Probe on (default): the request on the dead connection ends after 10.6 s with a 200 over a new one. Probe off: GET 20.6 s, POST fails after 19.9 s |
| #825, #1621 | Linux, API 33, phone | `[fe80::...%25<number>]` works for HTTP and WebSocket. **An interface name as the zone fails** with `Invalid arguments` |
| #905 | all | `Cancel()` during a BouncyCastle handshake returns within 1.8 ms |
| #952 | all | Startup sweep of 300 files: at most 0.4 ms on the main thread, 9 to 94 ms on the pool |
| #1128 | all | `SendAsync` of 1 MiB blocks the caller 41 to 54 ms compressed, 1 to 6 ms uncompressed (medians) |
| #1497 | Windows, Linux, API 33, phone | Android and Linux: paths up to 262 characters work. **Windows Mono and IL2CPP: 255 to 259 characters fail** with `DirectoryNotFoundException`, because the `.part` path passes 260 |
| #1628 | Linux, API 33 (strace), phone | `fsync` before each rename with the flush on, none with it off. Restart over a leftover `.part` works |
| #1812 | all | Managed bytes per pending SAEA read, without / with a cancellable token: Mono 243 / 963, IL2CPP 64-bit 212 to 218 / 932, 32-bit 109 / 477 |
| #865, #1016 | phone arm64, Unity 2022.3, 6000.3.26f1, 6000.7.0f1 | A build with `TURBOHTTP_BACKGROUND_NETWORKING` contains the worker class, WorkManager and its manifest entries, and the smoke passes |
| #1970 | Linux containers, Unity 2022.3 and 6.7 | A private CA is trusted only from the system bundle file; CoreCLR also takes the hashed directory, `SSL_CERT_FILE` and `SSL_CERT_DIR`. Table in platform.md |
| #861 | arm64 release build | The APK is 179,919 bytes (1.5%) smaller, `libil2cpp.so` 3.5% |

### Suspend cycles on the phone

The two full runs froze the process in 9 of 9 cycles, the third in 4 of 4.

- **Real sockets:** the first GET after each resume is a 200 in 315 to 369 ms, and the wss echo works 12 of 12
  times (three runs).
- **Keep-alive:** the connection stayed open through all 10 freezes. One freeze of run 1 and none of run 2 started
  with a Ping outstanding, so run 2 fails the test's precondition (#2002, new).
- **#1314 is explained: the server closes the connection, because the test sends a PING every second.** The held
  download failed in 4 of 4 cycles of run 1 and 3 of 4 of run 2. In run 2 the app's sockets were recorded. In the
  first cycle the server's FIN arrived 24 s after the download was opened, about 19 s before the freeze. In the
  second, 53 bytes and the FIN arrived after 24 s. That is the size of an encrypted `GOAWAY` with `too_many_pings`. A
  script without TurboHTTP that pauses the same download gets exactly that `GOAWAY` after 23 PINGs, at an interval of
  1, 2, 5 and 10 s. At the default of 30 s it does not: the server resets the paused stream after 240 s, with and
  without PINGs. The test now sends one every 3 s: in a third run the held download survived 4 of 4 freezes.

### Unity 6.7 on Linux and Windows (#1968, #1969, #1973)

Unity 6000.7.0f1, x64. Linux is Ubuntu 24.04.5 under WSL2, kernel 6.18.58.1-microsoft-standard-WSL2.

| Run | Total | Passed | Failed | Skipped |
| --- | --- | --- | --- | --- |
| Linux Mono | 10816 | 10764 | 19 | 33 |
| Linux IL2CPP (High) | 10816 | 10762 | 21 | 33 |
| Linux CoreCLR, filtered | 2397 | 2373 | 7 | 17 |
| Windows CoreCLR, filtered | 2397 | 2371 | 9 | 17 |

- The failures are #1719 (3, Mono only) and 26 tests that fail for reasons in the tests (#1996, new).
- On both CoreCLR players `SslStream` reports ALPN and HTTP/2 runs over it, with TLS 1.3. Expired, untrusted and
  wrong-host certificates are refused.
- `TlsNegativeSuiteTests` on CoreCLR: Linux 36 of 36, Windows 34 of 36 (the two TLS 1.1 cases, a limit of the tests,
  #1996). `SslStreamProviderTests`: 9 of 9 on both.

### #1719

- 57 failures in all: 32 on Linux and 25 on the phone. This counts the runs of the table, three Linux Mono full runs
  (2, 4 and 8 failures) and three Linux HTTP/2 runs (0, 0, 1) with a longer failure message, two phone HTTP/2 runs
  with it (0, 1), and Unity 6.7 Mono (3).
- In the 16 failures with the longer message, nothing was queued in the thread pool: 0 items in the global queue and
  the worker queues, 3 to 20 of 200 workers busy. An `await` is not resumed after the task or wait behind it has ended
  by cancellation: 12 times in the read loop, once each in the maintenance and the keep-alive loop, twice in the last
  release step. The cause is not known.
- In one failure of 1922f40c a `Cancel()` call did not return within 10 s: the read loop had cancelled the connection
  itself, and the token's remaining callbacks never ran.
- Ruled out: that throwing an exception hangs (about 5.6 million throws, at most 83 ms each).

### Not run

- **iOS and macOS:** no Mac on this host.
- **A real switch from Wi-Fi to mobile data (#1284):** the phone has no mobile service.
- **A phone with a 32-bit system, Linux on real hardware, Linux Dedicated Server and Arm64.**
- **UniTask on a player and the samples:** last run on 2026-12-26 and 2026-12-25.
