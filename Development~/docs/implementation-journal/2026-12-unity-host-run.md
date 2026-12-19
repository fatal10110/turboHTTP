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

`platform_matrix.py --fresh --gate` over the six Android result files exits 1:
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

Not run:
- EditMode, the unfiltered Editor PlayMode suite, ExternalNetwork, UniTask and the Windows players.
- The phone at Stripping Low, the phone network-change row, the Linux player, and the Mac and iOS rows.
