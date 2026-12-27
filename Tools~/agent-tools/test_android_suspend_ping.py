"""Tests for the Ping precondition of the suspend row (#2002): run-device-tests.sh --suspend-cycles stops the player on
a TURBOHTTP_SUSPEND_PING_IN_FLIGHT line, and neither it nor run-ios-player.sh passes a run that ended inconclusive.

The stub adb is the one of test_android_suspend.py. Its READY line asks for stop-on=ping, and the script the driver
sends to the device runs in bash with this logcat and run-as: every third look at the log finds a new announcement.
FAKE_NO_PING=1 announces none after the first, FAKE_PING_DROPS loses that many of the calls that carry the script,
FAKE_NO_STOP_ON=1 is a test that does not ask, FAKE_PING_AFTER=<file> announces only once the file exists,
FAKE_INCONCLUSIVE=1 ends the test inconclusive.
"""
import os
import pathlib
import signal
import subprocess
import unittest

import test_android_device as dev
import test_android_devlog as devlog
import test_android_suspend as suspend

REASON = "no process freeze started with a Ping outstanding (#2002)"
INCONCLUSIVE = f"""<test-run total="1" passed="0" failed="0" skipped="0" inconclusive="1" duration="0.1">
  <test-case name="T" fullname="Fake.T" result="Inconclusive"><reason><message>{REASON}</message></reason></test-case>
</test-run>"""
NAMED = f"suspend-cycles: INCONCLUSIVE Fake.T: {REASON}; not a pass"

DEVICE = r"""
if [ -f "$FAKE_WSL.lost" ]; then exit 1; fi
case "$*" in
  'shell p=x; '*)
    if dropped look "${FAKE_PING_DROPS:-0}"; then exit 0; fi
    printf '%s\n' "$2" > "$FAKE_WSL.device.sh"
    logcat() {
      local n
      echo "$*" >> "$FAKE_WSL.logcat.calls"
      n=$(($(cat "$FAKE_WSL.looks" 2>/dev/null || echo 0) + 1))
      echo "$n" > "$FAKE_WSL.looks"
      if [ "${FAKE_NO_PING:-0}" = 1 ] || { [ -n "${FAKE_PING_AFTER:-}" ] && [ ! -e "$FAKE_PING_AFTER" ]; }; then n=1; fi
      echo "12-27 10:00:00.000 26650 26700 I Unity   : TURBOHTTP_SUSPEND_PING_IN_FLIGHT n=$((n / 3 + 9))"
    }
    run-as() { echo "$(cat "$FAKE_WSL.looks") $*" >> "$FAKE_WSL.device.calls"; "$0" shell run-as "$@"; }
    sleep() { command sleep 0.01; }
    export -f logcat run-as sleep
    exec bash -c "$2" "$0" ;;
  'exec-out cat '*)
    if [ "${FAKE_INCONCLUSIVE:-0}" = 1 ]; then printf '%s\n' "$FAKE_XML"; exit 0; fi ;;
esac
"""

READY = 'cycles=2 bg=${FAKE_BG:-0} gap=0"'
assert suspend.ADB.count(READY) == 1 and suspend.ADB.count(suspend.PLAYER) == 1
READY_ON_PING = 'cycles=2 bg=${FAKE_BG:-0} gap=0$([ "${FAKE_NO_STOP_ON:-0}" = 1 ] || echo " stop-on=ping")"'
LOST = 'if [ -f "$FAKE_WSL.lost" ]; then exit 1; fi\n'  # after dropped() is defined
assert suspend.PLAYER.count(LOST) == 1
ADB = suspend.ADB.replace(READY, READY_ON_PING).replace(LOST, DEVICE)

HOST_STEPS = [suspend.HOME, "guard", "look", suspend.STOP, suspend.STOP, suspend.CONT, suspend.START]


