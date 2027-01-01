#!/usr/bin/env bash
# Runs TurboHTTP's Unity Test Runner suites from a throwaway Unity project that consumes
# a synced copy of this package (keeps Library/ and .meta churn out of the repo).
#
#   UNITY_PATH=<Unity 2022.3 editor binary> \
#     Tools~/unity/run-tests.sh --platform EditMode|PlayMode [--filter <regex>] [--category <name>] [--integration] [--with-unitask[=local]]
#     Tools~/unity/run-tests.sh --platform StandaloneWindows64 --backend Mono|IL2CPP [--filter <regex>] [--category <name>]
#     Tools~/unity/run-tests.sh --platform StandaloneOSX --backend Mono|IL2CPP [--filter <regex>] [--category <name>]
#
# --platform StandaloneWindows64 (#404) runs the PlayMode suite in a Windows x86_64 standalone test player: the
# Unity Test Runner builds the player (-runTests -testPlatform StandaloneWindows64), starts it on the editor's host
# and reads its results over the player connection. --backend picks the scripting backend: Mono (stripping
# Disabled, Unity's default) or IL2CPP (stripping High; needs the Windows IL2CPP module and a Visual Studio C++
# toolchain on the editor host). It needs a Windows editor (Unity.exe, driven from WSL), uses its own project
# (UNITY_STANDALONE_TEST_PROJECT, default <cache>/standalone-testproj) so the scripting backend never changes the
# host project, and writes results-StandaloneWindows64-<backend>-<ts>.xml, the name platform_matrix.py reads for
# the standalone-windows cell. The player opens a window on the host's desktop: it is not headless. The gates use
# the Player-StandaloneWindows64 entries of Tools~/unity/skip-baseline.txt.
# Both standalone platforms run with vsync off in every quality level of the standalone project (#1939): the player
# sends one result message per frame, and Windows draws a covered window at about one frame per second with vsync on.
# --platform StandaloneOSX does the same with a macOS editor on a Mac (#286): results-StandaloneOSX-<backend>-<ts>.xml
# (the standalone-macos cell) and the Player-StandaloneOSX baseline entries.
# A Win64 player that hangs (#1309, win_player_guard.sh): the player is built under <cache>/players/<run id> and writes
# running-test markers; one still running after the editor exited is reported with where it stopped ("run-tests:
# player: stopped ..."), its Player.log and (with procdump, TURBOHTTP_PROCDUMP) a dump are kept, and that process, and
# no other, is ended. The run's exit code is unchanged.
#
# WSL with a Windows editor: point UNITY_PATH at Unity.exe under /mnt/<drive>/... The package copy,
# test project, results and log then live under %LOCALAPPDATA%\turbohttp (Unity cannot run a project
# from a \\wsl$ path) and every path handed to Unity is converted with wslpath -m.
#
#   UNITY_PATH=/mnt/<drive>/<Unity 2022.3 editor>/Editor/Unity.exe Tools~/unity/run-tests.sh --platform EditMode
#
# --integration (implied by --category ExternalNetwork) defines TURBOHTTP_INTEGRATION_TESTS for the run so the
# internet-facing blocks guarded by it compile (TLS integration, BouncyCastle/SslStream providers, pool tests,
# #263). The define is written to the test project for that run and removed again on every other run, so a
# scoped run never compiles them. The ExternalNetwork host run is
#   Tools~/unity/run-tests.sh --platform PlayMode --category ExternalNetwork
# and needs the public internet (testing.md, "Host-editor gates").
#
# --with-unitask (#311) adds com.cysharp.unitask, from the Cysharp git repo at the tag pinned in
# Tools~/ci/unitask_pin.py, to the test project's manifest so TurboHTTP.UniTask, TurboHTTP.UniTask.WebSocket
# and TurboHTTP.Tests.UniTask compile (their versionDefines set TURBOHTTP_UNITASK). After the run the
# package's commit in Packages/packages-lock.json must equal the pinned SHA (else exit 2), and at least one
# UniTask adapter test must have run (else exit 4; they are PlayMode tests). Without the flag the entry is
# removed again, so a later run never compiles them. Needs git and GitHub access for the package fetch:
#   Tools~/unity/run-tests.sh --platform PlayMode --with-unitask --filter 'UniTaskCancellationTests'
# Unity resolves git packages only with git on the editor host's PATH. --with-unitask=local installs the
# same pinned commit from the SHA-verified checkout the shadow build uses (unitask_pin.py fetch, git in
# WSL), copied next to the test project as a file: package; the lock must then name that copy.
# The player runners take the same flag through the shared step, unitask-project.sh (#1644).
#
# Without --filter/--category the whole suite runs; do that only for the periodic host-editor run
# (testing.md, "Host-editor gates"), never per change.
#
# Exit codes: 0 pass, 1 test failures, 2 usage/setup error (incl. a UniTask commit other than the pin), 3 Unity not installed (prints
# UNITY_UNAVAILABLE; CI never runs Unity (no license, #188): this script in a host editor is the Unity gate), 4 skip gate
# (a skipped test without an #issue or [env] reason, or an unfiltered run skipping more tests than
# Tools~/unity/skip-baseline.txt allows; summarize_results.py, #151) or total gate (no test ran, e.g. a filter
# that matches nothing; or an unfiltered run below the min-total entry of that file, #903), 5 WSL interop unavailable (a Windows editor
# driven from WSL: cmd.exe or Unity.exe did not start through about two minutes of retries, wsl-interop.sh, #355). Env: UNITY_TEST_PROJECT (default
# <cache>/testproj), UNITY_PACKAGE_COPY (default <cache>/package), where <cache> is
# ~/.cache/turbohttp, or %LOCALAPPDATA%\turbohttp for a Windows editor driven from WSL.
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
# shellcheck source=Tools~/unity/wsl-interop.sh
. "$repo/Tools~/unity/wsl-interop.sh"
# shellcheck source=Tools~/unity/unitask-project.sh
. "$repo/Tools~/unity/unitask-project.sh"
# shellcheck source=Tools~/unity/win_player_guard.sh
. "$repo/Tools~/unity/win_player_guard.sh"
platform=""; filter=""; category=""; integration=0; unitask=0; backend=""
while [ $# -gt 0 ]; do
  case "$1" in
    --platform) platform="$2"; shift 2 ;;
    --filter) filter="$2"; shift 2 ;;
    --category) category="$2"; shift 2 ;;
    --integration) integration=1; shift ;;
    --with-unitask) unitask=git; shift ;;
    --with-unitask=local) unitask=local; shift ;;
    --backend) backend="$2"; shift 2 ;;
    *) echo "usage: $0 --platform EditMode|PlayMode|StandaloneWindows64|StandaloneOSX [--backend Mono|IL2CPP] [--filter regex] [--category name] [--integration] [--with-unitask[=local]]" >&2; exit 2 ;;
  esac
