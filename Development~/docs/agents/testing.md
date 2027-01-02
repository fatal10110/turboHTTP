# Testing guide

Load when writing or running tests, or when a Unity test run misbehaves. Gate commands and CI are
in `tooling.md`.

## Layout

- `Tests/Runtime/` (`TurboHTTP.Tests.Runtime.asmdef`, references every runtime module) and
  `Tests/Editor/` (`TurboHTTP.Tests.Editor.asmdef`). Both keep `defineConstraints:
  ["UNITY_INCLUDE_TESTS"]`, `overrideReferences: true` and `precompiledReferences:
  ["nunit.framework.dll"]`.
- One folder per area: `Core`, `Pipeline`, `Transport` (`Http1`, `Http2`, `Tls`), `Proxy`, `Middleware`,
  `Retry`, `Auth`, `Cache`, `Observability`, `Files`, `JSON`, `WebSocket`, `Unity`, `Mobile`,
  `Platform`, `Performance`, `Integration`, `Compatibility`, `Extensibility`, `Testing`, `Manual`.
- Shared helpers: `Tests/Runtime/AssertAsync.cs`, `Tests/Runtime/Support/`, `MockTransport` and
  `RecordReplayTransport` (TurboHTTP.Testing), the HTTP/2 duplex-stream harness used by
  `Tests/Runtime/Transport/Http2/Http2ConnectionTests*.cs`.
