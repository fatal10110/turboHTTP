"""Tests for the suspend driver of Tools~/unity/run-device-tests.sh --suspend-cycles (#1312).

The stub adb of test_android_device.py gets a fake test player: its launch logs TURBOHTTP_SUSPEND_READY, a /proc
state that run-as kill -STOP/-CONT change, and an activity start that logs TURBOHTTP_SUSPEND_RESUMED (only for a
player that is not stopped). After the last cycle the player logs TURBOHTTP_SUSPEND_RESULT and writes its result
file. FAKE_STOP_DROPS / FAKE_CONT_DROPS lose that many kill calls without a sign, FAKE_STOP_IGNORED=1 loses every
STOP, FAKE_THAWS_ITSELF=1 resumes the player behind the script's back, FAKE_LOSE_ADB_ON_STOP=1 fails every adb call
from the first STOP on, FAKE_HANG_ON_STOP=1 makes every adb call but "devices" hang from that STOP on,
FAKE_GUARD_DROPS loses that many calls that start the device timer, FAKE_HOME_FAILS / FAKE_START_FAILS fail that many
HOME / activity start calls, FAKE_LOGCAT_OLD=1 is a logcat without -v epoch,
FAKE_NO_READY=1 a test that never asks.
"""
import os
import pathlib
import re
import shutil
import signal
import subprocess
import time
import unittest

import test_android_device as dev
import test_android_devlog as devlog

PLAYER = r"""
player_log() {
  local n
  n=$(($(cat "$FAKE_WSL.log.count" 2>/dev/null || echo 0) + 1))
  echo "$n" > "$FAKE_WSL.log.count"
  printf '%d.000  26650  26700 I Unity   : %s\n' "$((1700000000 + n))" "$1" >> "$FAKE_WSL.log"
}
dropped() {  # $1: the kill's name, $2: how many calls to lose
  local n
  n=$(($(cat "$FAKE_WSL.$1.count" 2>/dev/null || echo 0) + 1))
  echo "$n" > "$FAKE_WSL.$1.count"
  [ "$n" -le "$2" ]
}
if [ -f "$FAKE_WSL.lost" ]; then exit 1; fi
# exec: the process adb's bound kills is the one that hangs, so its output closes with it.
if [ -f "$FAKE_WSL.hung" ] && [ "$*" != devices ]; then exec sleep 600; fi
case "$*" in
  'logcat -d -v epoch '*|'logcat -v epoch '*)
    if [ "${FAKE_LOGCAT_OLD:-0}" = 1 ]; then echo "Invalid parameter epoch to -v"; exit 0; fi
    since=""
    case "$*" in *' -t '*) since="${*##* }" ;; esac
    awk -v since="$since" 'since == "" || $1 + 0 >= since + 0' "$FAKE_WSL.log" 2>/dev/null
    exit 0 ;;
  'logcat -d -s Unity:V') cat "$FAKE_WSL.log" 2>/dev/null; exit 0 ;;
  'shell monkey '*)
    echo S > "$FAKE_WSL.pstate"
    player_log "TURBOHTTP_DEVICE_RUN started tests=1"
    [ "${FAKE_NO_READY:-0}" = 1 ] || player_log "TURBOHTTP_SUSPEND_READY cycles=2 bg=${FAKE_BG:-0} gap=0"
    if [ "${FAKE_NO_READY:-0}" = 1 ]; then touch "$FAKE_WSL.finished"; fi ;;
  "shell run-as $pkg kill -STOP 26650")
    if [ "${FAKE_LOSE_ADB_ON_STOP:-0}" = 1 ]; then echo T > "$FAKE_WSL.pstate"; touch "$FAKE_WSL.lost"; exit 1; fi
    if [ "${FAKE_HANG_ON_STOP:-0}" = 1 ]; then touch "$FAKE_WSL.hung"; echo T > "$FAKE_WSL.pstate"; exec sleep 600; fi
    if [ "${FAKE_STOP_IGNORED:-0}" != 1 ] && ! dropped stop "${FAKE_STOP_DROPS:-0}"; then echo T > "$FAKE_WSL.pstate"; fi
    exit 0 ;;
  "shell run-as $pkg kill -CONT 26650")
    if ! dropped cont "${FAKE_CONT_DROPS:-0}"; then echo S > "$FAKE_WSL.pstate"; fi
    exit 0 ;;
  "shell run-as $pkg cat /proc/26650/stat"*)
    printf '26650 (.devicetests) %s 1133 1133 0 0\n' "$(cat "$FAKE_WSL.pstate")"
    if [ "${FAKE_THAWS_ITSELF:-0}" = 1 ]; then echo S > "$FAKE_WSL.pstate"; fi
    exit 0 ;;
  "shell run-as $pkg sh -c "*)
    if ! dropped guard "${FAKE_GUARD_DROPS:-0}"; then
      echo "$*" >> "$FAKE_WSL.guards"
      token="$*"; token="${token#*echo }"; echo "${token%% *}"
    fi
    exit 0 ;;
  'shell input keyevent KEYCODE_HOME')
    if dropped home "${FAKE_HOME_FAILS:-0}"; then exit 1; fi
    exit 0 ;;
  'shell am start '*)
    if dropped start "${FAKE_START_FAILS:-0}"; then exit 1; fi
    if [ "$(cat "$FAKE_WSL.pstate")" != T ]; then
      n=$(($(cat "$FAKE_WSL.resumes" 2>/dev/null || echo 0) + 1))
      echo "$n" > "$FAKE_WSL.resumes"
      player_log "TURBOHTTP_SUSPEND_RESUMED n=$n gap=1s"
      if [ "$n" = 2 ]; then player_log "TURBOHTTP_SUSPEND_RESULT resumes=2"; touch "$FAKE_WSL.finished"; fi
    fi
    exit 0 ;;
esac
"""