done
case "$platform" in
  EditMode|PlayMode)
    [ -z "$backend" ] || { echo "run-tests: --backend applies to the standalone platforms" >&2; exit 2; } ;;
  StandaloneWindows64|StandaloneOSX)
    case "$backend" in Mono|IL2CPP) ;; *) echo "run-tests: --platform $platform needs --backend Mono|IL2CPP" >&2; exit 2 ;; esac
    [ "$unitask" = 0 ] || { echo "run-tests: --with-unitask applies to the editor platforms" >&2; exit 2; } ;;
  *) echo "run-tests: --platform EditMode|PlayMode|StandaloneWindows64|StandaloneOSX required" >&2; exit 2 ;;
esac
standalone=0
case "$platform" in Standalone*) standalone=1 ;; esac
if [ "$category" = ExternalNetwork ]; then integration=1; fi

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
if [ "$platform" = StandaloneWindows64 ] && [ "$win" != 1 ]; then
  echo "run-tests: --platform StandaloneWindows64 needs a Windows editor (UNITY_PATH=<...>/Unity.exe, driven from WSL)" >&2
  exit 2
fi
# A macOS test player is built and started by a Mac editor on its own host (#286, #99).
if [ "$platform" = StandaloneOSX ] && { [ "$win" = 1 ] || [ "$(uname -s)" != Darwin ]; }; then
  echo "run-tests: --platform StandaloneOSX needs a macOS editor (UNITY_PATH=<...>/Unity.app/Contents/MacOS/Unity)" >&2
  exit 2
fi

if [ "$win" = 1 ]; then
  # A failed lookup is never exit 1 ("test failures"): exit 5 for an interop outage, else 2 (wsl-interop.sh).
  wsl_resolve_localappdata run-tests
  cache="$wsl_localappdata/turbohttp"
else
  cache="${XDG_CACHE_HOME:-$HOME/.cache}/turbohttp"
