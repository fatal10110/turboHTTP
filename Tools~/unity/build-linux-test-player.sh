#!/usr/bin/env bash
# Builds TurboHTTP's PlayMode suite as a Linux x86_64 test player, Mono or IL2CPP (#1524, #1968), for
# run-linux-player-tests.sh: the Unity Test Runner builds the player of a throwaway test project that consumes a synced
# copy of this package, WITHOUT running it. The player has BouncyCastle in (TURBOHTTP_BOUNCYCASTLE), incremental GC off (with it on, the 2022.3 Mono
# player dies with SIGSEGV in the garbage collector) and the results callback that quits it. --backend picks the
# scripting backend, as in run-tests.sh: Mono (default; stripping Disabled) or IL2CPP (stripping High).
#
#   UNITY_PATH=<Unity 2022.3 editor binary> \
#     Tools~/unity/build-linux-test-player.sh [--backend Mono|IL2CPP] [--out <dir>] [--filter <regex>] [--category <name>] [--integration]
#       [--with-unitask[=local]]
#
# --with-unitask (#1644) builds the UniTask adapters and their tests into the player, from the pinned commit
# (Tools~/ci/unitask_pin.py; =local for an editor host without git, as run-tests.sh). The build fails when the project
# resolved another commit, and run-linux-player-tests.sh then fails (4) when no UniTask adapter test ran.
# The editor needs Linux Build Support (Mono) or (IL2CPP); a Windows editor cross-compiles IL2CPP with the toolchain
# package it adds to the project itself (com.unity.toolchain.win-x86_64-linux-x86_64). From WSL it may be a Windows
# Unity.exe, which builds under %LOCALAPPDATA%\turbohttp; --out is always a path of this shell. --out (default ~/.cache/turbohttp/linux-test-player)
# receives TurboHttpTests.x86_64 and its data folder; an earlier player of that name there is removed before the
# build, so a failed build leaves no player to run. --filter '!<full test name>' excludes a test; separate several
# filters with ';'. Env: UNITY_LINUX_TEST_PROJECT (default <cache>/linux-testproj), UNITY_LINUX_PACKAGE_COPY (default
# <cache>/linux-package), where <cache> is ~/.cache/turbohttp, or %LOCALAPPDATA%\turbohttp for a Windows editor.
# Exit codes: 0 built, 2 setup or build error, 3 Unity or the Linux build module unavailable, 5 WSL interop
# unavailable (a Windows editor driven from WSL: cmd.exe or Unity.exe did not start through about two minutes of
# retries, wsl-interop.sh, #355).
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
# shellcheck source=Tools~/unity/wsl-interop.sh
. "$repo/Tools~/unity/wsl-interop.sh"
# shellcheck source=Tools~/unity/test-player-project.sh
. "$repo/Tools~/unity/test-player-project.sh"
backend=Mono; out_dir=""; filter=""; category=""; integration=0; unitask=0
usage() { echo "usage: $0 [--backend Mono|IL2CPP] [--out dir] [--filter regex] [--category name] [--integration] [--with-unitask[=local]]" >&2; exit 2; }
while [ $# -gt 0 ]; do
  case "$1" in
    --backend) [ $# -ge 2 ] || usage; backend="$2"; shift 2 ;;
    --out) [ $# -ge 2 ] || usage; out_dir="$2"; shift 2 ;;
    --filter) [ $# -ge 2 ] || usage; filter="$2"; shift 2 ;;
    --category) [ $# -ge 2 ] || usage; category="$2"; shift 2 ;;
    --integration) integration=1; shift ;;
    --with-unitask) unitask=git; shift ;;
    --with-unitask=local) unitask=local; shift ;;
    *) usage ;;
  esac
done
case "$backend" in Mono|IL2CPP) ;; *) usage ;; esac
if [ "$category" = ExternalNetwork ]; then integration=1; fi

unity="${UNITY_PATH:-}"
if [ -z "$unity" ] || [ ! -x "$unity" ]; then
  echo "UNITY_UNAVAILABLE: set UNITY_PATH to a Unity $(cat "$repo/Tools~/ci/unity-version") editor binary with Linux Build Support ($backend)"
  exit 3
