# shellcheck shell=bash
# The Win64 test player guard of run-tests.sh --platform StandaloneWindows64 (#1309). Sourced after
# wsl-interop.sh, not run.
#
# The editor starts the test player itself and gives up 600 s after the player goes quiet, leaving it running.
# So the run builds the player at a path of its own (<cache>/players/<run id>/PlayerWithTests.exe, through the
# build hook's -turbohttpPlayer) and adds a test callback to the player that writes the running-test markers of
# test-player-project.sh (TURBOHTTP_DEVICE_TEST, TURBOHTTP_DEVICE_HANG, TURBOHTTP_DEVICE_RUN) to Player.log and
# to <cache>/player-<run id>.markers.log. That device callback itself cannot run here: it quits the player when
# the run finishes, before the Test Runner's player has sent its queued results to the editor.
#
# After the editor exits, a player process of this run that is still alive (matched by executable path AND a
# start time after the run began, never by name alone) means a hang. The guard then says where the run stopped,
# copies Player.log, writes a full dump with procdump if there is one (TURBOHTTP_PROCDUMP=<WSL path of
# procdump.exe>, else procdump64.exe / procdump.exe on PATH) and ends that process. With no results and no
# process left, it still says where the run stopped and keeps Player.log. It never changes the run's exit code.
# Windows is reached only through wsl_run (wsl-interop.sh).

# Seconds between the process lookups that give a player that has its results time to quit (the tool tests set 0).
win_player_poll_s="${win_player_poll_s:-2}"
win_player_grace_polls=15
# 1 from win_player_prepare until win_player_guard ran (the EXIT trap of run-tests.sh reads it).
win_player_armed=0

# Runs the PowerShell command $2 and prints its output. A call counts only when its end marker arrived (an interop
# failure prints nothing); it is tried $1 times with the back-off of wsl-interop.sh.
win_player_ps() {
  local tries="$1" command="$2" try out
  for ((try = 1; try <= tries; try++)); do
    out="$(wsl_run 60 powershell.exe -NoProfile -NonInteractive -Command "$command; 'end-of-list'" || true)"
    case "$out" in *end-of-list*) printf '%s' "${out%end-of-list*}"; return 0 ;; esac
    if [ "$try" -lt "$tries" ]; then wsl_backoff "$try"; fi
  done
  return 1
}

# A Windows path in the form two of them are compared in.
# shellcheck disable=SC1003 # the backslash is a character of the set, not an escape of the quote
win_player_norm() { printf '%s' "$1" | tr 'A-Z\\' 'a-z/'; }

# Prints the pids of the processes whose executable is $1 and that started at or after $win_player_since (every
# process of that executable when the start time is unknown; win_player_guard then ends none). $2: lookup tries.
# Returns 1 when Windows cannot be asked.
win_player_pids() {
  local want name list pid started path
  want="$(win_player_norm "$1")"
  name="${1##*[\\/]}"
  list="$(win_player_ps "$2" "\$ErrorActionPreference='Stop'; Get-CimInstance -ClassName Win32_Process -Filter 'Name=''$name''' | ForEach-Object { if (\$_.CreationDate -and \$_.ExecutablePath) { '{0}|{1}|{2}' -f \$_.ProcessId, \$_.CreationDate.ToUniversalTime().ToFileTimeUtc(), \$_.ExecutablePath } }")" || return 1
  while IFS='|' read -r pid started path; do
    case "$pid" in ''|*[!0-9]*) continue ;; esac
    case "$started" in ''|*[!0-9]*) continue ;; esac
    [ "$(win_player_norm "$path")" = "$want" ] || continue
    if [ -z "$win_player_since" ] || [ "$started" -ge "$win_player_since" ]; then printf '%s\n' "$pid"; fi
  done <<< "$list"
}

