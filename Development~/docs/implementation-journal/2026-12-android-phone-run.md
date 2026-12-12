# 2026-12: Android phone rows left in the #99 matrix (#1284, #1289, #1132, #1184, #607, #141)

2026-12-12, main cf8c25c. OnePlus 7 (GM1903), Android 12 / API 31, arm64, Unity 2021.3.45f2, IL2CPP,
Managed Stripping High, `run-device-tests.sh --serial <phone> --integration --filter ...` (filtered runs: they
are not certification matrix input). Android IL2CPP package code is unchanged since the full-suite phone runs of
2026-11-28 (da42982), so the full suite was not repeated.

## Drivers

Run by hand from a local script; porting them into the runner is a follow-up (see the PR).

- **Freeze:** the test player is a debuggable APK, so no root or reboot is needed. On each
  `TURBOHTTP_SUSPEND_READY cycles=<n> [bg=<s>] [gap=<s>]`, per cycle: wait `gap` (20 s real-socket test,
  6 s keep-alive test), `input keyevent KEYCODE_HOME`, wait 1 s, `run-as com.turbohttp.devicetests kill -STOP
  <pid>`, check `/proc/<pid>/stat` reads `T`, wait `bg` (30 s / 10 s), `kill -CONT`, `am start` the activity,
  wait for `TURBOHTTP_SUSPEND_RESUMED`. The smoke player is not debuggable: `build-player.sh --suspend` still
  has no freeze method on this phone.
- **Radio:** on `TURBOHTTP_NETWORK_STEP`, `cmd wifi set-wifi-enabled disabled|enabled` and
  `cmd connectivity airplane-mode enable|disable`. adb runs over USB. Both were restored afterwards.
- Run the driver with the same adb as the runner (the 2021.3 editor's). A different adb version restarts the
  server and drops the driver's logcat.

## Results

| Run | Selection and code | Result |
| --- | --- | --- |
| A | suspend tests, `Loop384`, TLS public-host and provider tests; clean cf8c25c | 47 tests: 44 passed, 1 skipped (`[env]` SslStream ALPN), 2 failed because the freeze driver did not run (driver defect, not a product result) |
| B | same APK as A | 47 tests: 45 passed, 0 failed, 2 skipped (`[env]` SslStream ALPN; `expired.badssl.com` over BouncyCastle: TCP connect timeout) |
| C | network and real-socket suspend; cf8c25c plus two local, uncommitted test edits | 2/2 passed |
| D | `Loop384` only; new build of clean cf8c25c | 4/4 passed |
| E | a temporary, uncommitted cipher benchmark (below) | 1/1 passed |

The edits in run C: `DeviceRealSocketSuspendResumeTests` logs the exception message of a failed held download;
`DeviceNetworkChangeTests.SameClients_*` replaces the cellular step (below). **Run C's result XML lists the
network test under its committed name; it is not a pass of the committed test.**

### Retry loops (#1184, #364)

The four `Loop384_*` tests (NetworkStream and SAEA, one and two silent idle connections) passed 200/200 in runs A
and B (same APK) and D (new build): 3 launches, 200/200 each. This is an arm64 phone, not the Android emulator #1184
names.

The iOS simulator half (#1184 criterion 2) ran on 2026-11-23 and was recorded only on the issue; kept here:
iPhone 17 Pro simulator, iOS 26.4 (x86_64 under Rosetta 2), Unity 2021.3.45f2, IL2CPP, Managed Stripping High,
on an Apple M2 with macOS 26.7.1; one build, three launches, both SAEA loops and both NetworkStream loops
200/200 in every launch. That build carried a local copy of the variants, logically identical to #1270.

### WebSocket keep-alive across suspension (#1132), run B

`DeviceSuspendResumeTests`: 5 process freezes, 3 started with a Ping outstanding, longest 31.7 s (one thaw was
delayed by a host interop error; the others about 10 s), `grace-waits=0`, `liveness-extensions=0`. The
connection stayed open through every resume. The peer is in memory, as on iOS.

### Real sockets across suspension (#1289)

`DeviceRealSocketSuspendResumeTests`, 4 freezes of 30 s per run:

| Run | First GET on the pooled h2 connection | wss | Held h2 download after resume |
| --- | --- | --- | --- |
| B | 200 in 192-209 ms, 4/4, no retry | echoed 4/4 | delivered in 2 cycles; failed with `NetworkError` in 1-2 ms in 2 (message not logged) |
| C | 200 in 220-357 ms, 4/4, no retry (the connection was no longer pooled after the first resume) | echoed 3/3; closed after the first resume and reconnected (`SocketException`/`ConnectionClosed`) | failed with `NetworkError` in 1-2 ms in 4/4: `No close_notify alert received before connection closed` |

The test accepts a fast failure and nothing hung. The held stream did **not** survive every freeze on this phone
(2 of 8 cycles), while it survived 4 of 4 on the iPhone (#1289, 2026-11-24). In run C the connection was closed
from outside without `close_notify`; which side closed it was not established.

### Network change (#1284), run C, partial

The phone has no mobile service, so the Wi-Fi to cellular step did **not** run. The local variant ran: Wi-Fi off,
Wi-Fi on, Airplane Mode on, Airplane Mode off, with one SslStream and one BouncyCastle client kept throughout.

| Phase | SslStream | BouncyCastle |
| --- | --- | --- |
| Wi-Fi | 200, 518 ms | 200, 400 ms |
| Wi-Fi off | `NetworkError`, 25 ms | `NetworkError`, 16 ms |
| Wi-Fi on | 200, 408 ms (first attempt) | 200, 342 ms (first attempt) |
| Airplane Mode on | `NetworkError`, 25 ms | `NetworkError`, 21 ms |
| Airplane Mode off | 200, 353 ms (first attempt) | 200, 338 ms (first attempt) |

### TLS versions (#607)

Runs A and B, www.google.com: `SslStream` TLS 1.2, BouncyCastle TLS 1.3.

### Heartbeat stall flags

`STALL SUSPECTED (main thread blocked)` appears during the `Loop384_*` tests: they are synchronous `[Test]`
methods that hold the main thread for about 50 s each (main probe max about 200 s, pool probe under 10 ms).
`STALL SUSPECTED (guest stall)` in the suspend tests is the intended freeze.

### Cipher throughput (#141), run E

A temporary `[Explicit]` test encrypted 16 KiB records for 3 s per cipher, twice, on one thread, with the engines
the BouncyCastle backend uses on ARM (`AesLightEngine` under `GcmBlockCipher`, `BcChaCha20Poly1305`). Unity test
players are development builds, and only encryption was measured.

| Cipher | Encrypt, MiB/s (rounds 1 and 2) |
| --- | --- |
| AES-128-GCM | 16.8, 16.7 |
| AES-256-GCM | 15.0, 14.9 |
| ChaCha20-Poly1305 | 71.9, 71.9 |

This supports #141 decision G (offer ChaCha20 first). A server that picks AES-GCM anyway caps a BouncyCastle
connection near 15 MiB/s of record encryption or decryption on this phone, if decryption costs about the same
(not measured).