fi
variation="$(printf '%s' "$backend" | tr '[:upper:]' '[:lower:]')"
if ! test_player_engine "LinuxStandaloneSupport/Variations/linux64_player_development_$variation"; then
  echo "UNITY_UNAVAILABLE: Linux Build Support ($backend) not installed for $unity"
  exit 3
fi

test_player_host build-linux-test-player
# A project of its own: run-tests.sh's test projects must never receive the player-only results callback and build
# modifier, and the iOS player project keeps its own settings.
proj="${UNITY_LINUX_TEST_PROJECT:-$cache/linux-testproj}"
pkg="${UNITY_LINUX_PACKAGE_COPY:-$cache/linux-package}"
# The editor builds here (a Windows editor cannot write into the WSL file system); the player is copied to --out.
stage="$cache/linux-build/player"
name=TurboHttpTests.x86_64
out_dir="${out_dir:-${XDG_CACHE_HOME:-$HOME/.cache}/turbohttp/linux-test-player}"
mkdir -p "$out_dir" || { echo "build-linux-test-player: cannot create $out_dir" >&2; exit 2; }
out_dir="$(cd "$out_dir" && pwd)"
rm -rf "${out_dir:?}/$name" "$out_dir/${name%.x86_64}_Data" "$out_dir/turbohttp-unitask" "$stage"

test_player_project build-linux-test-player "$proj" "$pkg" Standalone "$cache/linux-create.log"

# Incremental GC off before the editor starts; the build hook below sets the same through PlayerSettings.
python3 - "$proj/ProjectSettings/ProjectSettings.asset" <<'PY'
import re, sys
path = sys.argv[1]
text = open(path, encoding="utf-8").read()
new, found = re.subn(r"^  gcIncremental:.*$", "  gcIncremental: 0", text, flags=re.M)
if not found:
    new = text + ("" if text.endswith("\n") else "\n") + "  gcIncremental: 0\n"
if new != text:
    open(path, "w", encoding="utf-8").write(new)
PY

mkdir -p "$proj/Assets/Editor"
cat > "$proj/Assets/Editor/TurboHttpLinuxTestBuild.cs" <<'CS'
// Written by Tools~/unity/build-linux-test-player.sh. Linux test-player settings for the Unity Test Runner
// (#1524, #1968): the backend of TURBOHTTP_LINUX_BACKEND (Mono: no stripping; IL2CPP: High), incremental GC off, build to TURBOHTTP_LINUX_OUT without running the player, then
// exit the editor with 0 only if the build reached the last post-process step (the shell script also requires the
// "Build Finished, Result: Success" log line and the built player).
using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.TestTools;
using UnityEngine;
using UnityEngine.TestTools;

[assembly: TestPlayerBuildModifier(typeof(TurboHttpLinuxTestBuild))]
[assembly: PostBuildCleanup(typeof(TurboHttpLinuxTestBuild))]

public class TurboHttpLinuxTestBuild : ITestPlayerBuildModifier, IPostBuildCleanup, IPostprocessBuildWithReport
{
    static bool s_Built, s_PostProcessed;

    // Last, so a post-process step that throws first leaves s_PostProcessed false.
    public int callbackOrder => int.MaxValue;

    public void OnPostprocessBuild(BuildReport report)
    {
        if (!s_Built || report.summary.platform != BuildTarget.StandaloneLinux64) return;
        s_PostProcessed = true;
    }