# Prepares one run: $1 standalone test project, $2 cache, $3 run id. Sets win_player_exe (WSL path the player is
# built at), writes the marker callback into the project and reads the Windows clock (the player's earliest start).
win_player_prepare() {
  local cache="$2" id="$3" assets="$1/Assets/TurboHttpPlayerMarkers" markers
  win_player_dir="$cache/players/$id"
  win_player_exe="$win_player_dir/PlayerWithTests.exe"
  win_player_markers="$cache/player-$id.markers.log"
  win_player_log="$cache/player-$id.log"
  win_player_dump="$cache/player-$id"
  mkdir -p "$win_player_dir" "$assets"
  rm -f "$win_player_markers"
  markers="$(wslpath -m "$win_player_markers")"
  cat > "$assets/TurboHttp.PlayerMarkers.asmdef" <<'JSON'
{
    "name": "TurboHttp.PlayerMarkers",
    "references": ["UnityEngine.TestRunner"],
    "overrideReferences": true,
    "precompiledReferences": ["nunit.framework.dll"],
    "defineConstraints": ["UNITY_INCLUDE_TESTS"],
    "autoReferenced": false
}
JSON
  printf '// This run'\''s marker file (Tools~/unity/win_player_guard.sh).\npublic static class TurboHttpPlayerMarkerFile\n{\n    public const string Path = @"%s";\n}\n' \
    "${markers//\"/\"\"}" > "$assets/TurboHttpPlayerMarkerFile.cs"
  cat > "$assets/TurboHttpPlayerMarkers.cs" <<'CS'
// Written by Tools~/unity/win_player_guard.sh (#1309). The running-test markers of test-player-project.sh for the
// Test Runner's player: test starts (TURBOHTTP_DEVICE_TEST) and a watchdog line for a test running longer than
// HangSeconds (TURBOHTTP_DEVICE_HANG), plus run, fixture, test end and quit markers so a hang between tests names its
// phase. Every line goes to the marker file; it never quits the player (the Test Runner still has results to send).
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NUnit.Framework.Interfaces;
using UnityEngine;
using UnityEngine.TestRunner;
using Debug = UnityEngine.Debug;

[assembly: TestRunCallback(typeof(TurboHttpPlayerMarkers))]

public class TurboHttpPlayerMarkers : ITestRunCallback
{
    const int HangSeconds = 180;

    // s_Gate owns the marker file and the fields below: the main thread runs the callbacks, the watchdog timer reads them.
    static readonly object s_Gate = new object();
    static readonly Stopwatch s_Clock = Stopwatch.StartNew();
    static string s_Current;
    static TimeSpan s_CurrentStart;
    static bool s_HangReported;
    static Timer s_Watchdog;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void Load()
    {
        Application.quitting += () => Log("TURBOHTTP_DEVICE_RUN quitting");
        Log("TURBOHTTP_DEVICE_RUN player log=" + Application.consoleLogPath);
    }

    static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ');

    static void Append(string message)
    {
        try
        {
            lock (s_Gate) File.AppendAllText(TurboHttpPlayerMarkerFile.Path, OneLine(message) + "\n");
        }
        catch (Exception)
        {
            // A callback that throws breaks the test run; Player.log still has the Log lines.
        }
    }

    static void Log(string message)
    {
        Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", OneLine(message));
        Append(message);
    }

    static bool IsFixture(ITest test) => test.IsSuite && test.TypeInfo != null && test.Method == null;

    public void RunStarted(ITest testsToRun)
    {
        Log("TURBOHTTP_DEVICE_RUN started tests=" + testsToRun.TestCaseCount);
        s_Watchdog = new Timer(_ => CheckHang(), null, 15000, 15000);
    }

    public void TestStarted(ITest test)
    {
        if (test.IsSuite)
        {
            if (IsFixture(test)) Append("TURBOHTTP_DEVICE_SUITE started " + test.FullName);
            return;
        }
        lock (s_Gate)
        {
            s_Current = test.FullName;
            s_CurrentStart = s_Clock.Elapsed;
            s_HangReported = false;
        }
        Log("TURBOHTTP_DEVICE_TEST " + test.FullName);
    }

    // Only the marker file: a test end or fixture line needs no place in Player.log.
    public void TestFinished(ITestResult result)
    {
        if (result.Test.IsSuite)
        {
            if (IsFixture(result.Test)) Append("TURBOHTTP_DEVICE_SUITE finished " + result.Test.FullName);
            return;
        }
        lock (s_Gate) s_Current = null;
        Append("TURBOHTTP_DEVICE_DONE " + result.Test.FullName);
    }

    public void RunFinished(ITestResult result)
    {
        lock (s_Gate) s_Current = null;
        s_Watchdog?.Dispose();
        Log("TURBOHTTP_DEVICE_RUN finished passed=" + result.PassCount + " failed=" + result.FailCount
            + " skipped=" + result.SkipCount);
    }

    static void CheckHang()
    {
        string name;
        TimeSpan running;
        lock (s_Gate)
        {
            if (s_Current == null || s_HangReported) return;
            running = s_Clock.Elapsed - s_CurrentStart;
            if (running.TotalSeconds < HangSeconds) return;
            s_HangReported = true;
            name = s_Current;
        }
        Log("TURBOHTTP_DEVICE_HANG " + name + " running=" + (int)running.TotalSeconds + "s");
    }
}
CS
  win_player_since="$(win_player_ps "${wsl_tries:-8}" '[DateTime]::UtcNow.ToFileTimeUtc()' | tr -dc '0-9' || true)"
  win_player_armed=1
}

