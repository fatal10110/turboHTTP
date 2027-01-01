"""Tests for Tools~/unity/win_player_guard.sh through run-tests.sh --platform StandaloneWindows64 (#1309).

The Windows side is faked. The stub Unity.exe plays the editor and its test player: it logs the player path the build
hook would log, writes the markers to the file the run baked into the test project, and may leave a "process" in a
table that the stub powershell.exe lists and the stub taskkill.exe edits.
"""
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import unittest

UNITY_DIR = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(UNITY_DIR.parent / "agent-tools"))

from test_run_tests_standalone import quality_settings, results_xml  # noqa: E402
from test_wsl_interop import CMD, PRELUDE, RSYNC  # noqa: E402

NOW = 133800000000000000  # the Windows clock (FileTime) when the run starts
PID = 4321

WSLPATH = r"""#!/usr/bin/env bash
case "$1:$2" in -u:[Cc]:*) echo "$FAKE_LOCALAPPDATA" ;; *) echo "$2" ;; esac
"""

UNITY = PRELUDE + r"""log=""; xml=""; player=""; proj=""
while [ $# -gt 0 ]; do
  case "$1" in
    -logFile) log="$2"; shift ;;
    -testResults) xml="$2"; shift ;;
    -projectPath) proj="$2"; shift ;;
    -turbohttpPlayer) player="$2"; shift ;;
  esac
  shift
done
echo "fake editor log" > "$log"
# The build hook logs the path before the build, which can leave partial output behind when it fails.
printf 'TURBOHTTP_STANDALONE_PLAYER path=%s\r\n' "$player" >> "$log"
mkdir -p "${player%/*}/il2cppOutput"
echo partial > "${player%/*}/il2cppOutput/a.cpp"
if [ "${FAKE_BUILD_FAILS:-0}" = 0 ]; then
  echo exe > "$player"
  markers="$(sed -n 's/.*Path = @"\(.*\)";.*/\1/p' "$proj/Assets/TurboHttpPlayerMarkers/TurboHttpPlayerMarkerFile.cs")"
  echo "fake Player.log" > "$FAKE_PLAYER_LOG"
  { echo "TURBOHTTP_DEVICE_RUN player log=$FAKE_PLAYER_LOG"; cat "$FAKE_MARKERS"; } | sed 's/$/\r/' > "$markers"
  if [ "${FAKE_PLAYER_STAYS:-0}" = 1 ]; then
    # Windows spells the path its own way.
    printf '%s|%s|%s\n' 4321 "$((FAKE_NOW + 10))" "$(printf '%s' "$player" | tr 'a-z/' 'A-Z\\')" >> "$FAKE_WSL.procs"
    # A player of an earlier run at the same path, and another run's player started after this one.
    printf '%s|%s|%s\n' 11 "$((FAKE_NOW - 10))" "$player" >> "$FAKE_WSL.procs"
    printf '%s|%s|%s\n' 22 "$((FAKE_NOW + 20))" 'C:\other\Temp\PlayerWithTests\PlayerWithTests.exe' >> "$FAKE_WSL.procs"
  fi
fi
[ "${FAKE_NO_RESULTS:-0}" = 1 ] || cat "$FAKE_RESULTS" > "$xml"
if [ "${FAKE_INTERRUPT:-0}" = 1 ]; then kill -TERM "$PPID"; fi
exit "${FAKE_UNITY_EXIT:-0}"
"""

# The clock and the process listing; "<state>.exit-after" holds how many more listings still show this run's player.
POWERSHELL = PRELUDE + r"""echo "$*" >> "$FAKE_WSL.powershell.calls"
[ "$(plan_next powershell)" = ok ] || outage
case "$*" in
  *UtcNow*) printf '%s\r\n' "$FAKE_NOW" ;;
  *Win32_Process*)
    if [ -f "$FAKE_WSL.exit-after" ]; then
      n="$(cat "$FAKE_WSL.exit-after")"
      if [ "$n" -gt 0 ]; then echo $((n - 1)) > "$FAKE_WSL.exit-after"; else sed -i '/^4321|/d' "$FAKE_WSL.procs"; fi
    fi
    if [ -f "$FAKE_WSL.procs" ]; then sed 's/$/\r/' "$FAKE_WSL.procs"; fi ;;
esac
printf 'end-of-list\r\n'
"""