class SuspendOnPingTests(unittest.TestCase):
    write_exe = staticmethod(dev.DeviceRunLivenessTests.write_exe)
    tearDown = dev.DeviceRunLivenessTests.tearDown
    plan = dev.DeviceRunLivenessTests.plan
    calls = dev.DeviceRunLivenessTests.calls
    finish = devlog.NoSerialDeviceLogTests.finish
    wait_until = devlog.NoSerialDeviceLogTests.wait_until
    command = suspend.SuspendCycleTests.command
    run_suspend = suspend.SuspendCycleTests.run_suspend
    start_suspend = suspend.SuspendCycleTests.start_suspend
    process_state = suspend.SuspendCycleTests.process_state
    bash_env = suspend.SuspendCycleTests.bash_env

    def setUp(self):
        suspend.SuspendCycleTests.setUp(self)
        self.write_exe(self.root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" /
                       "platform-tools" / "adb", ADB)
        self.env.update(FAKE_XML=INCONCLUSIVE)

    def steps(self):
        """The driver's calls in order. A STOP that the device script sent is logged like one of the driver's own."""
        named = ["look" if c.startswith("shell p=x; ") else "guard" if " sh -c " in c else c
                 for c in self.calls("adb")]
        return [c for c in named
                if c in ("look", "guard", suspend.HOME, suspend.STOP, suspend.CONT, suspend.START)]

    def test_each_cycle_stops_the_player_on_a_new_ping(self):
        result, out = self.run_suspend()
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("2 of 2 cycles froze", out)
        self.assertNotIn("no Ping in flight", out)
        self.assertEqual(self.steps(), HOST_STEPS * 2)
        # The announcement is new on looks 3 and 6: the Ping of the first look may have its Pong already.
        self.assertEqual(self.calls("device"), [f"3 {dev.PKG} kill -STOP 26650", f"6 {dev.PKG} kill -STOP 26650"])
        self.assertEqual(set(self.calls("logcat")), {"-d -b main -t 1000 -s Unity:V"}, "bounded reads, never a stream")
        self.assertEqual(self.process_state(), "S")

    def test_a_dropped_call_is_sent_again(self):
        result, out = self.run_suspend(FAKE_PING_DROPS="1")
        self.assertEqual(result.returncode, 0, out)
        self.assertNotIn("no Ping in flight", out)
        self.assertEqual(self.steps(), HOST_STEPS[:2] + ["look"] + HOST_STEPS[2:] + HOST_STEPS)

    def test_without_a_ping_the_player_is_stopped_all_the_same(self):
        result, out = self.run_suspend(FAKE_NO_PING="1", suspend_ping_s="1", FAKE_INCONCLUSIVE="1")
        self.assertIn("suspend 1/2: no Ping in flight was seen; stopping the player without one", out)
        self.assertIn("2 of 2 cycles froze", out)
        self.assertEqual(self.calls("device"), [])
        self.assertIn(NAMED, out)
        self.assertEqual(result.returncode, 4, out)

    def test_the_look_ends_before_its_adb_call_does(self):
        result, out = self.run_suspend(FAKE_NO_PING="1", TURBOHTTP_DEVICE_SHELL_TIMEOUT_S="3")
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("-lt 1 ]", pathlib.Path(f"{self.state}.device.sh").read_text())

    def test_a_ready_line_that_does_not_ask_waits_for_no_ping(self):
        result, out = self.run_suspend(FAKE_NO_STOP_ON="1")
        self.assertEqual(result.returncode, 0, out)
        self.assertEqual(self.steps(), [suspend.HOME, "guard", suspend.STOP, suspend.CONT, suspend.START] * 2)

    def test_an_inconclusive_test_is_named_and_no_pass(self):
        result, out = self.run_suspend(FAKE_INCONCLUSIVE="1")
        self.assertIn("2 of 2 cycles froze", out)
        self.assertIn("run-device-tests: " + NAMED, out)
        self.assertEqual(result.returncode, 4, out)

    # --- the player is never left stopped ---

    test_no_command_substitution_runs_while_the_player_may_be_stopped = (
        suspend.SuspendCycleTests.test_no_command_substitution_runs_while_the_player_may_be_stopped)

    def test_a_look_whose_adb_call_is_gone_sends_no_stop(self):
        result, out = self.run_suspend()
        self.assertEqual(result.returncode, 0, out)
        script = pathlib.Path(f"{self.state}.device.sh").read_text()
        stubs = ('logcat() { echo x >> looks; echo "PING_IN_FLIGHT n=$(wc -l < looks | tr -d " ")"; }; sleep() { :; }; '
                 'run-as() { echo "$@" >> killed; }; ')
        for closed, killed in (("", True), (" >&-", False)):
            where = self.root / f"device{killed}"
            where.mkdir()
            (where / "device.sh").write_text(stubs + script)
            subprocess.run(["bash", "-c", "bash ./device.sh" + closed], cwd=where, timeout=60, capture_output=True)
            self.assertEqual((where / "killed").exists(), killed, closed)

    def test_ctrl_c_during_the_look_leaves_the_player_running(self):
        after = self.root / "ping-after"
        proc, alive, _ = self.start_suspend(signal.SIGINT, FAKE_PING_AFTER=str(after))
        self.wait_until(proc, "looked for a Ping", lambda: "look" in self.steps())
        os.killpg(proc.pid, signal.SIGINT)
        after.touch()
        out = self.finish(proc, alive)
        self.assertEqual(proc.returncode, 130, out)
        self.assertEqual(self.process_state(), "S", out)


