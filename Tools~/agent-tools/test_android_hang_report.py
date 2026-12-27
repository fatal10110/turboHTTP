"""Tests for what finish (test_android_devlog.py) reports about a run that does not end (#1977).

A short shell script stands in for run-device-tests.sh: it prints a line, leaves processes behind and creates
"started" once they exist, so the time limit of finish is only reached with the hang in place.
"""
import os
import pathlib
import signal
import subprocess
import sys
import time
import unittest

import test_android_device as dev
import test_android_devlog as devlog

CALL = "shell run-as com.turbohttp.devicetests kill -STOP 26650"
# A child of the stand-in script, started once ps shows its command and not yet the forked shell.
CHILD = 'sleep 600 {}& until [ "$(ps -o args= -p $!)" = "sleep 600" ]; do :; done'
CHILD_LINE = r"(?m)\ssleep 600$"


class HangReportTests(unittest.TestCase):
    setUp = dev.DeviceRunLivenessTests.setUp
    tearDown = dev.DeviceRunLivenessTests.tearDown
    write_exe = staticmethod(dev.DeviceRunLivenessTests.write_exe)
    calls = dev.DeviceRunLivenessTests.calls
    finish = devlog.NoSerialDeviceLogTests.finish
    wait_until = devlog.NoSerialDeviceLogTests.wait_until

    def start(self, script):
        pathlib.Path(f"{self.state}.adb.calls").write_text(CALL + "\n")
        alive, inherited = os.pipe()
        self.addCleanup(os.close, alive)
        try:
            proc = subprocess.Popen(
                ["bash", "-c", script], cwd=self.root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                start_new_session=True, pass_fds=(inherited,))
        finally:
            os.close(inherited)
        self.addCleanup(devlog.NoSerialDeviceLogTests.kill_session, proc)
        started = self.root / "started"
        # The script may be over by now, so not wait_until, which fails on that.
        deadline = time.monotonic() + 60
        while not started.exists():
            self.assertLess(time.monotonic(), deadline, "the stand-in script failed")
            time.sleep(0.01)
        return proc, alive

    def report(self, proc, alive, **limits):
        with self.assertRaises(AssertionError) as failed:
            self.finish(proc, alive, **limits)
        message = str(failed.exception)
        self.assertIn("waiting for the player", message, "the output")
        self.assertIn(CALL, message, "the adb calls")
        return message

    def test_a_script_that_does_not_end_is_reported_with_its_processes(self):
        proc, alive = self.start(f"echo waiting for the player; {CHILD.format('')}; : > started; wait")
        message = self.report(proc, alive, timeout=0.1)
        self.assertIn("the run did not end in 0.1 s", message)
        self.assertIn("the script is still running", message)
        self.assertRegex(message, CHILD_LINE)
        self.assertEqual(proc.returncode, -signal.SIGKILL)

    def test_a_child_that_holds_the_output_after_the_script_is_reported(self):
        proc, alive = self.start(f"echo waiting for the player; {CHILD.format('')}; : > started")
        proc.wait(timeout=60)
        message = self.report(proc, alive, timeout=0.1)
        self.assertIn("the script exited with 0", message)
        self.assertRegex(message, CHILD_LINE)

    def test_a_child_without_the_output_is_reported_after_the_script(self):
        proc, alive = self.start(f"echo waiting for the player; {CHILD.format('>/dev/null 2>&1 ')}; : > started")
        message = self.report(proc, alive, linger=0.1)
        self.assertIn("a process of the run is still alive", message)
        self.assertIn("the script exited with 0", message)
        self.assertRegex(message, CHILD_LINE)

    def test_a_process_outside_the_session_does_not_hold_the_report(self):
        escape = ("import os, time; os.setsid(); open('pid', 'w').write(str(os.getpid())); "
                  "open('started', 'w').close(); time.sleep(600)")
        proc, alive = self.start(f'echo waiting for the player; "{sys.executable}" -c "{escape}" & wait')
        self.addCleanup(os.kill, int((self.root / "pid").read_text()), signal.SIGKILL)
        message = self.report(proc, alive, timeout=0.1, linger=0.1)
        self.assertIn("the run did not end in 0.1 s", message)


if __name__ == "__main__":
    unittest.main()