# Prints where the run stopped, from the marker file.
win_player_phase() {
  if [ ! -f "$win_player_markers" ]; then
    echo "run-tests: player: stopped at an unknown point: it wrote no marker file (it stopped before the test assemblies loaded, or could not write $win_player_markers)"
    return 0
  fi
  awk '
    { sub(/\r$/, "") }
    sub(/^TURBOHTTP_DEVICE_TEST /, "") { test = $0; state = "test"; next }
    sub(/^TURBOHTTP_DEVICE_DONE /, "") { test = $0; state = "done"; next }
    sub(/^TURBOHTTP_DEVICE_SUITE started /, "") { open[++depth] = $0; state = "suite"; next }
    sub(/^TURBOHTTP_DEVICE_SUITE finished /, "") { fixture = $0; if (depth > 0) depth--; state = "suite-done"; next }
    sub(/^TURBOHTTP_DEVICE_HANG /, "") { hang = $0; next }
    /^TURBOHTTP_DEVICE_RUN started / { state = "started"; next }
    /^TURBOHTTP_DEVICE_RUN finished / { state = "finished"; finished = 1; next }
    /^TURBOHTTP_DEVICE_RUN quitting/ { state = "quit"; next }
    END {
      if (state == "test") where = "while running test " test
      else if (state == "done") where = "between tests, after " test (depth > 0 ? " (fixture " open[depth] ": next test or one-time teardown)" : "")
      else if (state == "suite") where = "in the one-time setup or teardown of fixture " open[depth]
      else if (state == "suite-done") where = "between fixtures or at the end of the run, after fixture " fixture
      else if (state == "started") where = "after the run started, before the first test"
      else if (state == "finished") where = "in the end-of-run path: the run finished, the player had not begun to quit"
      else if (state == "quit") where = "in the quit path" (finished ? ", after the run finished" : ", before the run finished")
      else where = "during player startup, before the test run started"
      print "run-tests: player: stopped " where
      if (hang != "") print "run-tests: player: watchdog TURBOHTTP_DEVICE_HANG " hang
    }
  ' "$win_player_markers"
  echo "run-tests: player: markers $win_player_markers"
}

# Copies the Player.log the player named in its first marker to this run's own file.
win_player_keep_log() {
  local source="" local_source=""
  source="$(sed -n 's/^TURBOHTTP_DEVICE_RUN player log=//p' "$win_player_markers" 2>/dev/null | tr -d '\r' | head -1 || true)"
  if [ -n "$source" ]; then local_source="$(wslpath -u "$source" 2>/dev/null || true)"; fi
  if [ -n "$local_source" ] && cp "$local_source" "$win_player_log" 2>/dev/null; then
    echo "run-tests: player: Player.log kept at $win_player_log"
  else
    echo "run-tests: player: Player.log not copied (${source:-the player did not name it}); look under %USERPROFILE%\\AppData\\LocalLow\\<company>\\<product>\\ before the next player run overwrites it"
  fi
}

# Writes a full memory dump of each pid, when there is a procdump.
win_player_write_dumps() {
  local procdump="${TURBOHTTP_PROCDUMP:-}" pid dump output
  if [ -z "$procdump" ]; then
    procdump="$(command -v procdump64.exe || command -v procdump.exe || true)"
  fi
  if [ -z "$procdump" ] || [ ! -x "$procdump" ]; then
    echo "run-tests: player: no dump: procdump not found (put Sysinternals procdump on PATH or set TURBOHTTP_PROCDUMP)"
    return 0
  fi
  for pid in "$@"; do
    dump="$win_player_dump-$pid.dmp"
    # procdump's exit code does not say whether it wrote the dump: the file does.
    output="$(wsl_run 600 "$procdump" -accepteula -ma "$pid" "$(wslpath -m "$dump")" || true)"
    if [ -s "$dump" ]; then
      echo "run-tests: player: dump $dump (process memory: do not publish it)"
    else
      echo "run-tests: player: no dump: procdump wrote none for PID $pid: $(printf '%s' "$output" | tail -3 | tr '\n' ' ')"
    fi
  done
}