TASKKILL = r"""#!/usr/bin/env bash
echo "$*" >> "$FAKE_WSL.kills"
[ "${FAKE_IMMORTAL:-0}" = 0 ] || exit 1
sed -i "/^$2|/d" "$FAKE_WSL.procs"
"""

PROCDUMP = r"""#!/usr/bin/env bash
echo "$*" >> "$FAKE_WSL.dumps"
echo dump > "${@: -1}"
exit 254
"""

HANGING = ("TURBOHTTP_DEVICE_RUN started tests=2\n"
           "TURBOHTTP_DEVICE_SUITE started Ns.SocketTests\n"
           "TURBOHTTP_DEVICE_TEST Ns.SocketTests.Echo\n")


class WinPlayerGuardTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = pathlib.Path(tmp.name)
        self.root = root
        bin_dir = root / "bin"
        for name, body in (("cmd.exe", CMD), ("wslpath", WSLPATH), ("rsync", RSYNC), ("powershell.exe", POWERSHELL),
                           ("taskkill.exe", TASKKILL)):
            self.write_exe(bin_dir / name, body)
        self.procdump = root / "sysinternals" / "procdump.exe"
        self.write_exe(self.procdump, PROCDUMP)
        unity = root / "Editor" / "Unity.exe"
        self.write_exe(unity, UNITY)
        self.state = root / "state"
        self.cache = root / "localappdata" / "turbohttp"
        self.cache.mkdir(parents=True)
        proj = root / "player-proj"
        (proj / "ProjectSettings").mkdir(parents=True)
        (proj / "Packages").mkdir()
        (proj / "ProjectSettings" / "ProjectSettings.asset").write_text("PlayerSettings:\n  scriptingDefineSymbols: {}\n")
        (proj / "ProjectSettings" / "QualitySettings.asset").write_text(quality_settings(0))
        (proj / "Packages" / "manifest.json").write_text("{}")
        self.proj = proj
        results = root / "fake-results.xml"
        results.write_text(results_xml())
        self.markers = root / "fake-markers.log"
        self.markers.write_text(HANGING)
        self.env = dict(os.environ, PATH=f"{bin_dir}{os.pathsep}{os.environ['PATH']}", FAKE_WSL=str(self.state),
                        FAKE_LOCALAPPDATA=str(self.cache.parent), FAKE_RESULTS=str(results), FAKE_NOW=str(NOW),
                        FAKE_MARKERS=str(self.markers), FAKE_PLAYER_LOG=str(root / "Player.log"), wsl_poll_s="0",
                        win_player_poll_s="0", TURBOHTTP_PROCDUMP=str(self.procdump), UNITY_PATH=str(unity),
                        UNITY_STANDALONE_TEST_PROJECT=str(proj), UNITY_PACKAGE_COPY=str(root / "pkg"))

    @staticmethod
    def write_exe(path, body):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(body)
        path.chmod(0o755)

    def run_tests(self, **env):
        result = subprocess.run(["bash", str(UNITY_DIR / "run-tests.sh"), "--platform", "StandaloneWindows64",
                                 "--backend", "IL2CPP", "--filter", "Fake"], env=dict(self.env, **env),
                                capture_output=True, text=True, timeout=120)
        return result.returncode, result.stdout + result.stderr

    def hang(self, **env):
        return self.run_tests(FAKE_PLAYER_STAYS="1", FAKE_NO_RESULTS="1", FAKE_UNITY_EXIT="2", **env)

    def lines(self, suffix):
        path = pathlib.Path(f"{self.state}.{suffix}")
        return path.read_text().splitlines() if path.exists() else []

    def pids_alive(self):
        return sorted(int(line.split("|")[0]) for line in self.lines("procs"))

    def builds(self):
        return sorted((self.cache / "players").iterdir())

    def test_hang_names_the_test_keeps_the_log_and_a_dump_and_ends_only_this_runs_player(self):
        code, out = self.hang()
        self.assertEqual(code, 2, out)
        self.assertIn("run-tests: player: stopped while running test Ns.SocketTests.Echo", out)
        [log] = self.cache.glob("player-StandaloneWindows64-IL2CPP-????????-??????.log")
        self.assertEqual(log.read_text(), "fake Player.log\n")
        self.assertIn(f"run-tests: player: Player.log kept at {log}", out)
        [dump] = self.cache.glob("player-*.dmp")
        self.assertTrue(dump.name.endswith(f"-{PID}.dmp"), dump.name)
        self.assertIn(f"run-tests: player: dump {dump}", out)
        self.assertIn(f"-accepteula -ma {PID} {dump}", self.lines("dumps")[0])
        self.assertEqual(self.lines("kills"), [f"/PID {PID} /F"])
        self.assertEqual(self.pids_alive(), [11, 22], "the earlier run's and the other path's players stay")
        self.assertTrue(any("-Filter 'Name=''PlayerWithTests.exe'''" in c for c in self.lines("powershell.calls")))
        [build] = self.builds()
        self.assertIn(f"run-tests: player: ended PID {PID} ({build}/PlayerWithTests.exe)", out)
        self.assertTrue((build / "PlayerWithTests.exe").exists(), "the build is kept for the dump")
        self.assertIn("run-tests: no results (Unity exit 2)", out)

    def test_each_phase_is_named(self):
        cases = {
            "": "stopped during player startup, before the test run started",
            "TURBOHTTP_DEVICE_RUN started tests=2\n": "stopped after the run started, before the first test",
            "TURBOHTTP_DEVICE_SUITE started Ns.A\n": "stopped in the one-time setup or teardown of fixture Ns.A",
            HANGING + "TURBOHTTP_DEVICE_DONE Ns.SocketTests.Echo\n":
                "stopped between tests, after Ns.SocketTests.Echo (fixture Ns.SocketTests: next test or one-time teardown)",
            HANGING + "TURBOHTTP_DEVICE_DONE Ns.SocketTests.Echo\nTURBOHTTP_DEVICE_SUITE finished Ns.SocketTests\n":
                "stopped between fixtures or at the end of the run, after fixture Ns.SocketTests",
            "TURBOHTTP_DEVICE_RUN finished passed=2 failed=0 skipped=0\n":
                "stopped in the end-of-run path: the run finished, the player had not begun to quit",
            "TURBOHTTP_DEVICE_RUN finished passed=2 failed=0 skipped=0\nTURBOHTTP_DEVICE_RUN quitting\n":
                "stopped in the quit path, after the run finished",
        }
        for markers, expected in cases.items():
            with self.subTest(expected=expected):
                self.markers.write_text(markers)
                pathlib.Path(f"{self.state}.procs").unlink(missing_ok=True)
                _, out = self.hang()
                self.assertIn(f"run-tests: player: {expected}\n", out)

    def test_watchdog_line_is_repeated(self):
        self.markers.write_text(HANGING + "TURBOHTTP_DEVICE_HANG Ns.SocketTests.Echo running=180s\n")
        _, out = self.hang()
        self.assertIn("watchdog TURBOHTTP_DEVICE_HANG Ns.SocketTests.Echo running=180s", out)

    def test_player_that_quits_after_its_results_is_left_to_exit(self):
        pathlib.Path(f"{self.state}.exit-after").write_text("3")
        code, out = self.run_tests(FAKE_PLAYER_STAYS="1")
        self.assertEqual(code, 0, out)
        self.assertIn("run-tests: player: no player process of this run is left running", out)
        self.assertNotIn("stopped", out)
        self.assertEqual((self.lines("kills"), self.lines("dumps")), ([], []))
        self.assertEqual(self.builds(), [], "a clean run removes its build")

    def test_player_that_hangs_in_quit_is_ended_and_the_results_stand(self):
        self.markers.write_text("TURBOHTTP_DEVICE_RUN finished passed=1 failed=0 skipped=0\n"
                                "TURBOHTTP_DEVICE_RUN quitting\n")
        code, out = self.run_tests(FAKE_PLAYER_STAYS="1")
        self.assertEqual(code, 0, out)
        self.assertIn("stopped in the quit path, after the run finished", out)
        self.assertEqual(self.lines("kills"), [f"/PID {PID} /F"])
        self.assertIn("run-tests: total=1 passed=1", out)

    def test_without_a_dump_tool_it_says_so_and_still_ends_the_player(self):
        code, out = self.hang(TURBOHTTP_PROCDUMP=str(self.root / "no-procdump.exe"))
        self.assertEqual(code, 2, out)
        self.assertIn("run-tests: player: no dump: procdump not found", out)
        self.assertEqual(self.pids_alive(), [11, 22])

    def test_a_player_that_cannot_be_ended_is_reported(self):
        _, out = self.hang(FAKE_IMMORTAL="1")
        self.assertIn(f"run-tests: player: STILL RUNNING: PID {PID} ", out)
        self.assertNotIn("ended PID", out)

    def test_without_the_start_time_nothing_is_ended(self):
        pathlib.Path(f"{self.state}.powershell.plan").write_text("fail " * 8 + "ok*\n")
        code, out = self.hang()
        self.assertEqual(code, 2, out)
        self.assertIn("its start time cannot be checked and it is not ended", out)
        self.assertEqual(self.lines("kills"), [])

    def test_unreachable_windows_keeps_the_exit_code_and_still_names_the_test(self):
        pathlib.Path(f"{self.state}.powershell.plan").write_text("fail*\n")
        code, out = self.hang()
        self.assertEqual(code, 2, out)
        self.assertIn("stopped while running test Ns.SocketTests.Echo", out)
        self.assertIn("run-tests: player: cannot list Windows processes", out)
        [build] = self.builds()
        self.assertIn(f"run-tests: player: build and symbols kept in {build} ", out)
        self.assertEqual(self.lines("kills"), [])

    def test_a_player_that_did_not_build_is_not_reported_as_a_hang(self):
        code, out = self.run_tests(FAKE_BUILD_FAILS="1", FAKE_NO_RESULTS="1", FAKE_UNITY_EXIT="3")
        self.assertEqual(code, 2, out)
        self.assertNotIn("stopped", out)
        self.assertNotIn("Player.log", out)
        self.assertNotIn("kept", out)
        self.assertEqual(self.lines("kills"), [])
        self.assertEqual(self.builds(), [], "partial build output is removed")

    def test_a_player_that_died_still_gets_its_test_named_and_its_log_kept(self):
        code, out = self.run_tests(FAKE_NO_RESULTS="1", FAKE_UNITY_EXIT="2")
        self.assertEqual(code, 2, out)
        self.assertIn("stopped while running test Ns.SocketTests.Echo", out)
        self.assertIn("Player.log kept at", out)
        self.assertIn("run-tests: player: no player process of this run is left running", out)
        [build] = self.builds()
        self.assertIn(f"run-tests: player: build and symbols kept in {build} ", out)

    def test_an_interrupted_run_ends_its_player(self):
        code, out = self.hang(FAKE_INTERRUPT="1")
        self.assertNotEqual(code, 0, out)
        self.assertEqual(self.lines("kills"), [f"/PID {PID} /F"], out)

    def test_player_callback_writes_the_device_markers_and_never_quits_the_player(self):
        self.run_tests()
        assets = self.proj / "Assets" / "TurboHttpPlayerMarkers"
        callback = (assets / "TurboHttpPlayerMarkers.cs").read_text()
        self.assertIn("[assembly: TestRunCallback(typeof(TurboHttpPlayerMarkers))]", callback)
        self.assertNotIn("Application.Quit(", callback, "the Test Runner still has results to send")
        device = (UNITY_DIR / "test-player-project.sh").read_text()
        for marker in ("TURBOHTTP_DEVICE_TEST ", "TURBOHTTP_DEVICE_HANG "):
            self.assertIn(marker, callback)
            self.assertIn(marker, device)
        hang = re.search(r"const int HangSeconds = (\d+);", device).group(1)
        self.assertIn(f"const int HangSeconds = {hang};", callback)
        hook = (self.proj / "Assets" / "Editor" / "TurboHttpStandaloneTestBuild.cs").read_text()
        self.assertIn('"-turbohttpPlayer"', hook)
        self.assertIn("options.locationPathName = args[p + 1]", hook)


if __name__ == "__main__":
    unittest.main()