- Allocation gates: `Tests/Runtime/Performance/StreamingAllocationGateTests.cs`,
  `Phase19AllocationGateTests.cs` with baselines in `Tests/Benchmarks/`. The streaming gates measure through
  `AllocationMeter` (the per-thread counter only where it counts the thread exactly, else the "GC Allocated
  In Frame" counter; IL2CPP 2021.3 rounds the per-thread counter to 4 KiB and includes other threads), judge
  the smallest of five isolated rounds against an `AllocationBudget` per profile (optimized editor,
  unoptimized Mono player, unoptimized IL2CPP player: Test Runner players compile without optimization,
  #438), and skip with `[env]` when idle frames could explain the excess.

## Writing tests

- A behavior change comes with a test that fails without it. Protocol, concurrency and
  cancellation fixes drive the hostile byte sequence or interleaving (cancel mid-frame, CONTINUATION
  flood, window decrease, EOF mid-headers) through the real code path. Do not re-implement the logic
  under test inside the test and assert on your own copy.
- Deterministic only: no wall-clock sleeps as synchronization, tolerances on scheduler-dependent
  counts (a storm test asserting ≥250 saw 249). Use `CancelAfter`, completion sources, virtual time.
- "No error was logged" in `Tests/Runtime` is asserted with `ErrorLogRecorder` (`includeWarnings: true`
  when a warning must fail too), never `LogAssert.NoUnexpectedReceived`: that also fails on a `[Log]`
  line, such as the device runner's heartbeat (#1721; `check_repo.py logassert`). `LogAssert.Expect`
  stays fine, and a test that waits for a log from another thread waits on the recorder.
- `ByteArrayPool.GetDiagnostics().ActiveCount` is process-wide and drops when a finalizer abandons an array
  that an earlier test never disposed, so a collection between two reads fails a correct test (#1988). Call
  `PoolLeakCheck.DrainFinalizers()` in `[SetUp]` or before the first read, or derive from
  `PoolLeakCheckedFixture` (`check_repo.py poolbaseline`).
- A test that verifies an unknown root against the platform trust store holds every place for a Windows root
  download with `NoWindowsRootDownloads` (`Tests/Runtime/Transport/Tls/`), so it stays off the network on
  Windows (#938). There each such verification waits the 3 s of `RootDownloadWait` before it rejects; this has
  not been run on Windows.
- In a partial class, a static field built from another static field stands below it in the same file. The
  order across files is the compiler's file order, which differs between Unity 2022.3 and 6.7 (#1996).
- The linker of Unity 6.7 removes `[Preserve]` and `[AlwaysLinkAssembly]` themselves from an IL2CPP player
  (#1996): assert stripping roots through `StrippingRoots`, and a hook's effect through `PlayerStartupState`
  (`Tests/Runtime/Support/StrippingRoots.cs`).
- Unity 2022.3's NUnit profile:
  - no `async Task` test methods ("Method has non-void return value"): write `void` tests that wrap
    the body in `AssertAsync.Run(...)`;
  - no `Assert.ThrowsAsync`: use `AssertAsync.ThrowsAsync`; it matches the exact exception type, so
    catch base types by hand;
  - run async helpers through `Task.Run`; Unity's synchronization context does not pump in tests and
    deadlocks;
  - never call another test method from a test (it skips SetUp/TearDown).
  - no `[NonParallelizable]`, `Assert.Multiple` or `Assert.*Async`: they are
    missing from `com.unity.ext.nunit` 1.0.6 and break compilation of the whole test assembly
    (`check_repo.py unitynunit` enforces this, since PR CI cannot compile Unity tests without a
    license).
- Code must compile against Unity's .NET Standard 2.1 profile, which lacks `Encoding.Latin1`,
  `ReadOnlySequence<T>.ToArray()`, span-based `Encoding.GetBytes`, `Environment.TickCount64`,
  `ValueTask.FromException<T>` (use `new ValueTask<T>(Task.FromException<T>(…))`),
  `Assert.IsNotSame`, `out` parameters in async methods, and other .NET 5+ APIs. The shadow build
  catches most of these before CI.
- Unity Mono behaves differently from .NET 8, so a green .NET harness (the `unit` job below) proves
  logic only: `GZipStream` does not throw on truncated input, `NetworkStream.ReadAsync` ignores
  cancellation tokens, duplex test streams complete synchronously, `CertificateRequest` is unavailable,
  and continuations Mono runs inline may still be queued on .NET. Tests that depend on these run in the
  host-editor Unity runs and are excluded from `unit` by name.
- A Unity-free test (no `UnityEngine`, `UnityEditor` or `[UnityTest]` in its file) runs on every PR in the
  `unit` job, so it must also pass on .NET 8. Keep engine calls out of shared helpers, or the helpers'
  users drop out of `unit` (see "Unity-free unit job").
- Tests also run as iOS/Android players (the device runs under "Host-editor gates", #99), where
  `AllowCleartext` defaults to false (#85). A test that sends `http://` through `RawSocketTransport`
  opts in with `AllowCleartext = true` on `UHttpClientOptions`, or with
  `TestHelpers.AllowLoopbackCleartext(request)` for a request dispatched straight to the transport
  (#321). Every test that connects to `ws://` opts in, mock transports included, because the connection
  checks the policy before it calls the transport (#1649): call `AllowLoopbackCleartext()` on its
  `WebSocketConnectionOptions`, or on the `UHttpClientOptions` when it connects through the client. Only
  tests of the policy itself set `AllowCleartext` directly on WebSocket options. The default is true
  everywhere else, so a missing opt-in shows only on a device or, for a Unity-free test, in the
  `unit (mobile-cleartext)` job (#1917, "Unity-free unit job"). A `[UnityTest]` or a test that names
  an engine type is not in that run: check its opt-in by hand.
- Player-safe test data (#321): write files under `TestTempPath.Root` or `TestTempPath.NewDirectory`
  (`Tests/Runtime/Support/TestTempPath.cs`), never `Path.GetTempPath()`, which is the unwritable
  `/data/local/tmp` in an Android player. A member a test reaches by
  reflection needs `[Preserve]` in its runtime assembly (a `link.xml` under `Tests/` is not read).
  Gate a test on a platform with `TestRequirements.IgnoreEnvironment` (`[env]` prefix), never by
  letting it fail.
- The Unity Test Framework does not yield between synchronous `[Test]`s, so a fixture with many of them holds
  a player's main thread, and a device run flags a long enough stretch as
  `STALL SUSPECTED (main thread blocked)`. The split-read
  HTTP/2 fixtures give one frame back after every test (#1724): a `[UnityTearDown, Preserve]` coroutine with
  `yield return null`, in its own partial file (`Http2ConnectionSplitReadTests.Frames.cs`) because a file that
  names the engine drops out of the `unit` job. `[Preserve]` because stripping could remove it without any error.
- Three kinds of test data do not survive an IL2CPP build, so the test fails only there, or passes
  without testing its case (#1514, #1906):
  - a NUL at the end of an attribute string is dropped: move the string out of the attribute, into a
    method body or a `static readonly` source field (a literal there keeps its NUL);
  - a lone surrogate in a string literal is not kept: get it from a call, `new string((char)0xD800, 1)`.
    `"x" + (char)0xD800` and `"x" + '\uD800'` do not work: the compiler folds each into one literal.
    `check_repo.py playerdata` finds the NUL in an attribute and the surrogate written in a literal;
  - managed stripping at High removed `TestCaseSource` methods that only `nameof` named, in
    `TurboHTTP.Tests.PublicApi` (NUnit says "No arguments were provided"): use `[TestCase]` values
    there, or `[Preserve]` the method. Nothing checks this one.
- `AssertAsync.Run`/`ThrowsAsync` wait for the body with a bound (`AssertAsync.DefaultBound`,
  5 minutes; overloads take a shorter one) and fail with `AssertAsyncTimeoutException`, so a hung
  body fails one test instead of freezing the player run (#330). Direct
  `Task.Run(...).GetAwaiter().GetResult()` has no bound: use `AssertAsync`.
- When the transport is right and a test is wrong (e.g. an over-sending flow-control peer), fix the
  test to model a compliant peer; never relax timeouts to make a test pass.
- Tests that need the public internet carry `[Category("ExternalNetwork")]`; very slow or
  >100 MB tests carry `[Explicit]` plus `Integration` or `Performance`. No CI job runs Unity (`unit` runs
  the Unity-free tests on .NET 8 and skips `ExternalNetwork`); the `ExternalNetwork` category runs in the host editor (`run-tests.sh --category ExternalNetwork`, see
  "Host-editor gates"), never as a gate on a PR.
- Tests are not exempt from ownership rules: dispose clients and responses (`using var`), and say so
  in a comment when a test deliberately disposes early.
- Do not encode a known bug as expected behavior; if a fix lands later, the test must change with it
  (e.g. retry tests currently assert `Retry-After` may exceed `MaxDelay`, #54).
- Renaming or removing a public type: grep `Runtime/`, `Editor/` and `Tests/` in the same change; the
  Editor monitor and tests broke on the 22.x clean break.

## Running Unity tests

- `'./Tools~/unity/run-tests.sh' --platform EditMode|PlayMode --filter <regex>` syncs the package
  into a cached temp project and runs Unity in batch mode. EditMode runs with graphics (editor-window
  tests need them).
- "Scripts have compiler errors" aborts the whole run and hides every test result. Fix compile errors
  first (typical after a rewrite: missing `using System.Threading`/`.Tasks`/`.Collections.Generic`,
  `Task`/`ValueTask` overload ambiguity, new constructor parameters), then re-run: hidden failures
  show up only after the compile fix.
- Runtime tests run in PlayMode; an EditMode run against `TurboHTTP.Tests.Runtime` discovers 0 tests.
  Any run in which no test ran (that, or a `--filter` that matches nothing) exits 4 (#903), so a scoped
  run that passes ran at least one test; still check that the total matches what the filter should select.
- **UniTask adapters (#311).** `TurboHTTP.Tests.UniTask` (`UniTaskCancellationTests`) compiles only
  when the project has `com.cysharp.unitask`, which the test project does not install by default.
  Run it with `--with-unitask`, which adds UniTask from the Cysharp git repository at the tag pinned
  in `Tools~/ci/unitask_pin.py` (needs git and github.com):
  `'./Tools~/unity/run-tests.sh' --platform PlayMode --with-unitask --filter 'UniTaskCancellationTests'`.
  These are PlayMode tests. The script exits 2 when `Packages/packages-lock.json` resolved a commit
  other than the pinned SHA, and 4 when no `TurboHTTP.Tests.UniTaskAdapter` test ran (an EditMode run,
  or a filter that matches none). A run without the flag removes the package again. Unity resolves git
  packages only when git is on the editor host's PATH (it says "No 'git' executable was found"; the
  Windows host editor has none today). Without git, pass `--with-unitask=local`: it installs the same
  pinned commit from the SHA-verified checkout the shadow build fetches (git in WSL), copied next to the
  test project as a `file:` package, and the lock must then name that copy. The shadow build
  in `check.sh` compiles the same commit, so a compile error in the adapters already fails there
  (`tooling.md`, "UniTask pin", also for bumping the version).
- Read the skipped count in the result XML: a skip is not a pass (CONNECT tunnel tests skip today, #151).
- A journal or PR that says "Unity not run" or "isolated .NET harness only" is unverified. Record
  exactly which lane ran: EditMode, PlayMode, IL2CPP player, Linux player, device.

## Unity-free unit job (`unit`, #879)

The required check `ci` needs the `unit` job, which runs the engine-free part of `Tests/Runtime` on .NET 8
(`Tools~/unit-tests/`). It is a logic gate on every PR, not a replacement for the Unity runs.

- **Selection is automatic.** `TurboHTTP.UnitTests.csproj` (target `SelectUnityFreeTests`) compiles every
  `Tests/Runtime/**/*.cs` whose text mentions none of `UnityEngine`, `UnityEditor`, `UnityTest`; a new
  Unity-free file is picked up without editing anything. The build prints the counts (`unit: N files
  selected, ...`).
- **Exclusions are explicit and commented.** Whole files: `UnitExclude` in the csproj (today
  `Tests/Runtime/Unity/**`, whose tests create engine objects). Single tests: `excluded-tests.txt`, one fully
  qualified name per line with the reason above it. A test that fails only on .NET is fixed when it is a
  test or product defect; otherwise it is excluded with a follow-up issue named in the comment.
  `UnitHelper` force-includes the few shared helpers that mention `UnityEngine` but whose engine call the
  harness never reaches (`TestTempPath`, `BoundedShutdown`).
- **Environment.** The editor shadow variant's DLLs and defines (`UNITY_EDITOR`, `UNITY_INCLUDE_TESTS`,
  the opt-in `TURBOHTTP_BOUNCYCASTLE`/`TURBOHTTP_BACKGROUND_NETWORKING`), NuGet NUnit 3.14 (the suite is
  written to Unity's NUnit 3.5 subset, which `check_repo.py unitynunit` enforces), assembly name
  `TurboHTTP.Tests.Runtime` (the modules' `InternalsVisibleTo`), and ICU globalization (the IDN host tests
  need it). `Tools~/unit-tests/UnitHarnessStartup.cs` runs the registrations the Editor runs at domain load
  (default transports, the JSON bridge, the BouncyCastle provider); `JsonUtilitySerializer` stays
  unregistered (native engine code).
- **Run it locally:** `'Tools~/unit-tests/run.sh'` (add `--no-shadow-build` to reuse `.build/shadow`,
  `--filter 'FullyQualifiedName~CookieJar'` to narrow, `--shard http2|rest` or `--mobile-cleartext` for one CI job).
  Exit 0 pass, 1 failure, 2 usage, 3 dotnet missing;
  TRX results in `.build/unit/results`. About 2 minutes for the tests after the build on a 4-core box.
- **Three parallel CI jobs:** `unit (http2)` runs the `TurboHTTP.Tests.Transport.Http2` namespace; `unit (rest)`
  runs every other test and the shipped-build project. `rest` is the complement of `http2`, so a new test always
  runs in one of them. `unit (mobile-cleartext)` repeats the socket tests (next item).
- **Mobile cleartext default (#1917):** `unit (mobile-cleartext)` runs `run.sh --mobile-cleartext`: only the tests that use
  a socket or a `ws://` URL, selected at compile time (#1981): `socket_tests.py` picks the files from their text
  (`--files` lists them) and writes the list the csproj compiles (`--build`: those files and the helpers they
  need; a test file compiled only for a helper type is left out by name). They run against the
  `editor-mobile-cleartext` shadow variant, where `AllowCleartext` defaults to false as on iOS and Android. A failure
  "Cleartext http:// request is not permitted" means the test needs the opt-in ("Writing tests"); do not exclude it.
  `excluded-mobile-cleartext.txt` holds only the policy's own tests. The variant's define,
  `TURBOHTTP_TEST_MOBILE_CLEARTEXT`, works only together with `UNITY_INCLUDE_TESTS` and only turns the default off,
  so no release build changes (`Tools~/ci/test_mobile_cleartext.py`).
- **Not covered here:** `[UnityTest]` coroutines, engine objects, Mono- or IL2CPP-specific behavior, the
  `ExternalNetwork` category and the `Tests/Editor` assembly. The asmdef and `link.xml` text invariants in
  `Tests/Editor` (`ModuleAutoReferenceTests`, `TurboHttpLinkerProcessorTests`) stay host-editor only; `check_repo.py`
  enforces the module dependency rules on every PR independently.

## Host-editor gates (periodic host-editor runs)

CI never runs Unity: the repository has no `UNITY_LICENSE` and will not get one (owner decision
2026-11-02, #188), so ci.yml has no `unity-tests` job and the required check `ci` covers `lint`,
`tls-interop`, `h2-interop` and `unit` (the Unity-free tests on .NET 8, above). The Unity gates are these runs in a licensed local Unity 2022.3
editor (WSL + Windows editor: `UNITY_PATH=/mnt/<drive>/.../Editor/Unity.exe`), done:

- after every lanewright run (`.lanewright/README.md`, "After a run"), before ticking a milestone's tracking issue, and
  before closing a milestone;
- otherwise once in a while (about weekly while PRs are merging), and whenever a change touches
  test infrastructure, asmdefs or `#if` platform guards.

From a clean worktree of the commit under test (e.g. `origin/main`), one Unity process at a time:

```bash
export UNITY_PATH=<Unity 2022.3.62f3 editor binary>
'./Tools~/unity/run-tests.sh' --platform EditMode                       # 1. full suites + skip gate
'./Tools~/unity/run-tests.sh' --platform PlayMode
'./Tools~/unity/run-tests.sh' --platform PlayMode --category ExternalNetwork   # 2. internet tests
'./Tools~/unity/run-tests.sh' --platform PlayMode --with-unitask --filter 'UniTaskCancellationTests'  # 2b. UniTask adapters
'./Tools~/unity/build-player.sh' --target win64-mono                    # 3. player builds
'./Tools~/unity/build-player.sh' --target win64-mono --stripping High --network   #    Mono + Stripping High (#450)
'./Tools~/unity/build-player.sh' --target android-il2cpp                #    (+ --bouncycastle; win64-il2cpp when the SDK is installed)
'./Tools~/unity/build-player.sh' --target android-il2cpp --run [--serial <id>] [--network] [--suspend]  # 4. player smoke on a device/emulator
```

A release candidate adds the certification matrix (item 8): the Win64 standalone test players
(`run-tests.sh --platform StandaloneWindows64 --backend Mono|IL2CPP`), the device and emulator runs, and
`platform_matrix.py --fresh ... --gate` over all of their result files.
Runs that answer open issues, on the host and on a device, are in the table "Open measurements" below.

1. **Full suites and the skip gate.** Only this run may omit `--filter`. `summarize_results.py` exits 4
   when a skipped test has no `#issue` or `[env]` reason, or when an unfiltered run skips more tests
   than `Tools~/unity/skip-baseline.txt` allows for its run target (`EditMode` and `PlayMode`: the
   permanent host skips, #319; `Player-Android` for `run-device-tests.sh`/`run-emulator-tests.sh`, whose
   players skip more platform-scoped `[env]` tests, #341; `Player-iOS` records the iOS simulator run, which
   no script gates yet, #365; the file lists each skip with its issue or platform reason); a filtered or category run does not apply the baseline.
   The same file keeps a `min-total <run target> <n>` line per scripted target (#903): an unfiltered run
   that ran fewer cases exits 4 and prints the shortfall, because a fixture that is deleted or compiled out
   on a target lowers the total and the skips together. Raise a minimum when a periodic run reports more
   tests; lower it only in the PR that removes tests, naming them. Any run with no test at all exits 4. Lower the baseline in the same PR that removes skips; never raise it to make a
   run pass, and list any justified raise in the file with its test and reason. `check.sh` enforces the static half (`ignores`: an `Ignore` needs an
   `#issue` or `[env]` reason).
2. **ExternalNetwork run (#115, #263).** Needs the public internet. `--category ExternalNetwork` implies
   `--integration`: the script defines `TURBOHTTP_INTEGRATION_TESTS` in the test project for that run
   so the internet blocks guarded by it compile (TLS integration, BouncyCastle/SslStream provider and
   TCP pool tests), and removes the define again on every other run, so scoped runs never compile
   them. A failing test is fixed, or becomes `TestRequirements.IgnoreEnvironment(...)` / an
   `Assert.Ignore("#<issue> ...")`; it is never left red. The two loopback tests behind the same define
   (`Parse_ReadToEnd_ExceedsMaxBodySize_ThrowsIOException`, a 100 MB body, and
   `RawSocketTransport_FreshConnection_IOException_NoRetry`) are not `ExternalNetwork`: run them with
   `--platform PlayMode --integration --filter 'ExceedsMaxBodySize|FreshConnection_IOException_NoRetry'`.
3. **Player builds (#273, #100).** `build-player.sh` builds Mono Win64, Android IL2CPP with and without
   `--bouncycastle`, and IL2CPP Win64 when the Visual Studio C++ toolchain is present, runs the Windows
   players and checks the linker output (BouncyCastle assemblies absent without the opt-in). The smoke
   player logs one `TURBOHTTP_SMOKE ROW <id> PASS|FAIL|SKIP <issue> <detail>` line per row (transport
   registration #1, link.xml reflection targets #8, WebSocket JSON DTO with a nested list and dictionary
   #192, OAuth refresh #67, `GetJsonCoroutine<T>` for a class and a struct #95, offline through an
   in-process transport; with `--network` one HTTPS request per TLS provider, #141/#258, and the four
   HTTP/2-over-TLS rows per provider, #1210: 2 MiB down, 1 MiB echoed up, 100 concurrent streams, a
   cancelled streaming read then 2 MiB down, against `Tools~/h2-interop/run.sh --serve`, which the script
   starts unless `TURBOHTTP_H2_ROWS_URL`/`_ROOT` name a running server; BouncyCastle must PASS over h2,
   SslStream is SKIP with a test root; the `ws-suspend-resume` row, #1132, runs only with `--suspend`, item 4)
   and one aggregate `TURBOHTTP_SMOKE PASS|FAIL` line the script requires. Mono at `--stripping High --network` is a
   required release-candidate row (#450): the offline `net-config` row runs `ServicePointManager`'s
   configuration init and `tls-sslstream` must complete a handshake with a 200, both of which fail when
   UnityLinker strips what that init creates by reflection (`Runtime/Transport/link.xml` keeps it).
   `--stripping Low|Medium` take the same path when a stripping change needs them. iOS and device
   rows stay `needs-device-validation` (#99).
4. **Android device run (#99).** With one Android device on `adb` (unlocked, screen kept on:
   Developer options → Stay awake), `'./Tools~/unity/run-device-tests.sh' [--stripping Low|High]
   [--arch arm64|armv7|x86_64] [--serial <adb serial>] [--filter ...] [--category ...]` builds the PlayMode suite
   as an IL2CPP player, installs it and runs it on the device. A full-suite run (a release candidate, #404, or a
   #99 sign-off) passes `--serial`, so the script launches the player itself and keeps the device log of the
   whole run (below). Results come back over the player connection when it works;
   otherwise (LAN or firewall: the Editor needs an inbound rule for the Private profile) the script waits
   for the XML the player writes on the device and pulls it over adb. That wait ends when the result file
   appears or the player's process is gone (three complete answers without it, 20 s apart: about a minute;
   an empty, failed or truncated `pidof`/`ps` answer counts as unknown, never as gone, #412), and is capped by
   `TURBOHTTP_DEVICE_TEST_WAIT_MIN` (default 120). A player that wrote its results but did not quit is then
   force-stopped. A run that cannot end is stopped sooner with exit **6** (#1658): not a pass, not a test failure
   and not a setup error, so rerun it. That happens when the device does not answer `adb shell echo` on
   `TURBOHTTP_DEVICE_SHELL_CHECKS` checks in a row (default 15, each bounded by
   `TURBOHTTP_DEVICE_SHELL_TIMEOUT_S`, default 30 s); when no heartbeat has named a running test
   `TURBOHTTP_DEVICE_START_WAIT_S` (default 600) into the wait; or when a started run logs no new heartbeat for
   `TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S` (default 600). A slow run that keeps logging heartbeats is not stopped,
   whatever its stall flags say. After the last two the player may still be running: stop it with `adb shell am force-stop`.
   `run-emulator-tests.sh` records 6 for that level and goes on with the others. The device log of every run is
   kept as `logcat-Android-<tag>-<ts>.txt` in the cache. It is
   polled through the wait for the device-side result file (`logcat -t <epoch time>` each check, #419). With
   `--serial` (and in every `run-emulator-tests.sh` level) that wait starts at the launch, so the log covers the
   run from the launch to the end even when the run logs more than the 16M ring buffer holds; each poll is a
   bounded foreground adb call, so no log process outlives the script. Without `--serial`, Unity deploys the
   player and holds the run; a background loop of the script polls the log while Unity runs and is stopped when
   Unity returns, or killed on Ctrl-C or any other exit, so the log is kept from the launch to the end, also when
   the results come over the player connection. A logcat without `-v epoch` (before Android 7) is polled whole
   (`logcat -d -v threadtime`) and only the lines the file does not hold yet are appended (#1817), so that log has
   wall-clock stamps. When no poll got an answer, one dump at the end takes its place, which keeps only what the
   ring buffer still holds (16M). Stall detection (#1297): the player logs a
   `TURBOHTTP_DEVICE_HEARTBEAT` line every 15 s from a dedicated thread (the longest of its 1 s waits
   `tick_max_ms`, the wait of a thread-pool work item `pool_ms` and of a main-thread post `main_ms`, available
   pool threads, thread count, the running test). After the wait, `summarize_heartbeats.py` prints a
   `heartbeat:` summary and a `STALL SUSPECTED (<kind>)` line per stalled episode: a late 1 s wait is a guest
   stall (the emulator or host paused the player), an on-time wait with a late pool probe is thread-pool
   starvation (ours: find the blocked frames). While the newest heartbeat is flagged the script saves the host
   load, `top -H` of the player and a native dump (`su 0 debuggerd -b`) as `stall-Android-<tag>-<ts>-<n>.txt`
   (at most two per run). A stall keeps the exit code; `run-emulator-tests.sh` repeats the lines per level, and
   a stalled run is rerun, not counted toward the certification gate. A
   run refuses (exit 2) to start while the player of an earlier run is still running its tests on the device
   (no result file yet), so a queued run never kills it; with `--serial`, a launch that starts no process (a
   lock screen, or a parental-control screen holding the focus) exits 2 naming the focused window, and a
   player whose process runs but never starts its tests (left behind the launcher) is relaunched once, then
   exits 2. Both verdicts need complete adb answers; an unanswered check hands over to the wait.
   `--suspend-cycles` (needs `--serial`, #1312) drives the suspend rows on a physical phone, as
   `run-ios-player.sh --suspend-cycles` does: `'./Tools~/unity/run-device-tests.sh' --serial <serial> --integration
   --filter 'DeviceSuspendResumeTests|DeviceRealSocketSuspendResumeTests' --suspend-cycles` (#1132, #1289; without
   the real-socket row, drop `--integration` and name `DeviceSuspendResumeTests` alone). On each
   `TURBOHTTP_SUSPEND_READY` (`cycles=<n>`, `bg=<s>` default 10, `gap=<s>` default 6) it runs n cycles: wait
   `gap`; HOME; wait 1 s; `kill -STOP` the player as `run-as com.turbohttp.devicetests` (no root; the test player
   is debuggable, the smoke player is not); wait `bg`; `kill -CONT`; start the activity; wait for
   `TURBOHTTP_SUSPEND_RESUMED`. Both kills are resent until `/proc/<pid>/stat` shows the expected state (a WSL
   interop error can drop a call). A READY line with `stop-on=ping` (`DeviceSuspendResumeTests`, #2002) makes the
   device send the `kill -STOP` on the next `TURBOHTTP_SUSPEND_PING_IN_FLIGHT` log line, up to 8 s after the
   resume timer was confirmed; without one the player is stopped anyway. A test that ends inconclusive because no
   freeze longer than the pong timeout started with a Ping outstanding is named, and the run exits 4: neither a
   pass nor a product failure; run it again. A cycle counts only when the state reads `T` after the STOP and again
   after `bg`; the run exits 1 when a requested cycle did not count, or when no READY line was seen (the filter selected
   no suspend test). The player is resumed on every way out, Ctrl-C included, and a timer started on the device
   resumes it 60 s after `bg` when adb is lost while it is stopped (`needs-device-validation`); no STOP is sent
   before the device confirmed that timer. The driver's adb calls are bounded to 10 s each: with a hung adb the
   resume is tried for about a minute, then the command that resumes the player is printed. Keep the phone
   unlocked with the screen on and do not touch it during the cycles. The `STALL SUSPECTED` heartbeat lines of
   the frozen cycles are the freezes themselves.
   `--arch armv7`: the whole suite no longer fits in one 32-bit process (it ran out of memory at about 1.4 GB,
   2026-12-26). Run it in three parts: `--filter 'TurboHTTP[.]Tests[.]Transport[.]'`,
   `--filter 'TurboHTTP[.]Tests[.](Performance|Testing|UnityModule|WebSocket)[.]'`, and a third filter that lists every
   other name after `TurboHTTP.Tests.` in the same form. Take the names from a full result file and check that the
   three select each test once. A filter also selects `[Explicit]` tests, so `DeviceSuspendResumeTests` fails there
   without its driver, and the `Loop384_*` tests run.
   The device-only test project (`UNITY_DEVICE_TEST_PROJECT`, never `run-tests.sh`'s `UNITY_TEST_PROJECT`)
   opts into cleartext and points `TMPDIR` at the app cache; neither touches the package. The player
   smoke runs next to it: `'./Tools~/unity/build-player.sh' --target android-il2cpp [--bouncycastle] --run
   [--serial <id>] [--arch arm64|armv7|x86_64] [--network]` checks the device on adb first (`--arch` defaults
   to its ABI, so an emulator serial gets an x86_64 APK), builds, installs (`adb install -r`),
   force-stops, wakes the screen (exit 2 on a lock screen it cannot dismiss), launches
   `UnityPlayerActivity` and polls logcat for the aggregate marker (`TURBOHTTP_SMOKE_WAIT_S`, default
   300 s, 900 s with `--network`); exit 1 on FAIL or no marker, logcat kept as `logcat.txt` in the build folder. `--apk <file>`
   reruns a built APK without Unity; `--network` (opt-in, needs the internet) adds the TLS and HTTP/2 rows
   and requires their PASS (a loopback row server is reached through `adb reverse`). `--suspend` (#1132) adds
   the `ws-suspend-resume` row (SKIP without it): a WebSocket with a 1 s ping interval and a 2 s pong timeout to
   a loopback echo server inside the player, which answers each ping after 1 s. When the row logs
   `TURBOHTTP_SMOKE SUSPEND ws-suspend-resume ready` (a ping in flight), the script presses Home
   (`input keyevent KEYCODE_HOME`), freezes the process, waits `TURBOHTTP_SMOKE_SUSPEND_S` (default 10 s, at
   least 5 s, else exit 2), thaws it and brings the app back with a launcher intent. Home alone is not a
   suspension: an API 33 emulator kept the backgrounded smoke running (`max-ping-gap=2.0s` over 46 s, #1281).
   The freeze method is chosen before the launch and printed (`freeze method ...`): `root` (`kill -STOP`, 1 s
   after Home so Unity sees the pause, then `kill -CONT` before the launcher intent, from a root shell: adbd
   already root or `adb root` allowed, as on emulator `google_apis` images but not `google_apis_playstore` or
   production phones), else `run-as` (the same signals as the app's uid; only a debuggable APK, which the smoke
   is not), else `freezer` (the cached-apps freezer is on, API 31+: the system freezes the cached app after its
   debounce and thaws it on the resume; the app is frozen for only about `TURBOHTTP_SMOKE_SUSPEND_S` minus that
   debounce while the gap check needs half of `TURBOHTTP_SMOKE_SUSPEND_S`, so set it to at least twice the
   debounce plus a margin, e.g. 30 s for a 10 s debounce; the script prints `freeze_debounce_timeout` from
   `dumpsys activity settings` and warns when the value is lower). When none works
   the script exits 2 naming each refusal. After the run it prints
   `--suspend: freeze=<method> frozen=<s>s; background=... max-ping-gap=... grace-waits=... resume-signal=...`.
   The row must PASS: the connection is still Open about 8 s after `OnApplicationPause(false)` and an echo round
   trip works (FAIL on any close, PongTimeout being the #1132 regression), and its `max-ping-gap` must be at
   least half of `TURBOHTTP_SMOKE_SUSPEND_S`, else the script FAILs the run (exit 1, "the process was not
   frozen"): a process that kept running is no evidence for #1132. Its line reports `background=`,
   `ping-in-flight-at-pause=`, `max-ping-gap=` (about the freeze when the process was frozen; about 2 s when it
   kept running), `grace-waits=`/`liveness-extensions=` (the library's keep-alive counters, read by
   reflection: the grace path) and `resume-signal=` (the resume reached the keep-alive). The server is in the same process, so
   the row exercises the ordering of timers and read completions after a process-wide freeze, not network
   delay; whether a ping is in flight at the freeze is not controlled (about half the time). Quote the row lines in the #99 journal. Never
   stop a running device run from the shell: killing Unity's process tree also kills its adb server.
   With the phone and an emulator (or several) attached, pass `--serial <id>`: Unity only builds the APK
   and the script installs and launches it on that device; `--skip-build` reinstalls the last such APK.
   `'./Tools~/unity/run-emulator-tests.sh' [--api 23,26,29,33,36] [--jobs 2]` boots one x86_64 AVD per API
   level (`turbohttp-api<N>`, wiped each boot), builds the x86_64 player once and runs the suite on each.
   It needs an SDK with `emulator` and the `default;x86_64` system images (`TURBOHTTP_EMULATOR_SDK`,
   default `<cache>/android-sdk`: `${XDG_CACHE_HOME:-~/.cache}/turbohttp`, or `%LOCALAPPDATA%\turbohttp`
   from WSL; filled with the editor's `cmdline-tools` 6.0 sdkmanager) and WHPX/KVM. Ctrl-C stops every
   lane (its run-device-tests.sh and Unity) and then the emulators. From WSL the emulators are Windows
   processes the shell cannot see: after each level and on exit the script finds `emulator.exe`/`qemu-system-*`
   by `-avd turbohttp-api<N>` (PowerShell CIM query) and stops what the console left with `taskkill /T /F`
   (`emulator-windows.sh`, #353). Before a boot it stops a `turbohttp-api*` leftover of an earlier run on that
   AVD or port, and fails the level (exit 2) naming the PID of any other emulator on its port. Emulator results cover API-level
   behavior only: x86_64, no radio, no vendor stack, so ARM/IL2CPP and network rows still need the phone.
5. **iOS simulator run (#99).** `'./Tools~/unity/build-ios-test-player.sh' [--out <dir>] [--stripping
   Low|High] [--filter ...]` builds the PlayMode suite as an IL2CPP Simulator SDK player and exports the
   Xcode project (a Windows editor cannot run it); a Mac builds it with `xcodebuild`, runs it on a
   simulator and reads `results.xml` from the app's data container. The handoff folder is local: pass
   `--out <handoff>/xcode` or export `UNITY_IOS_HANDOFF_OUT=<handoff>/xcode` (the `xcode/` folder, not the
   handoff folder itself; any other last component exits 2), and keep machine paths out of the repo,
   issues and PRs. The script removes `READY`, `DONE`
   and `out/` next to `--out` before the build and creates `READY` after the copy. The player logs
   `TURBOHTTP_DEVICE_TEST`/`_FAIL`/`_HANG` markers, rewrites `results.xml` after every fixture
   (`partial="true"`) so a hang still leaves results, and quits when the run ends. Unity 2021.3 ships an
   x86_64-only simulator player, which Apple Silicon runtimes (iOS 26+) cannot run; use a Unity 6 editor
   with iOS Build Support there (the script sets the ARM64 simulator architecture) and record the editor
   version with the results, since it is not the 2021.3 baseline. A simulator run does not replace the
   device rows (ATS, NAT64, ALPN, suspension stay `needs-device-validation`).
   On a Mac the editor and the run are on one host: `UNITY_PATH=<2021.3>/Unity.app/Contents/MacOS/Unity
   build-ios-test-player.sh --out <handoff>/xcode`, then `'./Tools~/unity/run-ios-player.sh' <handoff>/xcode
   [--full] [--launches <n>]` builds it with `xcodebuild`, installs it on the simulator (default "iPhone 17 Pro"),
   runs it until the player quits, pulls `Documents/results.xml` to `<cache>/results-iOS-sim-<ts>.xml` and
   applies the `Player-iOS-2021.3`/`Player-iOS` gates (`--full` for an unfiltered build). A physical device:
   build with `--team <Apple team id>` (a signed device build; the bundle id carries the team so a free
   personal team can provision it), then `run-ios-player.sh <handoff>/xcode --device <udid> --team <id>`
   (`xcrun devicectl list devices`). `--suspend-cycles` drives `DeviceSuspendResumeTests` (#1132): it
   backgrounds the app (Settings) and brings it back after the player logs `TURBOHTTP_SUSPEND_READY`
   (`cycles=<n>`, and optional `bg=<s>` background time and `gap=<s>` after each resume). An inconclusive suspend
   test is named and fails the launch (exit 1): iOS chooses the moment of the freeze, so the driver cannot aim at a
   Ping. With `--integration --filter DeviceRealSocketSuspendResumeTests` it drives the real-socket row (#1289): a pooled HTTP/2 connection
   and a wss connection to public servers across four 30 s suspensions.
   Network rows (#99): build with `--integration --filter 'DeviceNetworkChangeTests.SameClients'` and run on a
   phone with cellular data. The instruction for each step is shown on the screen (Wi-Fi off, Airplane Mode on,
   Airplane off + Wi-Fi on), and each step starts when the route changes. With `--filter
   'DeviceNetworkChangeTests.Nat64'` on a DNS64/NAT64 Wi-Fi network (macOS Internet Sharing, Option-click,
   "Create NAT64 Network"), the run checks a name and an IPv4 literal on both backends.
   The iOS 26.4 simulator keeps a backgrounded player's process running (only the player loop stops), so a
   suspension is only real on a device: `DeviceSuspendResumeTests` ends inconclusive on the simulator by design, and
   the driver fails the launch.

   **iOS suspend/resume row (#1132), by hand** (the automated device row is `--suspend-cycles` above). `build-player.sh` has no iOS target and the test player
   does not background itself, so the `ws-suspend-resume` row (item 4) runs from the player smoke built in
   the Mac's editor (2021.3 with iOS Build Support; Unity 6 on Apple Silicon, as above):
   1. Copy `Tools~/unity/player-smoke/` into `Assets/TurboHttpSmoke/` of a throwaway project that
      consumes this package (the `testproj/` a `build-player.sh` run leaves in its cache has it already;
      never the iOS test project, which this smoke would quit). Switch to iOS, set the bundle identifier
      `com.turbohttp.playersmoke`, Managed Stripping Level High and Target SDK Simulator SDK, build, and
      build the exported Xcode project for a booted simulator (`xcodebuild ... -sdk iphonesimulator`).
   2. `xcrun simctl install booted <app>`, then start it with the option and its console:
      `SIMCTL_CHILD_TURBOHTTP_SMOKE_SUSPEND=1 xcrun simctl launch --console-pty booted com.turbohttp.playersmoke`
      (the environment variable reaches the player as `TURBOHTTP_SMOKE_SUSPEND=1`; the
      `-turbohttpSmokeSuspend` argument after the bundle id works too where the player sees launch
      arguments). The `ws-suspend-resume` line reads `SKIP ... suspend off` when neither reached it.
   3. When the console prints `TURBOHTTP_SMOKE SUSPEND ws-suspend-resume ready`, go to the Home screen
      (Simulator: Device → Home, Shift-Command-H), wait at least 10 s (longer than the 2 s pong
      timeout; iOS suspends a backgrounded app within seconds), then bring the app back by tapping its
      icon (or the App Switcher). Do it within 180 s of the ready line, or the row FAILs as never resumed.
   4. About 10 s later the console prints `TURBOHTTP_SMOKE ROW ws-suspend-resume PASS|FAIL #1132 ...` and the
      aggregate line. PASS needs the connection still Open and an echo round trip; record the whole row
      line (`background=`, `ping-in-flight-at-pause=`, `max-ping-gap=`: about the background time when the
      app was suspended, `grace-waits=`, `resume-signal=`) with the simulator runtime and editor version.
      A `max-ping-gap` of about 2 s means the app kept running in the background (#1281): no evidence
      for #1132, whatever the row says.
      Repeat a few times for a run with `ping-in-flight-at-pause=yes`.

   An iPhone follows the same steps: install from Xcode, set `TURBOHTTP_SMOKE_SUSPEND=1` in the scheme's
   environment (or launch with `xcrun devicectl device process launch` and that variable), read the lines in
   Console.app filtered on `TURBOHTTP_SMOKE`, and background the app from its Home screen. A debugger
   attached by Xcode can keep the app from being suspended, so start it without one (or detach before
   pressing Home). Simulator and device runs are recorded as `needs-device-validation` evidence on #1132
   until a device run is in the journal; the steps are confirmed on the first run.
6. **Certification matrix (Phase 15.6, #105).** `UnityReliabilitySuiteTests` (dispatcher flood,
   cancel-before-drain, the domain-reload transition), `UnityStressSuiteTests` (texture and audio
   bursts) and `UnityPerformanceBudgetTests` are the certification suites. Their budgets live in
   `Tests/Runtime/Unity/ReliabilityBudgets.cs`, per profile (`editor`, `standalone`, `mobile`; the mobile
   values are estimates until device runs, #99). Frame time is the dispatcher's measured per-frame
   drain (`MainThreadDispatcher.GetDrainStats`), never a sleep. Each budget prints one line in the
   test's NUnit output: `TURBOHTTP_METRIC name=<id> value=<n> budget=<n> unit=<u> profile=<p> result=pass|fail`.
   After the runs, collect the result XMLs from the runners' cache folder into the matrix:
   `python3 'Tools~/unity/platform_matrix.py' <cache>/results-PlayMode-<ts>.xml <cache>/results-Android-High-x86_64-api33-<serial>-<ts>.xml`.
   `run-tests.sh --platform StandaloneOSX --backend Mono|IL2CPP` does the same with a Mac editor
   (`results-StandaloneOSX-<backend>-<ts>.xml`, the `standalone-macos` cell).
   `run-tests.sh --platform StandaloneWindows64 --backend Mono|IL2CPP` (#404) writes
   `results-StandaloneWindows64-<backend>-<ts>.xml`, which fills `standalone-windows`; a Linux player's
   `results.xml` (item 7) takes `--set target=StandaloneLinux64 --set backend=<Mono|IL2CPP>`.
   It writes `TestResults~/unity-platform-matrix.json` (gitignored; `--out` elsewhere) and prints a
   summary for the PR or journal. The runners' file names give each row its target, backend,
   stripping, arch and API level; anything else takes `--set key=value` (an iOS simulator
   `results.xml`: `--set target=iOS --set backend=IL2CPP --set device=simulator --set unity_version=<editor>`).
   Rows already in the file stay unless a new row has the same id (`--fresh` starts over); `--gate`
   exits 1 when a cell is `fail` or `incomplete`. The cells are fixed and their ids stable (schema
   `turbohttp.unity-platform-matrix` version 1; fields are only added): `editor-editmode-mono`,
   `editor-playmode-mono`, `standalone-*`, `android-il2cpp-arm64`, `android-il2cpp-x86_64-emulator`,
   `ios-il2cpp` and `webgl`. A cell no row reached reads `not-run`, `needs-device-validation` (arm64
   phone, iOS, macOS) or `policy-disabled` (WebGL: no socket transport). A cell that ran lists the
   certification suites it missed; a certifying cell (every cell but EditMode) whose rows passed
   without all of them reads `incomplete`, not `pass` (a `--filter` run certifies nothing). Its unit
   tests (`Tools~/unity/test_platform_matrix.py`) run in `check.sh --full`. CI does not build the matrix: it has no Unity license (#188).

7. **Linux standalone player (Mono, #423, #1524; IL2CPP, #1968).** Build it with one command from a clean checkout:
   `UNITY_PATH=<2022.3 editor with Linux Build Support (Mono) or (IL2CPP)> './Tools~/unity/build-linux-test-player.sh'
   [--backend Mono|IL2CPP] [--out <dir>] [--filter <regex>] [--category <name>] [--integration]`. The Test Runner builds the player in its
   own project (`UNITY_LINUX_TEST_PROJECT`, default `<cache>/linux-testproj`) with `TURBOHTTP_BOUNCYCASTLE`,
   incremental GC off, stripping Disabled (Mono, the default) or High (IL2CPP) and the results callback that quits the player, and does not run it.
   `--out` (default `~/.cache/turbohttp/linux-test-player`) receives `TurboHttpTests.x86_64` and its data folder;
   the script prints the run command. From WSL it takes a Windows `Unity.exe` too (exit 5 on an interop outage).
   It exits 2 when the build fails or the built player still has incremental GC on, 3 without Unity or the module.
   Run it with `'./Tools~/unity/run-linux-player-tests.sh' [--out <dir>] [--attempts <n>] <player folder | .x86_64 binary>`.
   **GC crash (2022.3.62f3, WSL2).** With incremental GC on, the Mono player died with SIGSEGV in the Boehm GC
   (`GC_mark_from`) in 2 of 2 launches: one while the Test Runner built the test tree, before any test ran
   (#423), and one mid-run, about 5460 tests in, during the results callback. With incremental GC off the one
   launch ran the suite to the end. (On 2021.3 the pre-run crash showed in 10 of 140 launches with incremental GC
   on, 0 of 140 with it off, also with every TurboHTTP startup hook removed.) The runner relaunches only a launch
   that crashed before `started` (the log has `Caught fatal signal` and no `TURBOHTTP_DEVICE_RUN started`), up to
   `--attempts` launches in all (default 3, env `TURBOHTTP_LINUX_PLAYER_ATTEMPTS`;
   `TURBOHTTP_LINUX_PLAYER_TIMEOUT` bounds each launch, default 3600 s). A crash, timeout or exit after `started`
   is a failed run and is never relaunched, a mid-run GC crash included. Exit codes as `run-tests.sh`: 0 pass,
   1 failures, 2 setup error (no player; every launch crashed before the run; a pre-run timeout or non-crash
   exit; a crash, timeout or exit after `started` without a finished line, partial results at the player's
   persistentDataPath/results.xml; no results file; the runner's stderr line names the case). `--out` receives
   `player-<k>.log`, `player-<k>.out` per launch and `results.xml`. The runner leaves the GC mode as built and does
   not use `wsl-interop.sh`. Whether a native non-WSL2 Linux host also crashes is untested (follow-up #436).

8. **Release-candidate matrix, tiering and capacity (#404, Phase 15.6 Step 3).** The Win64 standalone
   suite runs through the Unity Test Runner: `'./Tools~/unity/run-tests.sh' --platform StandaloneWindows64
   --backend Mono|IL2CPP` builds the test player in its own project (`UNITY_STANDALONE_TEST_PROJECT`,
   default `<cache>/standalone-testproj`), starts it on the editor host and reads the results over the
   player connection. Mono builds at Unity's default stripping (Disabled), IL2CPP at High and needs the
   Windows IL2CPP module and the Visual Studio C++ toolchain. The player opens a window, so the host needs
   a desktop session; it is not headless. Its gates use the `Player-StandaloneWindows64` entries of
   `skip-baseline.txt`, which both backends share (#1219). Tiers:
   - **Per PR:** the scoped `--filter` run of the tests the change touches (CLAUDE.md section 5), never the
     whole suite. CI runs no Unity (#188).
   - **Periodic host-editor run** (the list above): full EditMode and PlayMode suites with the skip and
     total gates.
   - **Per release candidate:** the full matrix on the RC commit: the host-editor run, both Win64
     standalone backends, the Linux player when a Linux host is at hand, the Android emulator levels
     (`run-emulator-tests.sh`) and the arm64 phone, then
     `python3 'Tools~/unity/platform_matrix.py' --fresh --out TestResults~/unity-platform-matrix.json --gate <every result file>`.
     The JSON is attached to the GitHub Release (`release-checklist.md`). A red (`fail`) or `incomplete`
     cell fails the gate; `needs-device-validation` (macOS, iOS without a Mac run) and `policy-disabled`
     (WebGL) do not, and the release notes list them.

   Capacity: one Unity process at a time on a host (the editor, its license and the test projects are
   shared, so concurrent lanes serialize them on one host-wide `flock` lock file, and a device run takes its
   device lock before the Unity lock).
   A full PlayMode suite takes tens of minutes in the host editor and about 70 minutes on the phone, so an
   RC matrix is a few hours of serial runs: start with the emulators (`run-emulator-tests.sh` builds the
   player once; `--jobs 2`, the default, runs two API levels at a time at about 3 GB RAM each, `--jobs 1` on
   smaller hosts), then the
   host-editor suites and the standalone players while the phone runs. A WSL interop outage (exit 5) is
   not a result: rerun that one step once `cmd.exe /c ver` answers, at most twice, then record it on #355.
   Exit 1 (failures), 2 (no results) and 4 (a gate) are results and are never retried away.

From WSL the scripts detect `Unity.exe`, keep their projects under `%LOCALAPPDATA%\turbohttp` and pass
Windows paths (Unity cannot open a project on `\\wsl$`); set `UNITY_TEST_PROJECT` and
`UNITY_PACKAGE_COPY` per lane so two runs never share a project. The Editor must be licensed on that
machine (a Unity Personal license activated through the Hub is enough). Agents working on one change
never run the whole suite.

WSL-to-Windows interop fails now and then, sometimes for a minute or more (`cmd.exe`, `adb.exe` and
`Unity.exe` do not start; stderr shows `UtilAcceptVsock ... accept4 failed 110`). `run-tests.sh`,
`run-device-tests.sh`, `run-emulator-tests.sh`, `build-player.sh`, `run-samples.sh`,
`build-ios-test-player.sh` and `build-linux-test-player.sh` source `Tools~/unity/wsl-interop.sh` (#355): the
`%LOCALAPPDATA%` lookup, a Unity start that wrote no log and an
`adb.exe` call that failed while `cmd.exe` does not answer either are retried with a growing pause (about
two minutes). A longer outage prints `WSL interop unavailable` and exits **5**: not a test, compile or
device result, so rerun once `cmd.exe /c ver` answers.

Afterwards:

- every failure, compile error or newly Ignored test becomes a fix or a `type:bug` issue in the
  owning milestone (search for an existing one first);
- record the run in a journal file (`implementation-journal/YYYY-MM-unity-host-run.md` is the running
  log: append a dated section per run, or add a new dated file when your lane may not edit it):
  commit, totals per platform (passed/failed/skipped/inconclusive) and the issues filed. A milestone
  closes only after a green run on its final commit.

### Open measurements (host editor, Win64 player, Android device)

The scripts are in `Tools~/unity/`; the Win64 rows need a Windows editor. Copying from the raw file, replace `\|` with `|`.
"Expect" states what should happen, not a result: record a run as under "Afterwards" and on its issue. It has
not been checked that a Win64 test player passes test output on to the results XML: missing lines answer nothing.

| Issue | Run on | Command | Read |
| --- | --- | --- | --- |
| #1370 | Android device | `run-device-tests.sh --filter 'AndroidTrustManagerVerifierTests'`, then `grep -ao '\[#1370\] case=.*' <results.xml>` | Expect 15 passed, 0 skipped (a skip: built without `TURBOHTTP_BOUNCYCASTLE`) |
| #1370 | host PlayMode | `run-tests.sh --platform PlayMode --filter 'AndroidTrustManagerVerifierTests\|PublicChainTestCertificatesTests'` | Expect 5 passed, 1 `[env]` skip |
| #1294 | Win64 IL2CPP | `run-tests.sh --platform StandaloneWindows64 --backend IL2CPP --filter 'SelectorCapacityTests'` | `TURBOHTTP_SELECT_LIMIT ... result=` lines; `held=0` and `held=40` are the controls. It asserts only on .NET, so a green test is no evidence |
| #1324 | Win64 IL2CPP; control Mono | `run-tests.sh --platform StandaloneWindows64 --backend IL2CPP --filter 'CatchLoop\|Client_Dispose_ContinuesAfterInterceptorDisposeErrors\|SyncRead_DeliversDataAndEndOfStream\|Multipart_InvalidUtf8Header\|ThrowingOnMessage_EndsAndDisposesTheHandle'`, then `--backend Mono` | Valid only with `cpp=Release` on the log's `TURBOHTTP_STANDALONE_BUILD` line. If `CatchLoopShapeTests.CurrentLoop` passes while `CatchLoopClientDisposeTests.Dispose` fails, the other shape results are no evidence |
| #1474 | host PlayMode | `'Tools~/h2-interop/run.sh' --serve-renegotiation 18474`; in another shell `export TURBOHTTP_H2_RENEGOTIATION_URL=https://127.0.0.1:18474` (WSL: add the name to `WSLENV`), then `run-tests.sh --platform PlayMode --integration --filter 'SslStreamRenegotiation'` | Expect a pass with `renegotiation-row: outcome=Refused tls=Tls12 alpn=h2`; an `[env] h2 not negotiated` skip answers nothing. A device run also needs the server's `--bind 0.0.0.0` and the host's address in the URL, and no device script passes the variable to a player yet |
| #2027, #1989 | host PlayMode | `run-tests.sh --platform PlayMode --filter 'InboundDeflateBenchmarks\|SslUploadWriteSizeBenchmarks\|SslUploadAllocationBenchmarks\|SslUploadSessionTests'` | `[Bench][#2027] ws-inflate`, `[Bench][#1989] ssl-upload` and `ssl-upload-alloc` lines |
| #1989 | Win64 IL2CPP | `run-tests.sh --platform StandaloneWindows64 --backend IL2CPP --filter 'SslUploadWriteSizeBenchmarks\|SslUploadAllocationBenchmarks\|SslUploadSessionTests'` | `[Bench][#1989]` lines |
| #2027 | Android ARM64 | `run-device-tests.sh --arch arm64 --filter 'InboundDeflateBenchmarks\|WebSocketDeflateMessageEndTests'` | `[Bench][#2027]` lines. The test player is not optimized (`package=debug` or `unknown`, #438): repeat a bad ratio in an optimized player |
| #954, #961 | host PlayMode | `run-tests.sh --platform PlayMode --filter 'DownloadPeakMemoryTests\|WavDecodeMainThreadTimeTests\|ManagedDecodeHandlerThreadTests\|UnityDownload'` | `TURBOHTTP_METRIC name=download_file_*`, `name=unity_wav_decode_*` |
| #954, #961 | Win64 IL2CPP | `run-tests.sh --platform StandaloneWindows64 --backend IL2CPP --filter 'DownloadPeakMemoryTests\|WavDecodeMainThreadTimeTests'` | Same lines (no `download_file_peak_unwritten_*` on Windows) |
| #1011 | host EditMode | `run-tests.sh --platform EditMode --filter 'HttpMonitorRepaintAllocationTests\|HttpMonitorWindowDetailsTextTests'` | `TURBOHTTP_METRIC name=unity_monitor_*`; the whole-repaint lines need a graphics device |
| #863, #872, #1008, #1046, #1060, #1136 | Win64 IL2CPP build | `build-player.sh --target win64-il2cpp --minimal --no-bootstrap` (defines `TURBOHTTP_NO_BOOTSTRAP`) | `linker-types:` lines, kept in `<build dir>/linker-report.txt` (all types: `linker-types.txt`). The `control` lines must read `present`. Read #1008 and the #863 `TurboHTTP.Unity` row here. Report only |
| #863, #872, #1046, #1060, #1136 | Android IL2CPP build | `build-player.sh --target android-il2cpp --minimal --no-bootstrap`, then without `--no-bootstrap` | Same report; #1046 only with `--no-bootstrap` |
| #1309 | Win64 player | `run-tests.sh --platform StandaloneWindows64 --backend IL2CPP` with `procdump.exe` on the Windows PATH or `TURBOHTTP_PROCDUMP=<WSL path>` | `run-tests: player:` lines: where a hung player stopped, dump, kept `Player.log` and markers, process ended. On the first run check that `<cache>/player-<run id>.markers.log` names tests. Never publish a dump: it is process memory |

## Reviews of test changes

- A phase is not done until every test file its plan lists exists; check the plan's file list.
- Re-run both specialist rubrics after each fix round; fixes have repeatedly introduced sibling bugs.
- Verify reviewer claims against the code before acting on them; earlier reviews contained false
  positives.