class IosSuspendVerdictTests(unittest.TestCase):
    write_exe = staticmethod(dev.DeviceRunLivenessTests.write_exe)
    setUp = dev.DeviceRunLivenessTests.setUp
    tearDown = dev.DeviceRunLivenessTests.tearDown

    def run_ios(self, results, *extra):
        """run-ios-player.sh on a stub Mac, as test_unitask_player.py runs it. The launch asks for one cycle and stays
        until the driver brought the player back."""
        xcode = self.root / "xcode"
        (xcode / "Unity-iPhone.xcodeproj").mkdir(parents=True, exist_ok=True)
        data = self.root / "data"
        (data / "Documents").mkdir(parents=True, exist_ok=True)
        activated = self.root / "activated"
        activated.write_text("")
        self.write_exe(self.root / "bin" / "xcodebuild", '#!/usr/bin/env bash\nwhile [ $# -gt 0 ]; do\n'
                       '  [ "$1" != -derivedDataPath ] || mkdir -p "$2/Build/Products/Release-iphonesimulator/T.app"\n'
                       '  shift\ndone\n')
        self.write_exe(self.root / "bin" / "xcrun", '#!/usr/bin/env bash\ncase "$*" in\n'
                       '  *get_app_container*) echo "$FAKE_DATA" ;;\n'
                       '  *--console-pty*)\n'
                       '    echo "TURBOHTTP_DEVICE_RUN started tests=1"\n'
                       '    echo "TURBOHTTP_SUSPEND_READY cycles=1 bg=0 gap=0 stop-on=ping"\n'
                       '    if [ "$FAKE_WAIT" = 1 ]; then\n'
                       '      for ((i = 0; i < 600; i++)); do\n'
                       '        [ "$(wc -l < "$FAKE_ACTIVATED")" -lt 2 ] || break; sleep 0.1\n'
                       '      done\n'
                       '    fi\n'
                       '    printf "%s\\n" "$FAKE_RESULTS" > "$FAKE_DATA/Documents/results.xml" ;;\n'
                       '  "simctl launch "*) echo "${!#}" >> "$FAKE_ACTIVATED" ;;\nesac\n')
        self.write_exe(self.root / "bin" / "lipo", "#!/usr/bin/env bash\necho arm64\n")
        mac = self.root / "env.sh"
        mac.write_text(f"function /usr/libexec/PlistBuddy {{ echo {dev.PKG}; }}\n")
        result = subprocess.run(
            ["bash", str(dev.UNITY_DIR / "run-ios-player.sh"), str(xcode), "--simulator", "0-0-0-0-0", *extra],
            env=dict(self.env, PATH=f"{self.root / 'bin'}{os.pathsep}{os.environ['PATH']}", BASH_ENV=str(mac),
                     FAKE_DATA=str(data), FAKE_RESULTS=results, FAKE_ACTIVATED=str(activated),
                     FAKE_WAIT="1" if extra else "0"),
            capture_output=True, text=True, timeout=180)
        return result, result.stdout + result.stderr, activated.read_text().split()

    def test_an_inconclusive_test_is_named_and_fails_the_launch(self):
        result, out, activated = self.run_ios(INCONCLUSIVE, "--suspend-cycles")
        self.assertEqual(activated, ["com.apple.Preferences", dev.PKG], "the READY line still drives the cycles")
        self.assertIn("run-ios-player: " + NAMED, out)
        self.assertEqual(result.returncode, 1, out)

    def test_a_passed_suspend_run_passes(self):
        passed = ('<test-run total="1" passed="1" failed="0" skipped="0" inconclusive="0" duration="0.1">'
                  '<test-case name="T" fullname="Fake.T" result="Passed" /></test-run>')
        result, out, _ = self.run_ios(passed, "--suspend-cycles")
        self.assertEqual(result.returncode, 0, out)
        self.assertNotIn("INCONCLUSIVE", out)

    def test_without_the_option_an_explained_inconclusive_test_stays_a_skip(self):
        result, out, _ = self.run_ios(INCONCLUSIVE)
        self.assertEqual(result.returncode, 0, out)
        self.assertNotIn("INCONCLUSIVE", out)


if __name__ == "__main__":
    unittest.main()