# Ends the processes of this run's player ($1: its Windows path) and checks that they are gone.
win_player_end() {
  local path="$1" pids pid i
  # Looked up again: a dump takes long enough for a player to exit and its pid to be reused.
  if ! pids="$(win_player_pids "$path" "${wsl_tries:-8}")"; then
    echo "run-tests: player: cannot list Windows processes; end the leftover $path by hand"
    return 0
  fi
  for pid in $pids; do
    wsl_run 60 taskkill.exe /PID "$pid" /F >/dev/null || true
  done
  local left="?"
  for ((i = 0; i < 5; i++)); do
    left="$(win_player_pids "$path" 1)" || left="?"
    if [ -z "$left" ]; then
      for pid in $pids; do echo "run-tests: player: ended PID $pid ($path)"; done
      if [ -z "$pids" ]; then echo "run-tests: player: it exited by itself; none left to end"; fi
      return 0
    fi
    sleep "$win_player_poll_s"
  done
  if [ "$left" = "?" ]; then
    echo "run-tests: player: cannot confirm that PID $(echo "$pids" | tr '\n' ' ')ended ($path); check by hand"
  else
    echo "run-tests: player: STILL RUNNING: PID $(echo "$left" | tr '\n' ' ')($path); end it by hand"
  fi
}

# Says where a build that stays on disk is.
win_player_kept() {
  echo "run-tests: player: build and symbols kept in $win_player_dir (delete it after the analysis)"
}

# Runs after the editor exited: $1 editor log, $2 1 when the run has results.
win_player_guard() {
  local log="$1" have="$2" path pids i built
  # shellcheck disable=SC2034 # read by run-tests.sh
  win_player_armed=0
  # The path the build hook logged; the one asked for when it logged none.
  path="$(sed -n 's/^.*TURBOHTTP_STANDALONE_PLAYER path=//p' "$log" 2>/dev/null | tr -d '\r' | tail -1 || true)"
  # No build hook, no player, no markers: the run stopped before a player was built (or Unity never started).
  if [ -z "$path" ] && [ ! -f "$win_player_exe" ] && [ ! -f "$win_player_markers" ]; then
    rmdir "$win_player_dir" 2>/dev/null || true
    return 0
  fi
  [ -n "$path" ] || path="$(wslpath -m "$win_player_exe")"
  # A run that stopped without results, with a built player, is reported even when its process is gone or unseen.
  built=0
  if [ "$have" != 1 ] && { [ -f "$win_player_exe" ] || [ -f "$win_player_markers" ]; }; then built=1; fi
  if [ "$have" = 1 ]; then
    # The editor told a finished player to quit: give it a moment before calling it hung.
    for ((i = 0; i < win_player_grace_polls; i++)); do
      if ! pids="$(win_player_pids "$path" 1)"; then
        [ -n "$win_player_since" ] || break
        pids="?"
      fi
      [ -n "$pids" ] || break
      sleep "$win_player_poll_s"
    done
  fi
  if ! pids="$(win_player_pids "$path" "${wsl_tries:-8}")"; then
    if [ "$built" = 1 ]; then win_player_phase; win_player_keep_log; fi
    echo "run-tests: player: cannot list Windows processes; check for a leftover $path by hand"
    win_player_kept
    return 0
  fi
  if [ -z "$pids" ]; then
    # Nothing to analyze in a run with results, or in the partial output of a build that failed.
    if [ "$built" = 1 ]; then
      win_player_phase
      win_player_keep_log
    else
      rm -rf "$win_player_dir" 2>/dev/null || true
    fi
    echo "run-tests: player: no player process of this run is left running"
    [ "$built" = 0 ] || win_player_kept
    return 0
  fi
  echo "run-tests: player: still running after the editor exited: PID $(echo "$pids" | tr '\n' ' ')($path)"
  win_player_phase
  win_player_keep_log
  # shellcheck disable=SC2086 # one argument per pid
  win_player_write_dumps $pids
  if [ -z "$win_player_since" ]; then
    echo "run-tests: player: STILL RUNNING: the Windows clock could not be read before the run, so its start time cannot be checked and it is not ended; end $path by hand"
  else
    win_player_end "$path"
  fi
  win_player_kept
}