fi
proj="${UNITY_TEST_PROJECT:-$cache/testproj}"
if [ "$standalone" = 1 ]; then proj="${UNITY_STANDALONE_TEST_PROJECT:-$cache/standalone-testproj}"; fi
pkg="${UNITY_PACKAGE_COPY:-$cache/package}"
mkdir -p "$cache"

rsync -a --delete --exclude='.git/' --exclude='.build/' --exclude='.tools/' --exclude='Library/' \
  --exclude='Temp/' --exclude='Logs/' --exclude='.DS_Store' --exclude='.claude/' --exclude='Tools~/' \
  "$repo/" "$pkg/"

if [ ! -d "$proj/ProjectSettings" ]; then
  wsl_unity_launch run-tests "$cache/create.log" \
    "$unity" -batchmode -nographics -quit -createProject "$(topath "$proj")" -logFile "$(topath "$cache/create.log")"
  [ "$unity_code" = 0 ] || { echo "run-tests: creating $proj failed (Unity exit $unity_code); see $cache/create.log" >&2; exit 2; }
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
# com.cysharp.unitask (#311) only for --with-unitask; removed otherwise, like TURBOHTTP_INTEGRATION_TESTS below.
unitask_install run-tests "$unitask" "$proj/Packages/manifest.json"
# BouncyCastle is opt-in (TURBOHTTP_BOUNCYCASTLE, #196); the TLS suites need it compiled, so the
# test project defines it for the Standalone group (the Editor's group) in its Player settings.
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
    print("run-tests: no scriptingDefineSymbols in " + path, file=sys.stderr)
    sys.exit(2)
entries = [] if m.group(1).strip() == "{}" else m.group(2).splitlines()
for i, line in enumerate(entries):
    key, _, value = line.strip().partition(":")
    if key == "Standalone":
        symbols = [s for s in value.strip().split(";") if s and s not in managed]
        entries[i] = "    Standalone: " + ";".join(symbols + sorted(wanted))
        break
else:
    entries.append("    Standalone: " + ";".join(sorted(wanted)))
block = "  scriptingDefineSymbols:\n" + "".join(e + "\n" for e in entries)
new = text[:m.start()] + block + text[m.end():]
if new != text:
    open(path, "w", encoding="utf-8").write(new)
PY

# Vsync off for the standalone test player, in every quality level and on every run, so a project from an earlier
# run gets it too (#1939).
if [ "$standalone" = 1 ]; then
  python3 - "$proj/ProjectSettings/QualitySettings.asset" <<'PY'
import os, re, sys
path = sys.argv[1]
text = ""
if os.path.isfile(path):
    with open(path, encoding="utf-8", newline="") as f:
        text = f.read()
new, levels = re.subn(r"^([ \t]+vSyncCount:)[ \t]*\d+", r"\1 0", text, flags=re.M)
if not levels:
    print("run-tests: no vSyncCount in " + path, file=sys.stderr)
    sys.exit(2)
if new != text:
    with open(path, "w", encoding="utf-8", newline="") as f:
        f.write(new)
PY
fi

# The standalone test player's scripting backend and stripping level, set by the Test Runner's build hook (#404). Only
# the standalone project gets the hook; the backend reaches it as -turbohttpBackend on the editor command line.
if [ "$standalone" = 1 ]; then
  mkdir -p "$proj/Assets/Editor"
  cat > "$proj/Assets/Editor/TurboHttpStandaloneTestBuild.cs" <<'CS'
// Written by Tools~/unity/run-tests.sh --platform StandaloneWindows64|StandaloneOSX (#404): the scripting backend and managed
// stripping level of the standalone test player the Unity Test Runner builds, starts and reads over the player connection.
using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.TestTools;
using UnityEngine;

[assembly: TestPlayerBuildModifier(typeof(TurboHttpStandaloneTestBuild))]

