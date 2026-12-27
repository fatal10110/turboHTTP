#!/usr/bin/env bash
# Runs TurboHTTP's PlayMode suite ON A CONNECTED ANDROID DEVICE (#99): the Unity Test Runner builds an
# IL2CPP player of a throwaway test project that consumes a synced copy of this package, deploys it over
# adb and collects the results through the player connection, or, when that connection never comes up,
# from the NUnit XML the player writes on the device (pulled over adb). The device log of the run is kept as
# <cache>/logcat-Android-<tag>-<ts>.txt, polled from the launch to the end; without --serial also while Unity
# holds the run (#1220). Before Android 7, whose logcat has no epoch stamps, it has threadtime stamps (#1817).
#
#   UNITY_PATH=<Unity 2022.3 editor binary> \
#     Tools~/unity/run-device-tests.sh [--stripping Low|High] [--arch arm64|armv7|x86_64] [--serial <adb serial>]
#       [--skip-build] [--filter <regex>] [--category <name>] [--integration] [--suspend-cycles]
#       [--with-unitask[=local]]
#
# Without --serial, one device must be attached (adb devices) and Unity deploys to it. With --serial (a phone
# beside an emulator, or several emulators), Unity only builds the APK and exits, and the script installs and
# launches it on that device; results always come from the device-side file then. --skip-build (with --serial)
# reinstalls the APK the last --serial build of that stripping level and architecture left, so one build
# serves several devices; pass the same --filter/--category, which are baked into the player. x86_64 is for the x86_64
# emulator images (run-emulator-tests.sh). Defaults: Stripping High, arm64. The player settings come from
# Assets/Editor/TurboHttpDeviceTestBuild.cs (written into the test project): IL2CPP, the stripping level,
# the target architecture and INTERNET permission; TURBOHTTP_BOUNCYCASTLE is set for the Android group in
# ProjectSettings.asset. Env: UNITY_DEVICE_TEST_PROJECT (default <cache>/device-testproj),
# UNITY_DEVICE_PACKAGE_COPY (default <cache>/device-package): never run-tests.sh's project, which must not
# get the device-only files; TURBOHTTP_DEVICE_TEST_WAIT_MIN (default 120) bounds the device-side wait.
# The wait also stops a run that cannot end (#1658), with exit 6 and no result:
#   TURBOHTTP_DEVICE_SHELL_CHECKS      (15)  checks in a row on which the device did not answer adb shell
#   TURBOHTTP_DEVICE_SHELL_TIMEOUT_S   (30)  seconds one such check may take
#   TURBOHTTP_DEVICE_START_WAIT_S     (600)  seconds of the wait without a heartbeat that names a running test
#   TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S (600)  seconds without a new heartbeat once a test has started
# A player the last two stop is left running (stop it as above).
# --suspend-cycles (needs --serial; #1312) drives DeviceSuspendResumeTests and DeviceRealSocketSuspendResumeTests, as
# run-ios-player.sh --suspend-cycles does: on each TURBOHTTP_SUSPEND_READY cycles=<n> [bg=<s>] [gap=<s>] (bg 10,
# gap 6 when absent) it runs n cycles of: wait gap; HOME; wait 1 s; kill -STOP the player (run-as, no root); wait bg;
# kill -CONT; start the activity; wait for TURBOHTTP_SUSPEND_RESUMED. A cycle counts only when /proc/<pid>/stat reads
# T both after the STOP and after bg; the run fails (exit 1) when a READY asked for a cycle that did not count, or
# when no READY was seen. The player is resumed on every way out (Ctrl-C included), and a timer on the device resumes
# it 60 s after bg should adb be lost: no STOP is sent before the device confirmed that timer. With a hung adb the
# resume is tried for about a minute, then the command that resumes the player is printed.
# A READY line with stop-on=ping (#2002) asks for the STOP while a keep-alive Ping is outstanding: the device itself
# then sends it on the next TURBOHTTP_SUSPEND_PING_IN_FLIGHT log line, up to 8 s after the resume timer was confirmed;
# without one the player is stopped anyway. A test that ends inconclusive (no freeze started with a Ping outstanding)
# is named, and the run exits 4: neither a pass nor a test failure.
# --with-unitask (#1644) builds the UniTask adapters and their tests into the player, from the pinned commit
# (Tools~/ci/unitask_pin.py; =local for an editor host without git, as run-tests.sh). The run exits 2 when the project
# resolved another commit (that APK is removed) and 4 when no UniTask adapter test ran. Such an APK is kept apart from
# the one without UniTask: pass the flag again with --skip-build.
# A player of an earlier run still running its tests on the device is never replaced: the script exits 2 before
# it touches the device (stop it with adb shell am force-stop com.turbohttp.devicetests). With --serial, a launch
# that starts no process (a parental-control or other lock screen holding the focus) exits 2 naming the
# focused window (only on complete adb answers: an unanswered check hands over to the wait), and a player whose
# process runs but logs no TURBOHTTP_DEVICE_RUN within about a minute while another app holds the focus is
# relaunched once, then exits 2; a player that dies is reported about a minute after its process is gone (three
# complete process listings without it, device_poll_s apart).
# The player logs a TURBOHTTP_DEVICE_HEARTBEAT line every 15 s (#1297); after the wait the script prints their summary and
# a "run-device-tests: STALL SUSPECTED (<kind>) ..." line per stalled episode (summarize_heartbeats.py), and during a
# stall it saves a native thread dump and the host load next to the device log. A stall flag does not change the exit
# code: rerun the run instead of counting it.
# Exit codes as run-tests.sh: 0 pass, 1 failures, 2 setup error, 3 Unity unavailable, 4 skip or total gate (an unfiltered
# run is held to the Player-Android entries of Tools~/unity/skip-baseline.txt, #341, #903; or the UniTask gate or an
# inconclusive suspend test, above), 5 WSL interop unavailable
# (from WSL: cmd.exe, adb.exe or Unity.exe did not start through about two minutes of retries, wsl-interop.sh, #355),
# 6 run stopped by one of the bounds above: not a test result.
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
# shellcheck source=Tools~/unity/wsl-interop.sh
. "$repo/Tools~/unity/wsl-interop.sh"
# shellcheck source=Tools~/unity/android-adb.sh
. "$repo/Tools~/unity/android-adb.sh"
# shellcheck source=Tools~/unity/unitask-project.sh
. "$repo/Tools~/unity/unitask-project.sh"
# Seconds between the device-side wait's checks and between the launch checks (the tool tests set both to 0).
device_poll_s="${device_poll_s:-20}"
launch_poll_s="${launch_poll_s:-2}"
# Bounds of the device-side wait (#1658, header).
stopped_exit=6
shell_checks="${TURBOHTTP_DEVICE_SHELL_CHECKS:-15}"
shell_timeout_s="${TURBOHTTP_DEVICE_SHELL_TIMEOUT_S:-30}"
start_wait_s="${TURBOHTTP_DEVICE_START_WAIT_S:-600}"
heartbeat_wait_s="${TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S:-600}"
baseline_key=Player-Android; filter=""; category=""; integration=0; stripping=High; arch=arm64; serial=""; skip_build=0
suspend=0; unitask=0
while [ $# -gt 0 ]; do
  case "$1" in
    --stripping) stripping="$2"; shift 2 ;;
    --arch) arch="$2"; shift 2 ;;
    --serial) serial="$2"; shift 2 ;;
    --skip-build) skip_build=1; shift ;;
    --filter) filter="$2"; shift 2 ;;
    --category) category="$2"; shift 2 ;;
    --integration) integration=1; shift ;;
    --suspend-cycles) suspend=1; shift ;;
    --with-unitask) unitask=git; shift ;;
    --with-unitask=local) unitask=local; shift ;;
    *) echo "usage: $0 [--stripping Low|High] [--arch arm64|armv7|x86_64] [--serial id [--skip-build] [--suspend-cycles]] [--filter regex] [--category name] [--integration] [--with-unitask[=local]]" >&2; exit 2 ;;
  esac
done
case "$stripping" in Low|High) ;; *) echo "run-device-tests: --stripping Low|High" >&2; exit 2 ;; esac
case "$arch" in arm64|armv7|x86_64) ;; *) echo "run-device-tests: --arch arm64|armv7|x86_64" >&2; exit 2 ;; esac
if [ "$category" = ExternalNetwork ]; then integration=1; fi
if [ "$skip_build" = 1 ] && [ -z "$serial" ]; then echo "run-device-tests: --skip-build needs --serial" >&2; exit 2; fi
# Without --serial Unity launches the player and holds the run, so nothing here could drive it.
if [ "$suspend" = 1 ] && [ -z "$serial" ]; then echo "run-device-tests: --suspend-cycles needs --serial" >&2; exit 2; fi
# The count and the call timeout start at 1 (timeout 0 would be no bound); a wait of 0 judges at the first check.
require_bound() {  # $1: the variable's name after TURBOHTTP_DEVICE_, $2: its value, $3: the least allowed
  [[ $2 =~ ^[0-9]{1,9}$ ]] && [ "$2" -ge "$3" ] && return 0
  echo "run-device-tests: TURBOHTTP_DEVICE_$1 takes a whole number of at least $3" >&2; exit 2
}
require_bound SHELL_CHECKS "$shell_checks" 1
require_bound SHELL_TIMEOUT_S "$shell_timeout_s" 1
require_bound START_WAIT_S "$start_wait_s" 0
require_bound HEARTBEAT_WAIT_S "$heartbeat_wait_s" 0