assert dev.ADB.count(devlog.MAIN_CASE) == 1
ADB = dev.ADB.replace(devlog.MAIN_CASE, "\n" + PLAYER + devlog.MAIN_CASE)

# A timeout that, unlike GNU's, does not reset an ignored signal for its command before sending SIGTERM.
TIMEOUT = """#!/usr/bin/env python3
import subprocess, sys
command = subprocess.Popen(sys.argv[2:])
try:
    sys.exit(command.wait(float(sys.argv[1])))
except subprocess.TimeoutExpired:
    command.terminate()
    command.wait()
    sys.exit(124)
"""

STOP = f"shell run-as {dev.PKG} kill -STOP 26650"
CONT = f"shell run-as {dev.PKG} kill -CONT 26650"
HOME = "shell input keyevent KEYCODE_HOME"
START = (f"shell am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER "
         f"-n {dev.PKG}/com.unity3d.player.UnityPlayerActivity")


class SuspendCycleTests(unittest.TestCase):
    write_exe = staticmethod(dev.DeviceRunLivenessTests.write_exe)
    tearDown = dev.DeviceRunLivenessTests.tearDown
    plan = dev.DeviceRunLivenessTests.plan
    calls = dev.DeviceRunLivenessTests.calls
    finish = devlog.NoSerialDeviceLogTests.finish
    wait_until = devlog.NoSerialDeviceLogTests.wait_until

    def setUp(self):
        dev.DeviceRunLivenessTests.setUp(self)
        self.write_exe(self.root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" /
                       "platform-tools" / "adb", ADB)
        self.env.update(suspend_settle_s="0")
        self.plan("gone live*")

    def command(self, *extra):
        return ["bash", str(dev.UNITY_DIR / "run-device-tests.sh"), "--serial", dev.SERIAL, "--skip-build",
                "--filter", "Fake", *extra]

    def run_suspend(self, **env):
        result = subprocess.run(self.command("--suspend-cycles"), env=dict(self.env, **env), capture_output=True,
                                text=True, timeout=240)
        return result, result.stdout + result.stderr

    def process_state(self):
        return pathlib.Path(f"{self.state}.pstate").read_text().strip()

    def driven(self):
        return [c for c in self.calls("adb") if c in (HOME, STOP, CONT, START) or " sh -c " in c]

    def test_each_cycle_stops_and_resumes_the_player(self):
        result, out = self.run_suspend()
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("suspend-cycles: 2 of 2 cycles froze the process", out)
        self.assertIn("run-tests: total=1 passed=1", out)
        self.assertIn("device: ", out)
        steps = ["guard" if " sh -c " in c else c for c in self.driven()]
        self.assertEqual(steps, [HOME, "guard", STOP, CONT, START] * 2)
        self.assertEqual(self.process_state(), "S")

    def test_dropped_stop_and_cont_calls_are_sent_again(self):
        result, out = self.run_suspend(FAKE_STOP_DROPS="2", FAKE_CONT_DROPS="2")
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("2 of 2 cycles froze", out)
        self.assertEqual(self.calls("adb").count(STOP), 4)
        self.assertEqual(self.calls("adb").count(CONT), 4)

    def test_failed_home_and_activity_start_calls_are_sent_again(self):
        result, out = self.run_suspend(FAKE_HOME_FAILS="1", FAKE_START_FAILS="1")
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("2 of 2 cycles froze", out)
        steps = ["guard" if " sh -c " in c else c for c in self.driven()]
        self.assertEqual(steps, [HOME, HOME, "guard", STOP, CONT, START, START, HOME, "guard", STOP, CONT, START])

    def test_a_stop_that_never_arrives_fails_the_run(self):
        result, out = self.run_suspend(FAKE_STOP_IGNORED="1", suspend_tries="3")
        self.assertEqual(result.returncode, 1, out)
        self.assertIn("suspend 1/2: did not freeze: kill -STOP did not stop pid 26650", out)
        self.assertIn("0 of 2 cycles froze", out)
        self.assertIn("run-tests: total=1 passed=1", out, "the tests passed: the unfrozen cycles alone fail the run")

    def test_a_player_that_does_not_stay_stopped_fails_the_run(self):
        result, out = self.run_suspend(FAKE_THAWS_ITSELF="1")
        self.assertEqual(result.returncode, 1, out)
        self.assertIn("suspend 1/2: did not freeze: pid 26650 was not stopped after 0 s (state S)", out)
        self.assertIn("0 of 2 cycles froze", out)

    def test_a_run_that_never_asks_for_a_cycle_fails(self):
        result, out = self.run_suspend(FAKE_NO_READY="1")
        self.assertEqual(result.returncode, 1, out)
        self.assertIn("no TURBOHTTP_SUSPEND_READY was seen", out)
        self.assertNotIn(HOME, self.calls("adb"))

    def test_logcat_without_epoch_times_is_read_from_the_unity_log(self):
        result, out = self.run_suspend(FAKE_LOGCAT_OLD="1")
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("2 of 2 cycles froze", out)

    def test_without_the_option_nothing_is_backgrounded(self):
        pathlib.Path(f"{self.state}.finished").touch()
        self.plan("gone live*")
        result = subprocess.run(self.command(), env=self.env, capture_output=True, text=True, timeout=120)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.driven(), [])

    def test_the_option_needs_a_serial(self):
        result = subprocess.run(["bash", str(dev.UNITY_DIR / "run-device-tests.sh"), "--suspend-cycles"],
                                env=self.env, capture_output=True, text=True, timeout=60)
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("--suspend-cycles needs --serial", result.stderr)
        self.assertEqual(self.calls("adb"), [])

    # --- the player is never left stopped ---

    def start_suspend(self, signum, **env):
        """Starts the script in its own session; returns it, the pipe that closes with its last process and a
        check for "the player is stopped"."""
        alive, inherited = os.pipe()
        self.addCleanup(os.close, alive)
        try:
            proc = subprocess.Popen(
                self.command("--suspend-cycles"), env=dict(self.env, **env), stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT, text=True, start_new_session=True, pass_fds=(inherited,),
                preexec_fn=lambda: signal.signal(signum, signal.SIG_DFL))
        finally:
            os.close(inherited)
        self.addCleanup(devlog.NoSerialDeviceLogTests.kill_session, proc)
        state = pathlib.Path(f"{self.state}.pstate")
        return proc, alive, lambda: state.exists() and state.read_text().strip() == "T"

    def interrupt(self, signum, code):
        """Sends signum to the script's process group (a terminal's Ctrl-C or hangup) while the player is stopped."""
        proc, alive, stopped = self.start_suspend(signum, FAKE_BG="120")
        self.wait_until(proc, "stopped the player", stopped)
        os.killpg(proc.pid, signum)
        self.assert_resumed(proc, self.finish(proc, alive), code)

    def assert_resumed(self, proc, out, code):
        """The script ended with code and left the player running. An interrupted state read outlives the signal (its
        timeout has a process group of its own) and may log its call at any later point."""
        adb = self.calls("adb")
        seen = "\n".join([out, "adb calls:", *adb])
        self.assertEqual(proc.returncode, code, seen)
        self.assertEqual(self.process_state(), "S", seen)
        self.assertIn(STOP, adb, seen)
        self.assertIn(CONT, adb[len(adb) - adb[::-1].index(STOP):], f"no CONT after the last STOP\n{seen}")

    def test_ctrl_c_while_stopped_resumes_the_player(self):
        self.interrupt(signal.SIGINT, 130)

    def test_hangup_while_stopped_resumes_the_player(self):
        self.interrupt(signal.SIGHUP, 129)

    def test_termination_while_stopped_resumes_the_player(self):
        self.interrupt(signal.SIGTERM, 143)

    # A signal to the process group that arrives while bash starts a command can reach the script and not the
    # command. The script takes the trap when the command ends, so the wait in the background must be made of short
    # ones (#1977). This sleep plays that command: the first one with the player stopped signals the script alone.

    def signal_that_misses_the_sleep(self, signum, code):
        self.write_exe(self.root / "bin" / "sleep", f"""#!/usr/bin/env bash
if [ "$(cat "$FAKE_WSL.pstate" 2>/dev/null)" = T ] && [ ! -e "$FAKE_WSL.signalled" ]; then
  : > "$FAKE_WSL.signalled"; kill -{signum.name[3:]} "$PPID"
fi
exec "{shutil.which("sleep")}" "$@"
""")
        proc, alive, _ = self.start_suspend(signum, FAKE_BG="120",
                                            PATH=f"{self.root / 'bin'}{os.pathsep}{os.environ['PATH']}")
        out = self.finish(proc, alive)
        self.assertTrue(pathlib.Path(f"{self.state}.signalled").exists(), out)
        self.assert_resumed(proc, out, code)

    def test_ctrl_c_that_misses_the_sleep_resumes_the_player(self):
        self.signal_that_misses_the_sleep(signal.SIGINT, 130)

    def test_hangup_that_misses_the_sleep_resumes_the_player(self):
        self.signal_that_misses_the_sleep(signal.SIGHUP, 129)

    def test_termination_that_misses_the_sleep_resumes_the_player(self):
        self.signal_that_misses_the_sleep(signal.SIGTERM, 143)

    # bash 5.2 skips the EXIT trap, or cannot parse the signal's trap, when the signal is pending or arrives while it
    # expands a command substitution (#1889).

    def test_a_hangup_pending_at_the_next_command_resumes_the_player(self):
        # The xtrace prompt, expanded by a substitution of its own, hangs the script up as it traces its first command
        # after the STOP, before it expands that command's words.
        self.bash_env('''
signal_once() {  # $1: BASH_SUBSHELL in the prompt's substitution, 1 for a command of the script's own shell
  [ "$1" = 1 ] && [ ! -e "$FAKE_WSL.signalled" ] && [ "$(cat "$FAKE_WSL.pstate" 2>/dev/null)" = T ] || return 0
  : > "$FAKE_WSL.signalled"; kill -HUP "$$"
}
PS4='$(signal_once $BASH_SUBSHELL)+ '
''')
        proc, alive, _ = self.start_suspend(signal.SIGHUP, BASH_ENV=str(self.root / "bashenv"))
        out = self.finish(proc, alive)
        self.assertTrue(pathlib.Path(f"{self.state}.signalled").exists(), out)
        self.assert_resumed(proc, out, 129)

    def test_no_command_substitution_runs_while_the_player_may_be_stopped(self):
        # A signal at any other instant of a substitution cannot be timed: none may run while suspend_pid is set.
        # xtrace repeats the "+" of its prompt for a command of a substitution.
        self.bash_env("PS4='+ '\n")
        result, out = self.run_suspend(BASH_ENV=str(self.root / "bashenv"))
        self.assertEqual(result.returncode, 0, out)
        stopped, windows, substituted = False, 0, []
        for line in result.stderr.splitlines():
            if re.fullmatch(r"\++ suspend_pid=26650", line):
                stopped, windows = True, windows + 1
            elif re.fullmatch(r"\++ suspend_pid=", line):
                stopped = False
            elif stopped and line.startswith("++"):
                substituted.append(line)
        self.assertEqual((windows, stopped), (2, False), "one window for each cycle")
        self.assertEqual(substituted, [])

    def bash_env(self, body):
        """Makes body and set -x the start of the script, and of none of the bash processes around it."""
        (self.root / "bashenv").write_text(
            'if [ "${0##*/}" = run-device-tests.sh ]; then\n' + body + "set -x\nfi\n")

    def test_adb_lost_while_stopped_leaves_the_timer_and_names_the_command(self):
        result, out = self.run_suspend(FAKE_LOSE_ADB_ON_STOP="1", suspend_tries="2",
                                       TURBOHTTP_DEVICE_SHELL_CHECKS="2")
        self.assertEqual(result.returncode, 6, out)
        self.assertIn(f"resume it with adb -s {dev.SERIAL} shell run-as {dev.PKG} kill -CONT 26650", result.stderr)
        adb = self.calls("adb")
        self.assertLess(next(i for i, c in enumerate(adb) if " sh -c " in c), adb.index(STOP),
                        "the timer is armed before the STOP")
        self.assertIn(CONT, adb, "the resume is still tried")

    def test_a_dropped_timer_start_is_sent_again(self):
        result, out = self.run_suspend(FAKE_GUARD_DROPS="1")
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("2 of 2 cycles froze", out)
        steps = ["guard" if " sh -c " in c else c for c in self.driven()]
        self.assertEqual(steps, [HOME, "guard", "guard", STOP, CONT, START, HOME, "guard", STOP, CONT, START])

    def test_no_stop_is_sent_without_the_device_timer(self):
        result, out = self.run_suspend(FAKE_GUARD_DROPS="1000", suspend_tries="3")
        self.assertEqual(result.returncode, 1, out)
        self.assertIn("suspend 1/2: did not freeze: the device did not confirm the resume timer", out)
        self.assertIn("0 of 2 cycles froze", out)
        self.assertNotIn(STOP, self.calls("adb"))
        self.assertEqual(self.driven().count(START), 2, "the player is brought back from HOME")

    # --- a hung adb: every call of the driver is bounded ---

    HUNG = dict(FAKE_HANG_ON_STOP="1", TURBOHTTP_DEVICE_SHELL_TIMEOUT_S="1", suspend_stop_s="2", suspend_cont_s="2")

    def assert_names_the_resume_command(self, out):
        self.assertIn(f"resume it with adb -s {dev.SERIAL} shell run-as {dev.PKG} kill -CONT 26650", out)

    def test_an_adb_that_hangs_after_the_stop_ends_the_run(self):
        # run_suspend's own timeout is the bound: with adbr's retries the first kill alone held the run far longer.
        result, out = self.run_suspend(TURBOHTTP_DEVICE_SHELL_CHECKS="2", **self.HUNG)
        self.assertEqual(result.returncode, 6, out)
        self.assert_names_the_resume_command(result.stderr)
        self.assertEqual(self.calls("adb").count(STOP), 1, "no STOP starts after the deadline")
        self.assertIn(CONT, self.calls("adb"))

    def test_the_resume_on_exit_stays_bounded_when_timeout_keeps_ignored_signals(self):
        self.write_exe(self.root / "bin" / "timeout", TIMEOUT)
        result, out = self.run_suspend(TURBOHTTP_DEVICE_SHELL_CHECKS="2",
                                       PATH=f"{self.root / 'bin'}{os.pathsep}{os.environ['PATH']}", **self.HUNG)
        self.assertEqual(result.returncode, 6, out)
        self.assert_names_the_resume_command(result.stderr)

    def test_ctrl_c_with_a_hung_adb_gives_up_and_names_the_command(self):
        proc, alive, stopped = self.start_suspend(signal.SIGINT, **self.HUNG)
        self.wait_until(proc, "stopped the player", stopped)
        os.killpg(proc.pid, signal.SIGINT)
        out = self.finish(proc, alive)
        self.assertEqual(proc.returncode, 130, out)
        self.assert_names_the_resume_command(out)

    def test_the_device_timer_resumes_only_its_own_cycle(self):
        result, out = self.run_suspend()
        self.assertEqual(result.returncode, 0, out)
        guards = pathlib.Path(f"{self.state}.guards").read_text().splitlines()
        prefix = f"shell run-as {dev.PKG} sh -c '"
        first, second = [g[len(prefix):-1] for g in guards]
        self.assertIn("sleep 60;", first)
        self.assertIn("|| exit; setsid sh -c ", first, "in the adb shell's session the timer keeps that call open")
        # The scripts as the device's sh gets them, with sleep and kill recorded instead of run.
        # setsid runs its sh -c script in place, so the stubs reach it.
        stubs = 'sleep() { :; }; kill() { echo "$@" >> killed; }; setsid() { eval "$3"; }; '
        data = self.root / "appdata"
        data.mkdir()
        started = subprocess.run(["sh", "-c", stubs + first + "; wait"], cwd=data, check=True, timeout=60,
                                 capture_output=True, text=True)
        self.assertEqual(started.stdout, (data / "turbohttp-suspend-guard").read_text(), "the token confirms it")
        self.assertEqual((data / "killed").read_text(), "-CONT 26650\n")
        (data / "killed").unlink()
        # A later cycle armed its own timer while the first one still slept: the first one does nothing.
        later = first.replace("sleep 60;", "echo later > turbohttp-suspend-guard;")
        subprocess.run(["sh", "-c", stubs + later + "; wait"], cwd=data, check=True, timeout=60, capture_output=True)
        self.assertEqual((data / "turbohttp-suspend-guard").read_text(), "later\n", "the later cycle's token was there")
        self.assertFalse((data / "killed").exists())
        self.assertNotEqual(first, second)


if __name__ == "__main__":
    unittest.main()