public class TurboHttpStandaloneTestBuild : ITestPlayerBuildModifier
{
    public BuildPlayerOptions ModifyOptions(BuildPlayerOptions options)
    {
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "-turbohttpBackend");
        var il2cpp = i >= 0 && i + 1 < args.Length && args[i + 1] == "IL2CPP";
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone,
            il2cpp ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x);
        PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Standalone,
            il2cpp ? ManagedStrippingLevel.High : ManagedStrippingLevel.Disabled);
        Debug.Log("TURBOHTTP_STANDALONE_BUILD target=" + options.target + " backend=" + (il2cpp ? "IL2CPP" : "Mono")
            + " stripping=" + PlayerSettings.GetManagedStrippingLevel(NamedBuildTarget.Standalone)
            + " cpp=" + PlayerSettings.GetIl2CppCompilerConfiguration(NamedBuildTarget.Standalone)
            + " unity=" + Application.unityVersion);
        // Win64 (#1309): the player is built at this run's own path, so the run can tell its process from any other.
        var p = Array.IndexOf(args, "-turbohttpPlayer");
        if (p >= 0 && p + 1 < args.Length) options.locationPathName = args[p + 1];
        Debug.Log("TURBOHTTP_STANDALONE_PLAYER path=" + options.locationPathName);
        return options;
    }
}
CS
fi

ts="$(date +%Y%m%d-%H%M%S)"
# A standalone player's result name carries its backend: results-<StandaloneWindows64|StandaloneOSX>-<backend>-<ts>.xml (platform_matrix.py).
run_name="$platform${backend:+-$backend}"
xml="$cache/results-$run_name-$ts.xml"; log="$cache/unity-$run_name-$ts.log"
args=(-batchmode -projectPath "$(topath "$proj")" -runTests -testPlatform "$platform"
      -testResults "$(topath "$xml")" -logFile "$(topath "$log")")
if [ "$standalone" = 1 ]; then args+=(-buildTarget "$platform" -turbohttpBackend "$backend"); fi
# Editor-window tests need graphics in EditMode.
[ "$platform" = PlayMode ] && args+=(-nographics)
[ -n "$filter" ] && args+=(-testFilter "$filter")
[ -n "$category" ] && args+=(-testCategory "$category")

if [ "$platform" = StandaloneWindows64 ]; then
  win_player_prepare "$proj" "$cache" "$run_name-$ts"
  args+=(-turbohttpPlayer "$(topath "$win_player_exe")")
  # An interrupted run ends its player too.
  trap 'if [ "$win_player_armed" = 1 ]; then win_player_guard "$log" 0 || true; fi' EXIT
fi

# A Unity.exe that did not start (no log) is retried, then exit 5: never reported as compile errors (#355).
wsl_unity_launch run-tests "$log" "$unity" "${args[@]}"
code="$unity_code"

if [ "$win_player_armed" = 1 ]; then
  have_results=0
  [ ! -f "$xml" ] || have_results=1
  win_player_guard "$log" "$have_results" || echo "run-tests: player: the guard failed; check for a leftover test player"
fi

# Unity wrote the resolved packages before compiling: a moved tag or stale pin voids the run (#311).
unitask_check_lock run-tests "$proj" "$log" || exit 2

if [ ! -f "$xml" ]; then
  echo "run-tests: no results (Unity exit $code); compile errors? see $log"
  grep -E "error CS[0-9]+" "$log" | head -20 || true
  # A test player that did not build is not a compile error: say why (an IL2CPP player needs the C++ toolchain).
  if [ "$standalone" = 1 ]; then
    grep -m3 -E "Could not set up a toolchain|Build Finished, Result: Failure|BuildFailedException" "$log" || true
  fi
  exit 2
fi
is_filtered=0
if [ -n "$filter" ] || [ -n "$category" ]; then is_filtered=1; fi
# Failures keep exit 1; the skip gates (an unexplained skip, or more skips than Tools~/unity/skip-baseline.txt
# allows for an unfiltered run, #151) and the total gates (no test ran, or an unfiltered run below its min-total,
# #903) exit 4 so a vanished test cannot pass silently.
set +e
# A standalone player skips other platform-scoped [env] tests than the host editor: its own key (#341).
baseline_key="$platform"
if [ "$standalone" = 1 ]; then baseline_key="Player-$platform"; fi
python3 "$repo/Tools~/unity/summarize_results.py" "$xml" "$baseline_key" "$is_filtered" "$repo/Tools~/unity/skip-baseline.txt"
gate=$?
# --with-unitask is the UniTask adapter gate: a run in which none of those tests ran proves nothing.
if [ "$unitask" != 0 ] && ! python3 "$repo/Tools~/ci/unitask_pin.py" check-results "$xml" && [ "$gate" = 0 ]; then
  gate=4
fi
set -e
echo "run-tests: results $xml, log $log"
if [ "$code" != 0 ]; then exit 1; fi
if [ "$gate" != 0 ]; then exit "$gate"; fi
exit 0