unity="${UNITY_PATH:-}"
if [ -z "$unity" ] || [ ! -x "$unity" ]; then
  echo "UNITY_UNAVAILABLE: set UNITY_PATH to a Unity $(cat "$repo/Tools~/ci/unity-version") editor binary; CI never runs Unity (no license, #188); Unity gates run in a host editor"
  exit 3
fi

# A Windows Unity.exe driven from WSL needs Windows paths and a cache on a Windows drive.
win=0
case "$unity" in
  *.exe|*.EXE)
    if command -v wslpath >/dev/null 2>&1; then win=1; fi ;;
esac
topath() { if [ "$win" = 1 ]; then wslpath -m "$1"; else printf '%s\n' "$1"; fi; }

if [ "$win" = 1 ]; then
  # A failed lookup is never exit 1 ("test failures"): exit 5 for an interop outage, else 2 (wsl-interop.sh).
  wsl_resolve_localappdata run-device-tests
  cache="$wsl_localappdata/turbohttp"
else
  cache="${XDG_CACHE_HOME:-$HOME/.cache}/turbohttp"
fi
proj="${UNITY_DEVICE_TEST_PROJECT:-$cache/device-testproj}"
pkg="${UNITY_DEVICE_PACKAGE_COPY:-$cache/device-package}"
mkdir -p "$cache"

