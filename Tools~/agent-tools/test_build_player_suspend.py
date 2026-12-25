"""Tests that build-player.sh --suspend never leaves the player stopped (#1896), with the fakes of
test_android_player_run.py. The signal tests hold the script in its freeze: there the fake sleep does not return.
"""
import os
import pathlib
import re
import signal
import subprocess
import time
import unittest

import test_android_player_run as player

SUSPEND_S = "10"
STOP = "shell kill -STOP 4242"
CONT = "shell kill -CONT 4242"


class BuildPlayerSuspendTests(unittest.TestCase):
    setUp = player.AndroidPlayerRunTests.setUp
    setUp_base = player.AndroidPlayerRunTests.setUp_base
    tearDown = player.AndroidPlayerRunTests.tearDown
    write_exe = staticmethod(player.AndroidPlayerRunTests.write_exe)
    plan = player.AndroidPlayerRunTests.plan
    calls = player.AndroidPlayerRunTests.calls
    run_script = player.AndroidPlayerRunTests.run_script
    logcat = player.AndroidPlayerRunTests.logcat
    resume_logcat = player.AndroidPlayerRunTests.resume_logcat
    run_apk = player.AndroidPlayerRunTests.run_apk
    suspend_run = player.AndroidPlayerRunTests.suspend_run

    def process_state(self):
        return pathlib.Path(f"{self.state}.pstate").read_text().strip()

    def assert_resumed(self, out, stop=STOP, cont=CONT):
        calls = self.calls("adb")
        seen = "\n".join([out, "adb calls:", *calls])
        self.assertEqual(self.process_state(), "S", seen)
        self.assertIn(stop, calls, seen)
        self.assertIn(cont, calls[len(calls) - calls[::-1].index(stop):], f"no CONT after the STOP\n{seen}")

    def start(self, signum, **env):
        """Starts the script in its own session, its output in a file; returns it and a reader of that file."""
        self.logcat(player.PASS_LOG[:2] + [player.SUSPEND_READY])
        output = self.root / "output"
        with output.open("w") as sink:
            proc = subprocess.Popen(
                ["bash", str(player.wsl.UNITY_DIR / "build-player.sh"), "--target", "android-il2cpp", "--apk",
                 str(self.apk), "--suspend"], env=dict(self.env, **env), stdout=sink, stderr=subprocess.STDOUT,
                start_new_session=True, preexec_fn=lambda: signal.signal(signum, signal.SIG_DFL))
        self.addCleanup(self.kill_session, proc)
        return proc, output.read_text

    @staticmethod
    def kill_session(proc):
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        proc.wait()

    def interrupt(self, signum, code, stop=STOP, cont=CONT, **env):
        """Sends signum to the script's process group (a terminal's Ctrl-C or hangup) while the player is stopped."""
        self.write_exe(self.root / "bin" / "sleep", '#!/usr/bin/env bash\necho "$*" >> "$FAKE_WSL.sleep.calls"\n'
                       f'[ "$1" != {SUSPEND_S} ] || PATH=/usr/bin:/bin exec sleep 600\n')
        proc, output = self.start(signum, **env)
        calls = pathlib.Path(f"{self.state}.sleep.calls")
        deadline = time.monotonic() + 60
        while not (calls.exists() and SUSPEND_S in calls.read_text().split()):
            self.assertIsNone(proc.poll(), output())
            self.assertLess(time.monotonic(), deadline, output())
            time.sleep(0.02)
        self.assertEqual(self.process_state(), "T", output())
        os.killpg(proc.pid, signum)
        proc.wait(timeout=60)
        self.assertEqual(proc.returncode, code, output())
        self.assert_resumed(output(), stop, cont)

    def test_ctrl_c_while_stopped_resumes_the_player(self):
        self.interrupt(signal.SIGINT, 130)

    def test_hangup_while_stopped_resumes_the_player(self):
        self.interrupt(signal.SIGHUP, 129)

    def test_termination_while_stopped_resumes_the_player(self):
        self.interrupt(signal.SIGTERM, 143)

    def test_an_interrupt_resumes_through_run_as(self):
        run_as = f"shell run-as {player.PKG} kill "
        self.interrupt(signal.SIGINT, 130, stop=run_as + "-STOP 4242", cont=run_as + "-CONT 4242",
                       FAKE_ADB_ROOT="deny", FAKE_ADB_RUNAS="1")

    def test_a_hangup_during_the_stop_call_resumes_the_player(self):
        proc, output = self.start(signal.SIGHUP, FAKE_STOP_HANGS_UP="1")
        pathlib.Path(f"{self.state}.script.pid").write_text(str(proc.pid))
        proc.wait(timeout=60)
        self.assertEqual(proc.returncode, 129, output())
        self.assert_resumed(output())

    # bash 5.2 skips the EXIT trap, or cannot parse the signal's trap, when the signal is pending or arrives while it
    # expands a command substitution (#1889).

    def bash_env(self, body):
        """Makes body and set -x the start of the script, and of none of the bash processes around it."""
        path = self.root / "bashenv"
        path.write_text('if [ "${0##*/}" = build-player.sh ]; then\n' + body + "set -x\nfi\n")
        return str(path)

    def test_a_hangup_pending_at_the_next_command_resumes_the_player(self):
        # The xtrace prompt, expanded by a substitution of its own, hangs the script up as it traces its first command
        # after the STOP, before it expands that command's words.
        env = self.bash_env('''
signal_once() {  # $1: BASH_SUBSHELL in the prompt's substitution, 1 for a command of the script's own shell
  [ "$1" = 1 ] && [ ! -e "$FAKE_WSL.signalled" ] && [ "$(cat "$FAKE_WSL.pstate" 2>/dev/null)" = T ] || return 0
  : > "$FAKE_WSL.signalled"; kill -HUP "$$"
}
PS4='$(signal_once $BASH_SUBSHELL)+ '
''')
        proc, output = self.start(signal.SIGHUP, BASH_ENV=env)
        proc.wait(timeout=60)
        self.assertTrue(pathlib.Path(f"{self.state}.signalled").exists(), output())
        self.assertEqual(proc.returncode, 129, output())
        self.assert_resumed(output())

    def test_no_command_substitution_runs_while_the_player_may_be_stopped(self):
        # A signal at any other instant of a substitution cannot be timed: none may run while suspend_pid is set.
        # xtrace repeats the "+" of its prompt for a command of a substitution.
        result, out = self.suspend_run(BASH_ENV=self.bash_env("PS4='+ '\n"))
        self.assertEqual(result.returncode, 0, out)
        stopped, windows, substituted = False, 0, []
        for line in result.stderr.splitlines():
            if re.fullmatch(r"\++ suspend_pid=4242", line):
                stopped, windows = True, windows + 1
            elif re.fullmatch(r"\++ suspend_pid=", line):
                stopped = False
            elif stopped and line.startswith("++"):
                substituted.append(line)
        self.assertEqual((windows, stopped), (1, False), "one window, closed by the resume")
        self.assertEqual(substituted, [])

    def test_a_stop_that_reports_failure_ends_the_run_and_resumes_the_player(self):
        result, out = self.suspend_run(FAKE_STOP_FAILS="1")
        self.assertEqual(result.returncode, 2, out)
        self.assertIn("adb kill -STOP 4242 (root) failed", out)
        self.assertEqual(self.calls("adb").count(STOP), 8)
        self.assert_resumed(out)

    def test_a_dropped_cont_is_sent_again(self):
        result, out = self.suspend_run(FAKE_CONT_DROPS="2")
        self.assertEqual(result.returncode, 0, out)
        self.assertEqual(self.calls("adb").count(CONT), 3)
        self.assert_resumed(out)

    def test_an_unconfirmed_cont_names_the_resume_command(self):
        result, out = self.suspend_run(FAKE_CONT_DROPS="1000")
        self.assertEqual(result.returncode, 2, out)
        self.assertIn("could not resume com.turbohttp.playersmoke (pid 4242); resume it with adb shell kill -CONT 4242",
                      result.stderr)
        self.assertNotIn(player.LAUNCHER_START, self.calls("adb"), "the run does not go on with a stopped player")
        # Eight tries in the run, eight more from the EXIT trap.
        self.assertEqual(self.calls("adb").count(CONT), 16)


if __name__ == "__main__":
    unittest.main()