    public BuildPlayerOptions ModifyOptions(BuildPlayerOptions options)
    {
        bool il2cpp = Environment.GetEnvironmentVariable("TURBOHTTP_LINUX_BACKEND") == "IL2CPP";
        var stripping = il2cpp ? ManagedStrippingLevel.High : ManagedStrippingLevel.Disabled;
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone,
            il2cpp ? ScriptingImplementation.IL2CPP : ScriptingImplementation.Mono2x);
        PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Standalone, stripping);
        PlayerSettings.gcIncremental = false;
        options.options &= ~(BuildOptions.AutoRunPlayer | BuildOptions.ConnectToHost);
        options.locationPathName = Environment.GetEnvironmentVariable("TURBOHTTP_LINUX_OUT");
        s_Built = true;
        s_PostProcessed = false;
        Debug.Log("TURBOHTTP_LINUX_BUILD target=" + options.target + " backend="
            + PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone) + " stripping=" + stripping
            + " incrementalGc=" + PlayerSettings.gcIncremental + " unity=" + Application.unityVersion + " out=" + options.locationPathName);
        return options;
    }

    public void Cleanup()
    {
        // Nothing runs the player here, so the Test Runner would wait for results forever. The Test Runner
        // calls this whether or not BuildPlayer succeeded, so the exit code carries the outcome.
        if (s_Built && Array.IndexOf(Environment.GetCommandLineArgs(), "-runTests") >= 0)
            EditorApplication.Exit(s_PostProcessed ? 0 : 1);
    }
}
CS

mkdir -p "$stage"
log="$cache/unity-build-linux-player-$(date +%Y%m%d-%H%M%S).log"
export TURBOHTTP_LINUX_OUT
TURBOHTTP_LINUX_OUT="$(topath "$stage/$name")"
# A Windows Unity.exe started from WSL sees only the variables listed in WSLENV.
export TURBOHTTP_LINUX_BACKEND="$backend"
export WSLENV="${WSLENV:+$WSLENV:}TURBOHTTP_LINUX_OUT:TURBOHTTP_LINUX_BACKEND"
args=(-batchmode -projectPath "$(topath "$proj")" -runTests -testPlatform StandaloneLinux64
      -buildTarget Linux64 -logFile "$(topath "$log")")
[ -n "$filter" ] && args+=(-testFilter "$filter")
[ -n "$category" ] && args+=(-testCategory "$category")

echo "build-linux-test-player: building $backend -> $stage (log $log)"
# A Unity.exe that did not start from WSL (no log written) is retried, then exit 5 (wsl-interop.sh, #355).
wsl_unity_launch build-linux-test-player "$log" "$unity" "${args[@]}"
code="$unity_code"
grep -E "TURBOHTTP_LINUX_BUILD|error CS[0-9]+|Build Finished, Result|BuildFailedException" "$log" | head -20 || true
# Before the build check: a resolution failure also fails the build, and this names it.
unitask_check_lock build-linux-test-player "$proj" "$log" || exit 2
# All three, as build-ios-test-player.sh: a build that fails after writing part of the player is not a player.
if [ "$code" != 0 ] || ! grep -qF "Build Finished, Result: Success" "$log" || [ ! -f "$stage/$name" ] \
    || [ ! -d "$stage/${name%.x86_64}_Data" ]; then
  echo "build-linux-test-player: player build failed (Unity exit $code; needs exit 0, 'Build Finished, Result: Success'" \
    "in the log and $name with its data folder in $stage); see $log" >&2
  exit 2
fi

# Unity writes gc-max-time-slice into a player's boot.config only when incremental GC is on: such a player is the one
# that crashes (#1524), so it is not handed over.
if grep -qs '^gc-max-time-slice=' "$stage/${name%.x86_64}_Data/boot.config"; then
  echo "build-linux-test-player: the built player has incremental GC on (gc-max-time-slice in" \
    "${name%.x86_64}_Data/boot.config); see $log" >&2
  exit 2
fi

unitask_mark_player "$stage"
# A partial copy must not be run: without the binary run-linux-player-tests.sh refuses the folder.
if ! cp -R "$stage/." "$out_dir/" || ! chmod +x "$out_dir/$name"; then
  rm -f "${out_dir:?}/$name"
  echo "build-linux-test-player: cannot copy the player from $stage to $out_dir" >&2
  exit 2
fi
rm -rf "$stage"
echo "build-linux-test-player: build succeeded; log $log"
echo "build-linux-test-player: run it with: Tools~/unity/run-linux-player-tests.sh '$out_dir'"