# adb from the editor's Android SDK (macOS keeps PlaybackEngines beside Unity.app, as in build-player.sh),
# else the one on PATH. A Windows adb.exe from WSL can fail to start, so adbr retries.
engines="$(dirname "$unity")/Data/PlaybackEngines"
# A macOS editor binary sits in <version>/Unity.app/Contents/MacOS, with PlaybackEngines beside Unity.app. The
# path shape decides, not the host, so the test fakes' Data/PlaybackEngines layout works on a Mac too (#1278).
# cd -P: a symlinked Unity.app (/Applications/Unity.app -> <version>/Unity.app) resolves to <version>.
case "$unity" in *.app/Contents/MacOS/*) engines="$(cd -P "$(dirname "$unity")/../../.." && pwd)/PlaybackEngines" ;; esac
adb_exe="$engines/AndroidPlayer/SDK/platform-tools/adb.exe"
[ -x "$adb_exe" ] || adb_exe="$engines/AndroidPlayer/SDK/platform-tools/adb"
[ -x "$adb_exe" ] || adb_exe="$(command -v adb || true)"
[ -n "$adb_exe" ] || { echo "run-device-tests: no adb (editor Android SDK under $engines, or PATH)" >&2; exit 2; }
adb_target=()
if [ -n "$serial" ]; then adb_target=(-s "$serial"); fi
# Each call is bounded: a frozen device or emulator otherwise blocks adb forever. Stock macOS has no timeout(1);
# perl's alarm survives the exec and ends the call there.
adb_timeout=(); probe_timeout=()
if command -v timeout >/dev/null 2>&1; then
  adb_timeout=(timeout 120); probe_timeout=(timeout "$shell_timeout_s")
elif command -v perl >/dev/null 2>&1; then
  adb_timeout=(perl -e 'alarm shift; exec @ARGV' 120); probe_timeout=(perl -e 'alarm shift; exec @ARGV' "$shell_timeout_s")
fi
# A failed call is tried 5 times, wsl_poll_s (2 s) apart, then returns 1. From WSL a failure while cmd.exe does not
# answer either is an interop outage (#355): those tries do not count and wait with the wsl-interop.sh back-off,
# and after wsl_tries of them adbr returns wsl_interop_exit (5).
adbr() {
  local out tries=0 outages=0
  while :; do
    if out="$(${adb_timeout[@]+"${adb_timeout[@]}"} "$adb_exe" ${adb_target[@]+"${adb_target[@]}"} "$@" 2>/dev/null)"; then
      printf '%s' "$out" | tr -d '\r'
      return 0
    fi
    if [ "$win" = 1 ] && ! wsl_interop_up; then
      outages=$((outages + 1))
      [ "$outages" -lt "$wsl_tries" ] || return "$wsl_interop_exit"
      wsl_backoff "$outages"
      continue
    fi
    tries=$((tries + 1))
    [ "$tries" -lt 5 ] || return 1
    sleep "$wsl_poll_s"
  done
}
adb_rc=0
adb_state="$(adbr get-state)" || adb_rc=$?
if [ "$adb_state" != device ]; then
  wsl_exit_if_interop "$adb_rc" run-device-tests "adb.exe did not start (adb get-state)"
  echo "run-device-tests: no Android device ${serial:+$serial }ready on adb ($adb_exe devices)" >&2
  exit 2
fi

# The test project and the build are skipped with --skip-build (the APK is reused).
if [ "$skip_build" = 0 ]; then
rsync -a --delete --exclude='.git/' --exclude='.build/' --exclude='.tools/' --exclude='Library/' \
  --exclude='Temp/' --exclude='Logs/' --exclude='.DS_Store' --exclude='.claude/' --exclude='Tools~/' \
  "$repo/" "$pkg/"

if [ ! -d "$proj/ProjectSettings" ]; then
  wsl_unity_launch run-device-tests "$cache/create.log" \
    "$unity" -batchmode -nographics -quit -createProject "$(topath "$proj")" -logFile "$(topath "$cache/create.log")"
  [ "$unity_code" = 0 ] || { echo "run-device-tests: creating $proj failed (Unity exit $unity_code); see $cache/create.log" >&2; exit 2; }
fi
python3 - "$proj/Packages/manifest.json" "$(topath "$pkg")" <<'PY'
import json, sys
path, pkg = sys.argv[1], sys.argv[2]
m = json.load(open(path))
m.setdefault("dependencies", {})["com.turbohttp.complete"] = "file:" + pkg
m["dependencies"].setdefault("com.unity.test-framework", "1.1.33")
m["testables"] = sorted(set(m.get("testables", [])) | {"com.turbohttp.complete"})
json.dump(m, open(path, "w"), indent=2)
PY
# com.cysharp.unitask only for --with-unitask (#1644); removed otherwise, so a later build never compiles it.
unitask_install run-device-tests "$unitask" "$proj/Packages/manifest.json"
# BouncyCastle is opt-in (TURBOHTTP_BOUNCYCASTLE, #196); the TLS suites need it compiled, so the
# test project defines it for the Android group in its Player settings.
# TURBOHTTP_INTEGRATION_TESTS (#263) is defined only for --integration / --category ExternalNetwork runs
# and removed otherwise, so a leftover from an earlier run never compiles the internet-facing tests.
optional_define=""
if [ "$integration" = 1 ]; then optional_define=TURBOHTTP_INTEGRATION_TESTS; fi
python3 - "$proj/ProjectSettings/ProjectSettings.asset" TURBOHTTP_BOUNCYCASTLE "$optional_define" <<'PY'
import re, sys
path, always, optional = sys.argv[1], sys.argv[2], sys.argv[3]
managed = {"TURBOHTTP_BOUNCYCASTLE", "TURBOHTTP_INTEGRATION_TESTS"}
wanted = {always} | ({optional} if optional else set())
text = open(path, encoding="utf-8").read()
m = re.search(r"^  scriptingDefineSymbols:(.*)\n((?:    .*\n)*)", text, re.M)
if not m:
    print("run-device-tests: no scriptingDefineSymbols in " + path, file=sys.stderr)
    sys.exit(2)
entries = [] if m.group(1).strip() == "{}" else m.group(2).splitlines()
for i, line in enumerate(entries):
    key, _, value = line.strip().partition(":")
    if key == "Android":
        symbols = [s for s in value.strip().split(";") if s and s not in managed]
        entries[i] = "    Android: " + ";".join(symbols + sorted(wanted))
        break
else:
    entries.append("    Android: " + ";".join(sorted(wanted)))
block = "  scriptingDefineSymbols:\n" + "".join(e + "\n" for e in entries)
new = text[:m.start()] + block + text[m.end():]
if new != text:
    open(path, "w", encoding="utf-8").write(new)
PY

mkdir -p "$proj/Assets/Editor"
cat > "$proj/Assets/Editor/TurboHttpDeviceTestBuild.cs" <<'CS'
// Written by Tools~/unity/run-device-tests.sh. Device player settings for the Unity Test Runner (#99).
using System;
using System.IO;
using UnityEditor;
using UnityEditor.TestTools;
using UnityEngine;

[assembly: TestPlayerBuildModifier(typeof(TurboHttpDeviceTestBuild))]

public class TurboHttpDeviceTestBuild : ITestPlayerBuildModifier
{
    public BuildPlayerOptions ModifyOptions(BuildPlayerOptions options)
    {
        var stripping = Environment.GetEnvironmentVariable("TURBOHTTP_DEVICE_STRIPPING") == "Low"
            ? ManagedStrippingLevel.Low : ManagedStrippingLevel.High;
        var archName = Environment.GetEnvironmentVariable("TURBOHTTP_DEVICE_ARCH");
        var arch = archName == "armv7" ? AndroidArchitecture.ARMv7
            : archName == "x86_64" ? AndroidArchitecture.X86_64 : AndroidArchitecture.ARM64;
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetManagedStrippingLevel(BuildTargetGroup.Android, stripping);
        PlayerSettings.Android.targetArchitectures = arch;
        PlayerSettings.Android.forceInternetPermission = true;
        // x86_64 is for the emulators: API 23-25 images offer only GLES 2.0 (a GLES3-only player stops at
        // Unity's "wait for debugger" dialog), and Vulkan froze the headless emulator. Phones keep the default.
        if (arch == AndroidArchitecture.X86_64)
        {
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android,
                new[] { UnityEngine.Rendering.GraphicsDeviceType.OpenGLES3, UnityEngine.Rendering.GraphicsDeviceType.OpenGLES2 });
        }
        else
        {
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, true);
        }
        PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, "com.turbohttp.devicetests");
        Debug.Log("TURBOHTTP_DEVICE_BUILD stripping=" + stripping + " arch=" + arch);
        // --serial: build the APK only; the script installs it on the chosen device. Without AutoRunPlayer the
        // test runner never starts its player-connection timeout and a batchmode editor would wait forever,
        // so quit on the first editor update after the build (exit 2 when no APK was written).
        var apk = Environment.GetEnvironmentVariable("TURBOHTTP_DEVICE_APK");
        if (!string.IsNullOrEmpty(apk))
        {
            options.options &= ~BuildOptions.AutoRunPlayer;
            options.locationPathName = apk;
            EditorApplication.delayCall += () => EditorApplication.Exit(File.Exists(apk) ? 0 : 2);
        }
        return options;
    }
}
CS

# Test-player only: loopback test servers use http:// and ws://, which Android's default network
# security policy (targetSdk >= 28) refuses; the product follows that policy (#85), so the test
# player opts in through a library manifest. Never shipped: it lives in the throwaway test project.
mkdir -p "$proj/Assets/Plugins/Android/TurboHttpDeviceTests.androidlib"
cat > "$proj/Assets/Plugins/Android/TurboHttpDeviceTests.androidlib/AndroidManifest.xml" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="com.turbohttp.devicetests.cleartext">
    <application android:usesCleartextTraffic="true" />
</manifest>
XML
printf 'android.library=true\n' > "$proj/Assets/Plugins/Android/TurboHttpDeviceTests.androidlib/project.properties"
mkdir -p "$proj/Assets/DeviceResults"
cat > "$proj/Assets/DeviceResults/TurboHttp.DeviceResults.asmdef" <<'JSON'
{
    "name": "TurboHttp.DeviceResults",
    "references": ["UnityEngine.TestRunner"],
    "overrideReferences": true,
    "precompiledReferences": ["nunit.framework.dll"],
    "defineConstraints": ["UNITY_INCLUDE_TESTS"],
    "autoReferenced": false
}
JSON
cat > "$proj/Assets/DeviceResults/TurboHttpDeviceResults.cs" <<'CS'
// Written by Tools~/unity/run-device-tests.sh. The Unity Test Runner reports device results over the
// player connection, which a LAN or adb setup can block; this callback also writes the NUnit result XML
// on the device (Application.persistentDataPath) and logs a marker, so the script can pull it over adb.
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using NUnit.Framework.Interfaces;
using UnityEngine;
using UnityEngine.TestRunner;

[assembly: TestRunCallback(typeof(TurboHttpDeviceResults))]

public class TurboHttpDeviceResults : ITestRunCallback
{
    // Path.GetTempPath() is /data/local/tmp on Android, which an app cannot write; the tests use it for
    // scratch files, so point TMPDIR at the app's cache directory before any test runs.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void UseAppCacheAsTemp()
    {
        Environment.SetEnvironmentVariable("TMPDIR", Application.temporaryCachePath);
        Debug.Log("TURBOHTTP_DEVICE_RUN tmp=" + System.IO.Path.GetTempPath());
    }

    public const string FileName = "turbohttp-results.xml";
    DateTime _start;
    TurboHttpHeartbeat _heartbeat;
    // The running test case, for the heartbeat lines (written on the main thread, read by the heartbeat thread).
    internal static string s_Current = "";

    public void RunStarted(ITest testsToRun)
    {
        _start = DateTime.UtcNow;
        Debug.Log("TURBOHTTP_DEVICE_RUN started tests=" + testsToRun.TestCaseCount);
        _heartbeat = TurboHttpHeartbeat.Start(SynchronizationContext.Current);
    }

    public void RunFinished(ITestResult result)
    {
        var path = Path.Combine(Application.persistentDataPath, FileName);
        int total = result.PassCount + result.FailCount + result.SkipCount + result.InconclusiveCount;
        double duration = (DateTime.UtcNow - _start).TotalSeconds;
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<test-run id=\"2\" testcasecount=\"" + total
            + "\" result=\"" + result.ResultState.Status + "\" total=\"" + total + "\" passed=\"" + result.PassCount
            + "\" failed=\"" + result.FailCount + "\" inconclusive=\"" + result.InconclusiveCount + "\" skipped=\""
            + result.SkipCount + "\" duration=\"" + duration.ToString(CultureInfo.InvariantCulture) + "\">\n"
            + result.ToXml(true).OuterXml + "\n</test-run>\n";
        File.WriteAllText(path + ".tmp", xml);
        if (File.Exists(path)) File.Delete(path);
        File.Move(path + ".tmp", path);
        Debug.Log("TURBOHTTP_DEVICE_RUN finished total=" + total + " passed=" + result.PassCount + " failed="
            + result.FailCount + " path=" + path);
        if (_heartbeat != null) _heartbeat.Stop();
        _heartbeat = null;
    }

    public void TestStarted(ITest test)
    {
        if (!test.HasChildren) Volatile.Write(ref s_Current, test.FullName);
    }

    public void TestFinished(ITestResult result)
    {
        if (!result.HasChildren && result.ResultState.Status == TestStatus.Failed)
            Debug.Log("TURBOHTTP_DEVICE_FAIL " + result.FullName);
    }
}

// Stall probe (#1297): every 15 s a TURBOHTTP_DEVICE_HEARTBEAT line that tells a guest stall from starvation.
// tick_max_ms is the longest 1 s wait of this dedicated thread (about 1000 while the guest runs on time; seconds
// more when the whole player was paused). pool_ms is how long the slowest work item it queued on the thread pool
// waited to start (a still-waiting one counts its age), main_ms the same for a post to the main thread's
// synchronization context (-1 without one). A dedicated thread and not a System.Threading.Timer: timers run on
// the pool, which a starved player starves. Tools~/unity/summarize_heartbeats.py reads these lines.
sealed class TurboHttpHeartbeat
{
    const int TickMs = 1000;
    const int ReportTicks = 15;
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    readonly ManualResetEvent _stop = new ManualResetEvent(false);
    readonly SynchronizationContext _main;
    readonly WaitCallback _poolProbe;
    readonly SendOrPostCallback _mainProbe;
    // When the pending probe was queued (ms on _clock; -1 when none waits), and the interval's longest wait.
    long _poolQueued = -1, _poolMax, _mainQueued = -1, _mainMax;

    TurboHttpHeartbeat(SynchronizationContext main)
    {
        _main = main;
        _poolProbe = _ => Done(ref _poolQueued, ref _poolMax);
        _mainProbe = _ => Done(ref _mainQueued, ref _mainMax);
    }

    public static TurboHttpHeartbeat Start(SynchronizationContext main)
    {
        var heartbeat = new TurboHttpHeartbeat(main);
        new Thread(heartbeat.Run) { IsBackground = true, Name = "TurboHttpHeartbeat" }.Start();
        return heartbeat;
    }

    public void Stop() => _stop.Set();

    long Now => _clock.ElapsedMilliseconds;

    void Done(ref long queued, ref long max)
    {
        long at = Interlocked.Exchange(ref queued, -1);
        if (at >= 0) Raise(ref max, Now - at);
    }

    static void Raise(ref long max, long value)
    {
        long seen;
        while (value > (seen = Interlocked.Read(ref max)) && Interlocked.CompareExchange(ref max, value, seen) != seen) { }
    }

    // The interval's longest wait of a probe: the completed ones, or the age of the one still waiting.
    long Take(ref long queued, ref long max, long now)
    {
        long longest = Interlocked.Exchange(ref max, 0);
        long at = Interlocked.Read(ref queued);
        return at >= 0 && now - at > longest ? now - at : longest;
    }

    void Run()
    {
        try
        {
            long tickMax = 0;
            int ticks = 0, n = 0;
            while (true)
            {
                long before = Now;
                if (_stop.WaitOne(TickMs)) return;
                long waited = Now - before;
                if (waited > tickMax) tickMax = waited;
                if (Interlocked.CompareExchange(ref _poolQueued, Now, -1) == -1) ThreadPool.QueueUserWorkItem(_poolProbe);
                if (_main != null && Interlocked.CompareExchange(ref _mainQueued, Now, -1) == -1) _main.Post(_mainProbe, null);
                if (++ticks < ReportTicks) continue;
                long now = Now;
                long pool = Take(ref _poolQueued, ref _poolMax, now);
                long main = _main != null ? Take(ref _mainQueued, ref _mainMax, now) : -1;
                ThreadPool.GetAvailableThreads(out int workers, out int io);
                ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
                ThreadPool.GetMinThreads(out int minWorkers, out int minIo);
                // ThreadPool.PendingWorkItemCount is not in .NET Standard 2.1: pending=n/a.
                Debug.Log(string.Format(CultureInfo.InvariantCulture,
                    "TURBOHTTP_DEVICE_HEARTBEAT n={0} up_s={1} tick_max_ms={2} pool_ms={3} main_ms={4} workers={5}/{6} "
                    + "io={7}/{8} min={9}/{10} pending=n/a threads={11} gc={12} mem_mb={13} test={14}",
                    ++n, now / 1000, tickMax, pool, main, workers, maxWorkers, io, maxIo, minWorkers, minIo,
                    Threads(), GC.CollectionCount(0), GC.GetTotalMemory(false) / (1024 * 1024),
                    Volatile.Read(ref TurboHttpDeviceResults.s_Current)));
                ticks = 0;
                tickMax = 0;
            }
        }
        catch (Exception e)
        {
            Debug.Log("TURBOHTTP_DEVICE_HEARTBEAT error=" + e.GetType().Name + " " + e.Message);
        }
    }

    // The process's thread count from /proc/self/status (Linux, Android); -1 where that file is absent.
    static int Threads()
    {
        try
        {
            foreach (var line in File.ReadAllLines("/proc/self/status"))
                if (line.StartsWith("Threads:", StringComparison.Ordinal))
                    return int.Parse(line.Substring(8).Trim(), CultureInfo.InvariantCulture);
        }
        catch (Exception) { }
        return -1;
    }
}
CS
fi

ts="$(date +%Y%m%d-%H%M%S)"
sdk="$(adbr shell getprop ro.build.version.sdk || true)"
tag="$stripping-$arch-api${sdk:-unknown}${serial:+-$(printf '%s' "$serial" | tr -c 'A-Za-z0-9._-' _)}"
xml="$cache/results-Android-$tag-$ts.xml"; log="$cache/unity-Android-$tag-$ts.log"
apk=""
if [ -n "$serial" ]; then
  # A UniTask APK has the pin in its name: --skip-build never reuses one without UniTask or of another commit.
  apk_unitask=""
  if [ "$unitask" != 0 ]; then apk_unitask="-unitask-$(python3 "$repo/Tools~/ci/unitask_pin.py" sha)"; fi
  apk="$cache/device-tests-$stripping-$arch$apk_unitask.apk"
  if [ "$skip_build" = 0 ]; then rm -f "$apk"
  elif [ ! -s "$apk" ]; then echo "run-device-tests: --skip-build: no $apk from an earlier --serial build" >&2; exit 2; fi
fi
export TURBOHTTP_DEVICE_STRIPPING="$stripping" TURBOHTTP_DEVICE_ARCH="$arch" TURBOHTTP_DEVICE_APK="${apk:+$(topath "$apk")}"
# A Windows Unity.exe started from WSL sees only the variables listed in WSLENV.
export WSLENV="${WSLENV:+$WSLENV:}TURBOHTTP_DEVICE_STRIPPING:TURBOHTTP_DEVICE_ARCH:TURBOHTTP_DEVICE_APK"
args=(-batchmode -projectPath "$(topath "$proj")" -runTests -testPlatform Android -buildTarget Android
      -testResults "$(topath "$xml")" -logFile "$(topath "$log")")
[ -n "$filter" ] && args+=(-testFilter "$filter")
[ -n "$category" ] && args+=(-testCategory "$category")

pkg_id=com.turbohttp.devicetests
device_file=/sdcard/Android/data/$pkg_id/files/turbohttp-results.xml
# y while the player process exists, n on a complete answer without it, empty when unknown (android-adb.sh).
player_running() { android_process_state "$pkg_id" "$sdk"; }
# With --serial: prints y while adb devices lists the serial and n when it does not; fails when adb fails.
serial_listed() {
  local list
  list="$(${adb_timeout[@]+"${adb_timeout[@]}"} "$adb_exe" devices 2>/dev/null | tr -d '\r')" || return 1
  printf '%s\n' "$list" | awk -v s="$serial" '$1 == s { f = 1 } END { print (f ? "y" : "n") }'
}
# The player writes the result file once, when its run ends (written aside and renamed), so it marks the end.
# Prints y when it is on the device, n when it is not, nothing when adb gave no answer (returning adbr's code).
results_state() {
  local out rc=0
  out="$(adbr shell "[ -s $device_file ] && echo y || echo n")" || rc=$?
  case "$out" in y | n) echo "$out" ;; esac
  return "$rc"
}
results_on_device() { [ "$(results_state || true)" = y ]; }
# Copies the device-side result file to $xml ($1 = 1: the file was already seen there). An unknown answer or an
# empty copy is tried again, three times; only a complete "not there" ends it early.
pull_results() {
  local seen="${1:-0}" state
  for _ in 1 2 3; do
    if [ "$seen" = 1 ]; then state=y; else state="$(results_state || true)"; fi
    case "$state" in
      n) return 0 ;;
      y)
        seen=1
        adbr exec-out cat "$device_file" > "$xml" || true
        [ ! -s "$xml" ] || return 0
        ;;
    esac
    sleep "$launch_poll_s"
  done
}
# Exits 5 for a WSL interop outage (adbr status $1), naming the adb step $2; any other status returns.
interop_exit() { wsl_exit_if_interop "$1" run-device-tests "adb.exe did not start ($2)"; }
# Whether the device's shell answers one call, tried once and bounded by probe_timeout: adbr retries a hung shell
# for about ten minutes per call, too slow to count checks with (#1658).
shell_answers() {
  local out
  out="$(${probe_timeout[@]+"${probe_timeout[@]}"} "$adb_exe" ${adb_target[@]+"${adb_target[@]}"} \
    shell echo turbohttp-alive 2>/dev/null)" || true
  [[ $out == *turbohttp-alive* ]]
}
# Wakes the screen and stops on a lock screen that stays: an app behind the lock screen may be frozen (#325).
wake_screen() {
  adbr shell input keyevent KEYCODE_WAKEUP >/dev/null || true
  adbr shell wm dismiss-keyguard >/dev/null || true
  if android_keyguard_showing; then
    echo "run-device-tests: $serial shows its lock screen: unlock it and keep the screen on" \
      "(Developer options > Stay awake)" >&2
    exit 2
  fi
}
launch_player() {
  adbr shell monkey -p "$pkg_id" -c android.intent.category.LAUNCHER 1 >/dev/null || {
    rc=$?; interop_exit "$rc" "launching $pkg_id"
    echo "run-device-tests: launching $pkg_id on $serial failed" >&2; exit 2
  }
}
# After a launch: y once the process shows (launch_poll_s apart, 30 checks), n when every check gave a complete
# answer without it, and nothing when some check got no answer (unknown: never read as "did not start"). A check
# without an answer from a shell that does not answer either ends the checks: the wait bounds that (#1658).
await_process() {
  local complete=0 state rc
  for _ in $(seq 1 30); do
    rc=0; state="$(player_running)" || rc=$?
    interop_exit "$rc" "checking for the $pkg_id process"
    case "$state" in
      y) echo y; return 0 ;;
      n) complete=$((complete + 1)) ;;
      *) shell_answers || return 0 ;;
    esac
    sleep "$launch_poll_s"
  done
  if [ "$complete" = 30 ]; then echo n; fi
}
# After the process showed: y once the player logs TURBOHTTP_DEVICE_RUN, has written its result file or holds
# the focus; n when 30 complete log answers (launch_poll_s apart) lacked the marker and another app holds the
# focus (a process left behind the launcher never starts its run); nothing when adb did not answer.
await_run_start() {
  local logged rc complete=0 focus
  for _ in $(seq 1 30); do
    rc=0; logged="$(android_unity_logged TURBOHTTP_DEVICE_RUN)" || rc=$?
    interop_exit "$rc" "logcat"
    case "$logged" in
      y) echo y; return 0 ;;
      n) complete=$((complete + 1)) ;;
      *) shell_answers || return 0 ;;
    esac
    sleep "$launch_poll_s"
  done
  if results_on_device; then echo y; return 0; fi
  focus="$(android_focused_window)"
  case "$focus" in *"$pkg_id/"*) echo y; return 0 ;; esac
  if [ "$complete" = 30 ] && [ -n "$focus" ]; then echo n; fi
}

# A player of an earlier run still in progress (a queued run started too early) must not be killed by the
# install or lose its result file: refuse. One that wrote its result file has finished (a player that did not
# quit) and is replaced. An unknown answer is asked again, then the run goes ahead.
for _ in 1 2 3; do
  rc=0; state="$(player_running)" || rc=$?
  interop_exit "$rc" "checking for the $pkg_id process"
  [ -z "$state" ] || break
  sleep "$launch_poll_s"
done
if [ "$state" = y ] && results_on_device; then
  echo "run-device-tests: the player ($pkg_id) of an earlier run finished (its result file is on the device)" \
    "but still runs; replacing it"
elif [ "$state" = y ]; then
  echo "run-device-tests: the player ($pkg_id) of an earlier run is still running on ${serial:-the device};" \
    "wait for it to finish (its results: adb exec-out cat $device_file), or stop it with" \
    "adb ${serial:+-s $serial }shell am force-stop $pkg_id" >&2
  exit 2
fi
adbr shell rm -f "$device_file" >/dev/null || true
adbr logcat -c >/dev/null || true
adbr logcat -b events -c >/dev/null || true
# Emulator logcat buffers hold 256 KB, far less than a full run logs; a larger one keeps a crash readable.
adbr logcat -G 16M >/dev/null || true

# The device log of the run (#419): a full suite logs far more than the 16M ring buffer holds, so one dump at the
# end keeps only its last part. Each poll appends what was logged since the newest timestamp already in the file
# (logcat -t <epoch time>, which implies -d and includes that timestamp, so the lines of that timestamp already
# written are dropped). The first poll returns everything since the logcat -c before the launch. A logcat without
# -v epoch (before Android 7, #1817) is polled whole (-d -v threadtime) instead, and only the lines the file does
# not hold yet are appended: stamps without a year are never compared. Every poll is a bounded adb call, never a
# log stream. The wait below polls in the foreground. Without --serial, Unity holds the run for most of its length, so
# a background loop polls while Unity runs (#1220): the script stops it when Unity returns and kills it on every other
# way out.
devlog="$cache/logcat-Android-$tag-$ts.txt"
devlog_since=""; devlog_edge=""; devlog_polls=0; devlog_stamped=$'(^|\n) *[0-9]+\\.[0-9]+ '
devlog_threadtime=0  # 1 once the device's logcat turned out to have no -v epoch
poll_devlog() {
  local chunk rc=0 res
  if [ "$devlog_threadtime" = 1 ]; then poll_devlog_threadtime; return 0; fi
  if [ -n "$devlog_since" ]; then
    chunk="$(adbr logcat -v epoch -b main -b system -b crash -b events -t "$devlog_since")" || rc=$?
  else
    chunk="$(adbr logcat -d -v epoch -b main -b system -b crash -b events)" || rc=$?
  fi
  # A failed poll (adb or interop outage, emulator gone) loses nothing still in the ring: the next one asks again.
  [ "$rc" = 0 ] || return 0
  # Only epoch-stamped lines are an answer: a logcat without -v epoch (before Android 7) prints its usage error, on
  # stdout through adb without the shell protocol. Such a reply to a logcat that never answered switches to
  # threadtime for the rest of the run; an empty reply or buffer markers alone decide nothing.
  if ! [[ "$chunk" =~ $devlog_stamped ]]; then
    if [ -z "$devlog_since" ] && grep -qvE '^(--------- .*)?$' <<<"$chunk"; then
      devlog_threadtime=1; poll_devlog_threadtime
    fi
    return 0
  fi
  devlog_polls=$((devlog_polls + 1))
  # awk appends the new lines to the devlog and prints the newest timestamp, then the lines written with it.
  res="$(printf '%s\n' "$chunk" | DEVLOG_EDGE="$devlog_edge" awk -v since="$devlog_since" -v out="$devlog" '
    BEGIN { last = since; n = 0
            if (since != "") { k = split(ENVIRON["DEVLOG_EDGE"], e, "\n")
                               for (i = 1; i <= k; i++) if (e[i] != "") { seen[e[i]] = 1; edge[++n] = e[i] } } }
    /^--------- / { next }
    $1 ~ /^[0-9]+\.[0-9]+$/ {
      if (since != "" && $1 + 0 < since + 0) next
      if ($1 == since && ($0 in seen)) next
      if ($1 != last) { n = 0; last = $1 }
      edge[++n] = $0
    }
    { print >> out }
    END { print last; for (i = 1; i <= n; i++) print edge[i] }')" || return 0
  devlog_since="${res%%$'\n'*}"
  devlog_edge=""
  case "$res" in *$'\n'*) devlog_edge="${res#*$'\n'}" ;; esac
}
# One poll of a logcat without -v epoch: dumps the whole ring and appends the lines the devlog does not hold, counted,
# so of two identical lines the second is kept too. No position is kept and no time compared: lines the ring dropped
# (wrapped, or pruned from the middle) and a new day or year change nothing, and a dump cut short is made up by the
# next one. Reads the whole devlog each time; only the dump's lines are held in memory.
poll_devlog_threadtime() {
  local chunk rc=0
  chunk="$(adbr logcat -d -v threadtime -b main -b system -b crash -b events)" || rc=$?
  [ "$rc" = 0 ] || return 0
  # awk fails, and the poll does not count, when no line is threadtime-stamped (an adb or logcat error message).
  # LC_ALL=C: lines are compared byte for byte, whatever the app logged.
  printf '%s\n' "$chunk" | LC_ALL=C awk -v out="$devlog" '
    /^--------- / { next }
    { line[++n] = $0; dumped[$0] = 1 }
    /^[0-9][0-9]-[0-9][0-9] [0-9][0-9]:/ { stamped = 1 }
    END {
      if (!stamped) exit 1
      while ((getline old < out) > 0) if (old in dumped) kept[old]++
      close(out)
      for (i = 1; i <= n; i++) if (kept[line[i]] > 0) kept[line[i]]--; else print line[i] >> out
    }' || return 0
  devlog_polls=$((devlog_polls + 1))
}
# The last poll, up to the end of the run. When no poll got an answer, one end-of-run dump is the fallback.
end_devlog() {
  poll_devlog
  if [ "$devlog_polls" = 0 ]; then
    adbr logcat -d -b main -b system -b crash -b events > "$devlog" || true
  fi
}
# Names the kept log with its heartbeat summary and, without results, its crash lines; an empty log is removed
# unless $1 is 1.
report_devlog() {
  if [ "$1" != 1 ] && [ ! -s "$devlog" ]; then rm -f "$devlog"; return 0; fi
  echo "run-device-tests: device log $devlog"
  # Reporting only (#1297): a stalled run keeps its exit code, but its STALL SUSPECTED line says to rerun it.
  python3 "$repo/Tools~/unity/summarize_heartbeats.py" --prefix "run-device-tests: " "$devlog" || true
  if [ ! -s "$xml" ]; then
    grep -E "Fatal signal|FATAL EXCEPTION|DEBUG +: |lowmemorykiller|lmkd|am_proc_died|am_kill|Process $pkg_id .*died" "$devlog" | head -20 || true
  fi
}

# The poll loop beside Unity, run in its own process group (set -m), so one signal ends it together with the adb
# call or the sleep it is in. It hands the poll position back through $devlog.state when $devlog.stop appears.
devlog_loop=""
# False once $devlog.stop appears, and when the script is gone without running its trap (SIGKILL; $$ is its pid).
devlog_loop_wanted() { [ ! -e "$devlog.stop" ] && kill -0 "$$" 2>/dev/null; }
poll_devlog_loop() {
  local waited
  # A failed poll is asked again by the next one: no WSL outage back-off here.
  win=0
  # GNU timeout(1) moves to a process group of its own, out of the reach of that signal, unless --foreground.
  [ "${adb_timeout[0]:-}" != timeout ] || adb_timeout=(timeout --foreground 120)
  while devlog_loop_wanted; do
    poll_devlog
    for ((waited = 0; waited < device_poll_s; waited++)); do
      devlog_loop_wanted || break
      sleep 1
    done
  done
  printf '%s\n%s\n%s\n%s\n' "$devlog_since" "$devlog_polls" "$devlog_threadtime" "$devlog_edge" > "$devlog.state"
}
# Every way out while the loop runs: exit inside wsl_unity_launch, Ctrl-C, a fatal signal (bash runs EXIT then).
# shellcheck disable=SC2317,SC2329  # called by the EXIT trap
abort_devlog_loop() {
  [ -n "$devlog_loop" ] || return 0
  kill -KILL -- "-$devlog_loop" 2>/dev/null || true
  wait "$devlog_loop" 2>/dev/null || true
  devlog_loop=""
  rm -f "$devlog.stop" "$devlog.state"
  [ ! -s "$devlog" ] || echo "run-device-tests: device log $devlog"
}
start_devlog_loop() {
  trap abort_devlog_loop EXIT
  # Without this trap bash goes on after a Ctrl-C that Unity handled by exiting.
  trap 'exit 130' INT
  set -m
  poll_devlog_loop </dev/null >/dev/null 2>&1 &
  devlog_loop=$!
  set +m
}
# Unity returned: lets the poll in flight finish, so every line is written once.
stop_devlog_loop() {
  : > "$devlog.stop"
  wait "$devlog_loop" || true
  devlog_loop=""
  trap - EXIT INT
  if [ -s "$devlog.state" ]; then
    { IFS= read -r devlog_since; IFS= read -r devlog_polls; IFS= read -r devlog_threadtime
      devlog_edge="$(cat)"; } < "$devlog.state"
  fi
  rm -f "$devlog.stop" "$devlog.state"
}

# The suspend driver (--suspend-cycles, #1312; header). A cycle that is interrupted or loses adb still resumes the
# player: suspend_pid holds its pid from before the kill -STOP until a kill -CONT is confirmed, and the EXIT trap
# sends that. From the kill -STOP to the last kill -CONT try this shell expands no command or process substitution:
# bash 5.2 can skip the EXIT trap, or fail to parse the signal's trap, for a signal that arrives during one (#1889).
# So suspend_state reads adb's answer through the file suspend_out and leaves its result in suspend_now.
# suspend_settle_s, suspend_tries, suspend_ping_s, suspend_stop_s, suspend_cont_s and suspend_resume_wait_s are the
# tool tests' knobs.
suspend_pid=""; suspend_seen=""; suspend_dump=""; suspend_asked=0; suspend_frozen=0; suspend_guards=0
suspend_now=""; suspend_out="$devlog.suspend"
suspend_settle_s="${suspend_settle_s:-1}"; suspend_tries="${suspend_tries:-10}"
suspend_resume_wait_s="${suspend_resume_wait_s:-300}"
# The driver's own adb calls are tried once, as shell_answers, and bounded by 10 s or a shorter
# TURBOHTTP_DEVICE_SHELL_TIMEOUT_S: adbr tries a hung call 5 times 120 s, which would leave a player stopped for
# hours. The driver counts its tries and also ends them by the clock: after suspend_stop_s no further try to arm the
# timer or to stop starts (well inside the timer's 60 s grace, so no STOP lands after it fired), and the kill -CONT
# tries end after suspend_cont_s.
suspend_stop_s="${suspend_stop_s:-20}"; suspend_cont_s="${suspend_cont_s:-60}"
suspend_call=()
if [ "${#probe_timeout[@]}" != 0 ]; then
  suspend_call=("${probe_timeout[@]}")
  [ "$shell_timeout_s" -lt 10 ] || suspend_call[${#suspend_call[@]} - 1]=10
fi
# Seconds the device looks for a Ping (stop-on=ping). Two less than the call's bound: a look that outlived its call
# could send its STOP after the cycle.
suspend_ping=0; suspend_ping_s="${suspend_ping_s:-8}"
if [ "${#suspend_call[@]}" != 0 ] && [ "$suspend_ping_s" -gt $((${suspend_call[${#suspend_call[@]} - 1]} - 2)) ]; then
  suspend_ping_s=$((${suspend_call[${#suspend_call[@]} - 1]} - 2))
fi
suspend_adb() {
  ${suspend_call[@]+"${suspend_call[@]}"} "$adb_exe" ${adb_target[@]+"${adb_target[@]}"} "$@" 2>/dev/null | tr -d '\r'
}
# suspend_adb, resent while the call fails, for the calls whose effect nothing reads back (HOME, the activity start):
# repeating either is harmless.
suspend_send() {
  local try end=$((SECONDS + suspend_stop_s))
  for ((try = 0; try < suspend_tries && SECONDS < end; try++)); do
    if suspend_adb "$@" >/dev/null; then return 0; fi
    sleep "$launch_poll_s"
  done
  return 1
}
# The run's TURBOHTTP_ log lines: from the polled device log, from a Unity log dump where no poll gets an answer.
# suspend_refresh runs in this shell (poll_devlog keeps its position in it).
suspend_refresh() {
  poll_devlog
  suspend_dump=""
  if [ "$devlog_polls" = 0 ]; then suspend_dump="$(adbr logcat -d -s Unity:V)" || true; fi
}
suspend_lines() {
  if [ "$devlog_polls" != 0 ]; then grep -a TURBOHTTP_ "$devlog" || true
  else printf '%s\n' "$suspend_dump" | grep -a TURBOHTTP_ || true; fi
}
suspend_since_ready() { suspend_lines | READY="$suspend_seen" awk 'f; $0 == ENVIRON["READY"] { f = 1 }'; }
# True when the test that logged the READY line is over: it must not be backgrounded or started again.
suspend_over() {
  [[ "$(suspend_since_ready)" =~ TURBOHTTP_(SUSPEND_(READY|RESULT)|DEVICE_(FAIL|RUN\ finished)) ]]
}
# The player's pid, empty when no listing shows it.
player_pid() {
  local try out line pid end=$((SECONDS + suspend_stop_s))
  for ((try = 0; try < suspend_tries && SECONDS < end; try++)); do
    out="$(suspend_adb shell "ps -A 2>/dev/null; ps 2>/dev/null; true")" || out=""
    while IFS= read -r line; do
      case "$line" in *[[:space:]]"$pkg_id") read -r _ pid _ <<<"$line"; echo "$pid"; return 0 ;; esac
    done <<<"$out"
    sleep "$launch_poll_s"
  done
}
# One look at process $1, into suspend_now: its /proc state letter (T: stopped), "gone" without the process, empty
# when unknown.
suspend_state() {
  local out=""
  suspend_now=""
  suspend_adb shell "run-as $pkg_id cat /proc/$1/stat 2>&1; true" >"$suspend_out" || return 0
  IFS= read -r -d '' out <"$suspend_out" || true  # status 1 at the end of the file, with out set
  case "$out" in
    "$1 ("*") "*) out="${out##*) }"; suspend_now="${out%% *}" ;;
    *"/proc/$1/stat: No such file"*) suspend_now=gone ;;
  esac
}
# Sends signal $1 (STOP or CONT) to process $2 until its state shows it arrived: an adb or WSL interop error can
# drop a call without a sign (#1312).
suspend_signal() {
  local try limit="$suspend_cont_s" end
  [ "$1" = CONT ] || limit="$suspend_stop_s"
  end=$((SECONDS + limit))
  for ((try = 0; try < suspend_tries && SECONDS < end; try++)); do
    suspend_adb shell "run-as $pkg_id kill -$1 $2" >/dev/null || true
    suspend_state "$2"
    case "$1:$suspend_now" in
      STOP:T) return 0 ;;
      STOP:gone) return 1 ;;
      CONT:T | *:) ;;
      CONT:*) return 0 ;;
    esac
    sleep "$launch_poll_s"
  done
  return 1
}
# Stops process $1 while a Ping is outstanding (#2002). The Pong follows a Ping after 1.5 s, less than a log poll and a
# kill from here can take, so the device does both: it reads the newest announcement until a new one appears, then
# sends the STOP. Bounded reads and not a log stream, which would outlive the player's last line. The echo before the
# kill ends a look whose adb call is gone. The caller confirms the STOP, and sends its own when no Ping came.
# mksh, the device's sh, counts SECONDS from its start. suspend_pid is set: no substitution in this shell.
suspend_stop_at_ping() {
  local try end=$((SECONDS + suspend_stop_s))
  for ((try = 0; try < 2 && SECONDS < end; try++)); do
    suspend_adb shell "p=x; while [ \$SECONDS -lt $suspend_ping_s ]; do\
 n=\$(logcat -d -b main -t 1000 -s Unity:V | grep -o 'PING_IN_FLIGHT n=[0-9]*' | tail -n 1); n=\${n##*=};\
 if [ \$p = x ]; then p=x\$n; elif [ x\$n != x ] && [ x\$n != \$p ]; then\
 echo ping \$n && run-as $pkg_id kill -STOP $1; exit; fi; sleep 0.1; done; echo none" >"$suspend_out" || true
    if grep -q '^ping ' "$suspend_out"; then return 0; fi
    if grep -q '^none' "$suspend_out"; then break; fi  # any other answer: the call was dropped
  done
  return 1
}
# For an adb that is lost while the player is stopped (cable, adb server): a timer on the device resumes process $1
# 60 s after its $2 s in the background. The token keeps an earlier cycle's timer from resuming a later cycle, and
# the device prints it once the timer is started: fails when no try brought it back.
# setsid: a timer in the session of the adb shell keeps that call open until the timer ends (Android 12), so the
# call would hit its time limit and its answer would be lost.
suspend_guard() {
  local try token out guard=turbohttp-suspend-guard end=$((SECONDS + suspend_stop_s))
  for ((try = 0; try < suspend_tries && SECONDS < end; try++)); do
    suspend_guards=$((suspend_guards + 1))
    token="$ts-$$-$suspend_guards"
    out="$(suspend_adb shell "run-as $pkg_id sh -c 'echo $token > $guard || exit; setsid sh -c \"sleep $(($2 + 60));\
 read t < $guard; [ x\\\$t = x$token ] && kill -CONT $1\" </dev/null >/dev/null 2>&1 & echo $token'")" || out=""
    [[ $out != *"$token"* ]] || return 0
    sleep "$launch_poll_s"
  done
  return 1
}
suspend_thaw() {
  [ -n "$suspend_pid" ] || return 0
  if suspend_signal CONT "$suspend_pid"; then suspend_pid=""; return 0; fi
  echo "run-device-tests: suspend: could not resume the player (pid $suspend_pid); resume it with" \
    "adb -s $serial shell run-as $pkg_id kill -CONT $suspend_pid" >&2
  return 1
}
# shellcheck disable=SC2317,SC2329  # called by the EXIT trap
suspend_abort() {
  set +e
  # A second Ctrl-C must not leave the player stopped. A handler that does nothing, not '': an ignored signal stays
  # ignored in the children, and a timeout that leaves it so (seen on the Ubuntu 26.04 CI runner) then cannot end a
  # hung adb call.
  trap : INT TERM HUP PIPE
  suspend_thaw
  rm -f "$suspend_out"
}
# One cycle ($1: "c/n", $2: seconds in the background). Fails when the driver must not go on: no player to stop, one
# it could not resume, or one whose test is over.
suspend_cycle() {
  local pid state="" try end s
  suspend_send shell input keyevent KEYCODE_HOME || true
  sleep "$suspend_settle_s"  # Unity's main thread sees the pause first
  pid="$(player_pid)"
  if [ -z "$pid" ]; then echo "run-device-tests: suspend $1: no $pkg_id process to stop"; return 1; fi
  if ! suspend_guard "$pid" "$2"; then
    echo "run-device-tests: suspend $1: did not freeze: the device did not confirm the resume timer, so no" \
      "kill -STOP was sent"
  else
    suspend_pid="$pid"
    if [ "$suspend_ping" = 1 ] && ! suspend_stop_at_ping "$pid"; then
      echo "run-device-tests: suspend $1: no Ping in flight was seen; stopping the player without one"
    fi
    if suspend_signal STOP "$pid"; then
      echo "run-device-tests: suspend $1: stopped pid $pid for $2 s"
      # One second at a time: a signal that arrives while bash starts a sleep does not reach it, and the trap,
      # which resumes the player, waits for that sleep to end (#1977).
      for ((s = 0; s < $2; s++)); do sleep 1; done
      end=$((SECONDS + suspend_stop_s))
      for ((try = 0; try < suspend_tries && SECONDS < end; try++)); do
        suspend_state "$pid"
        state="$suspend_now"
        [ -z "$state" ] || break
        sleep "$launch_poll_s"
      done
      if [ "$state" = T ]; then
        suspend_frozen=$((suspend_frozen + 1))
      else
        echo "run-device-tests: suspend $1: did not freeze: pid $pid was not stopped after $2 s" \
          "(state ${state:-unknown})"
      fi
    else
      echo "run-device-tests: suspend $1: did not freeze: kill -STOP did not stop pid $pid"
    fi
  fi
  suspend_thaw || return 1
  # Starting a player that ended or died would run its tests again, over this run's results.
  suspend_refresh
  if suspend_over || { suspend_state "$pid"; [ "$suspend_now" = gone ]; }; then return 1; fi
  suspend_send shell am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER \
    -n "$pkg_id/com.unity3d.player.UnityPlayerActivity" || true
}
# Runs the cycles of the newest TURBOHTTP_SUSPEND_READY line not driven yet; fails when there is none.
drive_suspend() {
  local ready cycles=0 bg=10 gap=6 c end
  suspend_refresh
  ready="$(suspend_lines | grep -a TURBOHTTP_SUSPEND_READY | tail -n 1)" || true
  [ -n "$ready" ] && [ "$ready" != "$suspend_seen" ] || return 1
  suspend_seen="$ready"
  if [[ $ready =~ \ cycles=([0-9]+) ]]; then cycles="${BASH_REMATCH[1]}"; fi
  if [[ $ready =~ \ bg=([0-9]+) ]]; then bg="${BASH_REMATCH[1]}"; fi
  if [[ $ready =~ \ gap=([0-9]+) ]]; then gap="${BASH_REMATCH[1]}"; fi
  if [[ $ready == *" stop-on=ping"* ]]; then suspend_ping=1; else suspend_ping=0; fi
  suspend_asked=$((suspend_asked + cycles))
  for ((c = 1; c <= cycles; c++)); do
    sleep "$gap"
    suspend_refresh
    if suspend_over; then echo "run-device-tests: suspend: the test ended before cycle $c/$cycles"; break; fi
    suspend_cycle "$c/$cycles" "$bg" || break
    end=$((SECONDS + suspend_resume_wait_s))
    while :; do
      suspend_refresh
      if [[ "$(suspend_since_ready)" == *"TURBOHTTP_SUSPEND_RESUMED n=$c "* ]]; then break; fi
      if suspend_over || [ "$SECONDS" -ge "$end" ]; then
        echo "run-device-tests: suspend $c/$cycles: no TURBOHTTP_SUSPEND_RESUMED n=$c"
        return 0
      fi
      sleep "$launch_poll_s"
    done
  done
}

code=0
if [ "$skip_build" = 0 ]; then
  if [ -z "$serial" ]; then start_devlog_loop; fi
  # A Unity.exe that did not start (no log) is retried, then exit 5: never reported as a build error (#355).
  wsl_unity_launch run-device-tests "$log" "$unity" "${args[@]}"
  code="$unity_code"
  if [ -z "$serial" ]; then stop_devlog_loop; fi
  # Before the install: a player built with another UniTask commit proves nothing, and --skip-build must not find it.
  unitask_check_lock run-device-tests "$proj" "$log" || { if [ -n "$apk" ]; then rm -f "$apk"; fi; exit 2; }
fi

# --serial: Unity only built the APK; install it on the chosen device and launch it. The test player runs
# the suite on start and quits when it is done.
if [ -n "$serial" ]; then
  if [ "$code" != 0 ] || [ ! -s "$apk" ]; then
    echo "run-device-tests: the player build failed (Unity exit $code); see $log"
    grep -E "error CS[0-9]+" "$log" | head -20 || true
    exit 2
  fi
  adbr install -r "$(topath "$apk")" >/dev/null || {
    rc=$?; wsl_exit_if_interop "$rc" run-device-tests "adb.exe did not start (adb install)"
    echo "run-device-tests: adb install on $serial failed" >&2; exit 2
  }
  wake_screen
  launch_player
  # monkey exits 0 even when nothing starts (a parental-control lock screen held the focus): confirm the
  # process, or at least Android's am_proc_start for a player that quit between two checks. Only complete
  # answers can say "did not start"; with any unknown one the wait below takes over.
  started="$(await_process)"
  if [ "$started" = n ]; then
    rc=0; on_device="$(results_state)" || rc=$?
    interop_exit "$rc" "checking $device_file"
    rc=0; proc_start="$(android_proc_started "$pkg_id")" || rc=$?
    interop_exit "$rc" "logcat -b events"
    if [ "$on_device" = n ] && [ "$proc_start" = n ]; then
      focus="$(android_focused_window)"
      echo "run-device-tests: the player did not start on $serial: no $pkg_id process and no am_proc_start" \
        "after the launch (focused window: ${focus:-unknown}); a lock screen or parental control may block it" >&2
      exit 2
    fi
  elif [ "$started" = y ]; then
    # A process left behind the launcher (the screen went off, a dialog took the focus) never starts its run:
    # relaunch it once, then give up naming the focused window instead of waiting out the whole bound. The
    # checks are plain assignments so that an interop exit (5) inside them ends the script under set -e.
    run_start="$(await_run_start)"
    if [ "$run_start" = n ]; then
      echo "run-device-tests: the player runs but did not start its tests (focused window:" \
        "$(android_focused_window)); relaunching it once"
      adbr shell am force-stop "$pkg_id" >/dev/null || true
      wake_screen
      launch_player
      started="$(await_process)"
      run_start=""
      if [ "$started" = y ]; then run_start="$(await_run_start)"; fi
      if [ "$run_start" = n ]; then
        focus="$(android_focused_window)"
        echo "run-device-tests: the player on $serial did not reach the foreground after a relaunch (focused" \
          "window: ${focus:-unknown}): close what holds the screen and rerun with --skip-build" >&2
        adbr shell am force-stop "$pkg_id" >/dev/null || true
        exit 2
      fi
    fi
  else
    echo "run-device-tests: adb did not answer every launch check; waiting for the player"
  fi
  echo "run-device-tests: installed and launched on $serial"
fi

# Stall evidence (#1297): while the player's newest TURBOHTTP_DEVICE_HEARTBEAT is flagged (summarize_heartbeats.py
# --live: guest stall, thread-pool starvation, blocked main thread, or heartbeats gone silent), take the host load,
# a per-thread top of the player and a native thread dump (debuggerd -b; through su on emulator and userdebug
# images, which let the shell user dump another app) into $cache/stall-Android-<tag>-<ts>-<n>.txt. At most
# stall_dumps_max (2) per run, stall_gap_s (300) apart, so one long stall costs two dumps.
stall_dumps=0; stall_last=0; stall_dumps_max="${stall_dumps_max:-2}"; stall_gap_s="${stall_gap_s:-300}"
check_stall() {
  local flag now pid f
  [ "$stall_dumps" -lt "$stall_dumps_max" ] || return 0
  flag="$(python3 "$repo/Tools~/unity/summarize_heartbeats.py" --live "$devlog" 2>/dev/null)" && return 0
  [ -n "$flag" ] || return 0
  now="$(date +%s)"
  [ "$stall_last" = 0 ] || [ $(( now - stall_last )) -ge "$stall_gap_s" ] || return 0
  stall_dumps=$(( stall_dumps + 1 )); stall_last="$now"
  f="$cache/stall-Android-$tag-$ts-$stall_dumps.txt"
  pid="$(adbr shell pidof "$pkg_id" || true)"
  {
    echo "# stall suspected ($flag) at $(date -u +%Y-%m-%dT%H:%M:%SZ) host time; player pid ${pid:-unknown}"
    echo "## host load (/proc/loadavg; from WSL this is the WSL view)"
    cat /proc/loadavg 2>/dev/null || true
    if [ "$win" = 1 ]; then
      echo "## Windows host CPU % and emulator processes"
      ${adb_timeout[@]+"${adb_timeout[@]}"} powershell.exe -NoProfile -NonInteractive -Command \
        "(Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average; Get-Process qemu-system*,emulator* -ErrorAction SilentlyContinue | Format-Table Id,ProcessName,CPU,WorkingSet64 -AutoSize" \
        2>/dev/null | tr -d '\r' || true
    fi
    if [ -n "$pid" ]; then
      echo "## top -H -p $pid (guest)"
      adbr shell top -b -n 1 -H -p "$pid" | head -80 || true
      echo "## debuggerd -b $pid"
      adbr shell su 0 debuggerd -b "$pid" || adbr shell debuggerd -b "$pid" || true
    fi
  } > "$f" 2>&1
  echo "run-device-tests: stall suspected ($flag); host load, threads and native dump in $f"
}

# Progress bound (#1658): a player whose process lives can still never start its tests, or stop. The newest
# heartbeat says which: its test= stays empty until the first test starts, and its n and up_s move on every one
# (every 15 s, also while a test blocks the main thread). Sets stop_reason when
#   no heartbeat has named a running test within start_wait_s of the wait, or
#   no new heartbeat came for heartbeat_wait_s, on at least 3 checks in a row (a resumed host needs a moment).
# A verdict needs a fresh dump of the Unity log to agree: the polled device log falls behind while polls fail and,
# with epoch polls, after a guest clock that stepped back. A dump that failed or came back empty decides nothing.
newest_beat() { grep -aoE 'TURBOHTTP_DEVICE_HEARTBEAT (n|error)=.*' "$@" | tail -n 1 || true; }
test_named() { [[ $1 =~ \ test=[^[:space:]] ]]; }
log_beat=""; dump_beat=""; beat_at=0; stale=0; test_started=0
check_progress() {
  local now beat dump
  now="$(date +%s)"
  beat="$(newest_beat "$devlog")"
  # The player's heartbeat thread died, so silence says nothing: only the overall deadline is left.
  case "$beat" in 'TURBOHTTP_DEVICE_HEARTBEAT error='*) return 0 ;; esac
  if [ -n "$beat" ] && [ "$beat" != "$log_beat" ]; then
    log_beat="$beat"; beat_at="$now"; stale=0
    if test_named "$beat"; then test_started=1; fi
  else
    stale=$((stale + 1))
  fi
  if [ "$test_started" = 1 ]; then
    [ "$stale" -ge 3 ] && [ $((now - beat_at)) -ge "$heartbeat_wait_s" ] || return 0
  else
    [ $((now - wait_start)) -ge "$start_wait_s" ] || return 0
  fi
  dump="$(adbr logcat -d -s Unity:V)" || return 0
  [ -n "$dump" ] || return 0
  beat="$(newest_beat <<<"$dump")"
  case "$beat" in 'TURBOHTTP_DEVICE_HEARTBEAT error='*) return 0 ;; esac
  if [ "$test_started" = 0 ]; then
    if test_named "$beat"; then
      test_started=1; dump_beat="$beat"; beat_at="$now"; stale=0
    elif [ -n "$beat$log_beat" ]; then
      stop_reason="no test started within $start_wait_s s (the heartbeats name no running test)"
    else
      stop_reason="no test started within $start_wait_s s (no heartbeat was logged)"
    fi
  elif [ -n "$beat" ] && [ "$beat" != "$log_beat" ] && [ "$beat" != "$dump_beat" ]; then
    dump_beat="$beat"; beat_at="$now"; stale=0
  else
    stop_reason="no new heartbeat for $heartbeat_wait_s s"
  fi
}

# The player keeps running when the editor gives up on the player connection: wait for the device-side
# result file and pull it. The wait ends early when the player process is gone (never installed after a
# compile or build error, or crashed), or when the device or the run stopped moving (stop_reason, #1658);
# TURBOHTTP_DEVICE_TEST_WAIT_MIN (default 120 minutes, the full suite took 70 on a OnePlus 7) bounds the rest.
stop_reason=""
# No clash with the devlog loop's traps: that loop runs only without --serial.
if [ "$suspend" = 1 ]; then
  trap suspend_abort EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  trap 'exit 129' HUP
fi
if [ ! -f "$xml" ]; then
  echo "run-device-tests: no results over the player connection; waiting for the device-side result file"
  : >> "$devlog"
  deadline=$(( $(date +%s) + ${TURBOHTTP_DEVICE_TEST_WAIT_MIN:-120} * 60 ))
  left=0; gone=0; unknown=0; found=0; mute=0
  wait_start="$(date +%s)"
  while :; do
    if [ "$(date +%s)" -ge "$deadline" ]; then
      echo "run-device-tests: no result file within ${TURBOHTTP_DEVICE_TEST_WAIT_MIN:-120} minutes; the player" \
        "may still be running (a next run refuses to replace it until it ends or is stopped)"
      break
    fi
    # A --serial device that left adb twice in a row (an emulator that was stopped or died) cannot finish
    # the run; a failed adb call is not counted.
    if [ -n "$serial" ] && [ "$(serial_listed || true)" = n ]; then
      left=$(( left + 1 ))
      if [ "$left" -ge 2 ]; then
        echo "run-device-tests: $serial is no longer on adb"
        break
      fi
      sleep "$device_poll_s"
      continue
    fi
    left=0
    # One short check goes first: every call below retries for minutes on a hung shell (a wedged guest keeps its
    # serial on adb). From WSL, adb.exe not starting is an interop outage (#355), not the device's silence.
    if ! shell_answers; then
      if [ "$win" != 1 ] || wsl_interop_up; then mute=$((mute + 1)); fi
      if [ "$mute" -ge "$shell_checks" ]; then
        stop_reason="the device did not answer adb shell on $mute checks in a row (restart it)"
        break
      fi
      sleep "$device_poll_s"
      continue
    fi
    mute=0
    poll_devlog
    if results_on_device; then found=1; break; fi
    if [ "$suspend" = 1 ]; then
      if [ -n "$suspend_pid" ]; then suspend_thaw || true; fi  # one the last cycle could not resume
      # The progress bound starts over after the cycles: a stopped player logs no heartbeat.
      if drive_suspend; then stale=0; beat_at="$(date +%s)"; continue; fi
    fi
    check_stall
    # Only complete answers without the process mean the player is gone, three in a row; an unknown answer
    # (adb failed, empty or truncated output) neither counts nor resets, and keeps waiting.
    case "$(player_running)" in
      y) gone=0; unknown=0; check_progress ;;
      '')
        unknown=$(( unknown + 1 ))
        if [ "$unknown" = 3 ]; then
          echo "run-device-tests: adb gave no answer to the process check 3 times in a row; still waiting" \
            "(another adb client may have restarted the shared adb server)"
        fi
        check_progress
        ;;
      n)
        unknown=0
        gone=$(( gone + 1 ))
        if [ "$gone" -ge 3 ]; then
          echo "run-device-tests: the player ($pkg_id) is not running (gone on $gone checks in a row)"
          break
        fi
        ;;
    esac
    [ -z "$stop_reason" ] || break
    sleep "$device_poll_s"
  done
  # A device that left adb or stopped answering is not asked again: each call would take minutes to fail.
  reachable=1
  if [ "$left" -ge 2 ] || [ "$mute" -ge "$shell_checks" ]; then reachable=0; fi
  # Also after the deadline: a player that just finished may have written the file since the last check.
  if [ "$reachable" = 1 ]; then pull_results "$found"; fi
  # A player that wrote its result file is done, but it does not always quit: stop it so it does not hold
  # the device (and a next run need not replace it).
  if [ -s "$xml" ]; then adbr shell am force-stop "$pkg_id" >/dev/null || true; fi
  if [ "$reachable" = 1 ]; then
    adbr logcat -d -s Unity:V | grep -E "TURBOHTTP_(DEVICE_(RUN|FAIL)|SUSPEND_(RESUMED|RESULT))" | sed 's/^/  device: /' | head -60 || true
    end_devlog
  fi
  # Keep the device log of every run: the device (an emulator) may be gone afterwards, and a device that left
  # adb still leaves what the polls took before it went.
  report_devlog "$reachable"
  if [ -s "$xml" ]; then
    code="$(python3 -c 'import sys, xml.etree.ElementTree as ET; print(0 if ET.parse(sys.argv[1]).getroot().get("failed") == "0" else 1)' "$xml" 2>/dev/null || echo 2)"
  else
    rm -f "$xml"
  fi
elif [ -z "$serial" ]; then
  # Results came over the player connection: the log polled while Unity held the run is closed here.
  end_devlog
  report_devlog 0
fi

suspend_missed=0
if [ "$suspend" = 1 ]; then
  if [ "$suspend_asked" = 0 ]; then
    suspend_missed=1
    echo "run-device-tests: suspend-cycles: no TURBOHTTP_SUSPEND_READY was seen (the filter must select a suspend test)"
  else
    [ "$suspend_frozen" -ge "$suspend_asked" ] || suspend_missed=1
    echo "run-device-tests: suspend-cycles: $suspend_frozen of $suspend_asked cycles froze the process" \
      "(a heartbeat STALL SUSPECTED line for a frozen cycle is the freeze itself)"
  fi
fi

# A stopped run is neither a pass nor a test failure. A result file that arrived after all counts as usual.
if [ -n "$stop_reason" ] && [ ! -f "$xml" ]; then
  if [ "$reachable" = 1 ]; then
    echo "run-device-tests: the player may still be running; stop it with adb ${serial:+-s $serial }shell am force-stop $pkg_id"
  fi
  echo "run-device-tests: run stopped: $stop_reason; not a test result, rerun it (exit $stopped_exit)"
  exit "$stopped_exit"
fi
if [ ! -f "$xml" ]; then
  echo "run-device-tests: no results (Unity exit $code; compile or build error, player crash, or wait timeout); see $log"
  grep -E "error CS[0-9]+" "$log" | head -20 || true
  exit 2
fi
is_filtered=0
if [ -n "$filter" ] || [ -n "$category" ]; then is_filtered=1; fi
# Failures keep exit 1; the skip gates (an unexplained skip, or more skips than Tools~/unity/skip-baseline.txt
# allows for an unfiltered run, #151) and the total gates (no test ran, or an unfiltered run below the
# Player-Android min-total, #903) exit 4 so a vanished test cannot pass silently.
set +e
# A player skips more platform-scoped [env] tests than the host editor: its own baseline key (#341).
python3 "$repo/Tools~/unity/summarize_results.py" "$xml" "$baseline_key" "$is_filtered" "$repo/Tools~/unity/skip-baseline.txt"
gate=$?
# --with-unitask: as run-tests.sh, a run in which no UniTask adapter test ran proves nothing.
if [ "$unitask" != 0 ] && ! python3 "$repo/Tools~/ci/unitask_pin.py" check-results "$xml" && [ "$gate" = 0 ]; then
  gate=4
fi
# An inconclusive suspend test passes the skip gate above (its reason names #2002), but the run proved nothing.
if [ "$suspend" = 1 ] && ! python3 "$repo/Tools~/unity/suspend_verdict.py" run-device-tests "$xml" && [ "$gate" = 0 ]; then
  gate=4
fi
set -e
echo "run-device-tests: results $xml, log $log"
if [ "$code" != 0 ] || [ "$suspend_missed" != 0 ]; then exit 1; fi
if [ "$gate" != 0 ]; then exit "$gate"; fi
exit 0
