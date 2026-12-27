"""Tests for the device log capture of Tools~/unity/run-device-tests.sh (#419).

The stub adb of test_android_device.py gets a logcat ring: every log dump first "logs" three new lines, then answers
with at most the newest RING lines (fewer than the run logs in all, like the 16M buffer against a full suite),
filtered by -t <epoch time> (inclusive) when given. Two consecutive lines share each timestamp, so the inclusive
-t repeats lines the previous poll already wrote. The kept device log must hold every line exactly once.

NoSerialDeviceLogTests runs the script without --serial, with a stub Unity that holds the run until the device log
was polled (#1220).
"""
import os
import pathlib
import re
import select
import signal
import subprocess
import time
import unittest

import test_android_device as dev

RING = 4

LOGCAT = r"""
ring_poll() {  # $1: the -t time, or empty
  local k i ts
  k="$(cat "$FAKE_WSL.ring.count" 2>/dev/null || echo 0)"
  for i in 1 2 3; do
    k=$((k + 1))
    ts="$((1700000000 + k / 2)).000"
    printf '%s  4242  4243 I Fake    : line %d\n' "$ts" "$k" >> "$FAKE_WSL.ring.all"
  done
  echo "$k" > "$FAKE_WSL.ring.count"
  printf -- '--------- beginning of main\n'
  tail -n RING_SIZE "$FAKE_WSL.ring.all" | awk -v since="$1" 'since == "" || $1 + 0 >= since + 0'
}
case "$*" in
  'logcat -d -v epoch -b main -b system -b crash -b events'|'logcat -v epoch -b main -b system -b crash -b events -t '*)
    echo "$$" >> "$FAKE_WSL.logcat.pids"
    # A poll on a hung device: the call is still running when the test interrupts the script.
    if [ "${FAKE_LOGCAT_HANG:-0}" = 1 ]; then exec sleep 60; fi
    if [ "${FAKE_LOGCAT_FAIL:-0}" = 1 ]; then exit 1; fi
    # Android 6: no -v epoch; without the shell protocol the error arrives on stdout with exit 0.
    if [ "${FAKE_LOGCAT_OLD:-0}" = 1 ]; then echo "Invalid parameter epoch to -v"; exit 0; fi
    since=""
    case "$*" in *' -t '*) since="${*##* }" ;; esac
    ring_poll "$since"
    exit 0 ;;
  'logcat -d -b main -b system -b crash -b events') echo "fallback dump line"; exit 0 ;;
esac
""".replace("RING_SIZE", str(RING))

MAIN_CASE = '\ncase "$*" in\n  get-state)'
assert dev.ADB.count(MAIN_CASE) == 1
ADB = dev.ADB.replace(MAIN_CASE, "\n" + LOGCAT + MAIN_CASE)


class DeviceLogCaptureTests(dev.DeviceRunLivenessTests):
    def setUp(self):
        super().setUp()
        adb = self.root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" / "platform-tools" / "adb"
        self.write_exe(adb, ADB)

    def devlog(self):
        [path] = (self.root / "cache" / "turbohttp").glob("logcat-Android-*.txt")
        return path

    def log_polls(self):
        return [c for c in self.calls("adb") if c.startswith("logcat ") and "-v epoch" in c]

    def test_device_log_covers_the_whole_run_beyond_the_ring_buffer(self):
        self.plan("gone live live live live live finish gone*")
        result = self.run_device()
        self.assert_pulled(result)
        polls = self.log_polls()
        self.assertGreaterEqual(len(polls), 4, polls)
        self.assertNotIn("-t", polls[0].split(), "the first poll takes everything since the logcat -c")
        self.assertTrue(all(p.split()[-2] == "-t" for p in polls[1:]), polls)
        logged = int(pathlib.Path(f"{self.state}.ring.count").read_text())
        self.assertGreater(logged, RING, "the run logged more than the ring holds")
        lines = self.devlog().read_text().splitlines()
        self.assertEqual([int(re.search(r"line (\d+)$", l).group(1)) for l in lines], list(range(1, logged + 1)),
                         "every line once, in order, none lost to the ring")
        self.assertIn(f"run-device-tests: device log {self.devlog()}", result.stdout)
        self.assertNotIn("logcat -d -b main -b system -b crash -b events", self.calls("adb"),
                         "the end-of-run dump is only the fallback")

    def test_no_log_process_outlives_the_run(self):
        self.plan("gone live live finish gone*")
        result = self.run_device()
        self.assert_pulled(result)
        pids = [int(p) for p in pathlib.Path(f"{self.state}.logcat.pids").read_text().split()]
        self.assertTrue(pids)
        for pid in pids:
            with self.assertRaises(ProcessLookupError, msg=f"logcat call {pid} still runs"):
                os.kill(pid, 0)
        # Every log call is a bounded dump (-d, or -t which implies it), never a stream that needs stopping.
        for call in (c for c in self.calls("adb") if c.startswith("logcat ")):
            words = call.split()
            self.assertTrue("-d" in words or "-t" in words or "-c" in words or "-G" in words, call)

    def test_dead_player_keeps_the_polled_log(self):
        self.plan("gone live live gone*")
        result = self.run_device()
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("is not running", result.stdout)
        self.assertIn("line 1", self.devlog().read_text())

    def assert_fallback_dump(self, **env):
        self.plan("gone live finish gone*")
        result = self.run_device(**env)
        self.assert_pulled(result)
        self.assertIn("logcat -d -b main -b system -b crash -b events", self.calls("adb"))
        self.assertEqual(self.devlog().read_text().strip(), "fallback dump line")

    def test_end_of_run_dump_is_the_fallback_when_no_poll_answers(self):
        self.assert_fallback_dump(FAKE_LOGCAT_FAIL="1")


UNITY = r"""#!/usr/bin/env bash
log=""; xml=""
while [ $# -gt 0 ]; do
  case "$1" in -logFile) log="$2"; shift ;; -testResults) xml="$2"; shift ;; esac
  shift
done
[ "${FAKE_UNITY_NO_LOG:-0}" = 1 ] || echo "fake unity log" > "$log"
touch "$FAKE_WSL.unity.up"
# Holds the run until the script has polled FAKE_UNITY_HOLD_LINES lines of the device log (30 s at most).
lines=0
for ((i = 0; i < 600; i++)); do
  lines="$(cat "$FAKE_WSL.ring.count" 2>/dev/null)"
  if [ "${lines:-0}" -ge "${FAKE_UNITY_HOLD_LINES:-12}" ]; then break; fi
  sleep 0.05
done
echo "${lines:-0}" > "$FAKE_WSL.unity.held"
[ "${FAKE_UNITY_NO_RESULTS:-0}" = 1 ] || cat > "$xml" <<'XML'
<test-run total="1" passed="1" failed="0" skipped="0" inconclusive="0" duration="0.1">
  <test-case name="T" fullname="Fake.T" result="Passed" />
</test-run>
XML
"""


def session_pids(sid):
    pids = []
    for pid in subprocess.run(["ps", "-A", "-o", "pid="], capture_output=True, text=True).stdout.split():
        try:
            if os.getsid(int(pid)) == sid:
                pids.append(int(pid))
        except OSError:
            pass
    return pids


def hang_report(proc, what, adb_calls, linger, out=None):
    """What a run that did not end looked like, taken before its processes are killed. Without out, the output is
    read after the kill (#1977)."""
    status = proc.poll()
    pids = session_pids(proc.pid)
    ps = ["ps", "-ww", "-o", "pid,ppid,pgid,stat,wchan,etime,args", "-p", ",".join(map(str, pids))]
    processes = subprocess.run(ps, capture_output=True, text=True).stdout.rstrip() if pids else "none"
    if out is None:
        out = NoSerialDeviceLogTests.kill_session(proc, linger)
    omitted = max(0, len(adb_calls) - 200)
    return "\n".join([
        what,
        "the script is still running" if status is None else f"the script exited with {status}",
        "processes left in its session:", processes,
        f"adb calls ({omitted} earlier ones omitted):" if omitted else "adb calls:", *adb_calls[omitted:],
        "output:", out])


class NoSerialDeviceLogTests(dev.DeviceRunLivenessTests):
    def setUp(self):
        super().setUp()
        editor = self.root / "Editor"
        self.write_exe(editor / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" / "platform-tools" / "adb", ADB)
        self.write_exe(editor / "Unity", UNITY)
        self.write_exe(self.root / "bin" / "rsync", "#!/usr/bin/env bash\nexit 0\n")
        proj = self.root / "proj"
        (proj / "ProjectSettings").mkdir(parents=True)
        (proj / "Packages").mkdir()
        (proj / "ProjectSettings" / "ProjectSettings.asset").write_text("PlayerSettings:\n  scriptingDefineSymbols: {}\n")
        (proj / "Packages" / "manifest.json").write_text("{}")
        self.env.update(UNITY_DEVICE_TEST_PROJECT=str(proj), UNITY_DEVICE_PACKAGE_COPY=str(self.root / "pkg"),
                        PATH=f"{self.root / 'bin'}{os.pathsep}{os.environ['PATH']}")

    devlog = DeviceLogCaptureTests.devlog
    log_polls = DeviceLogCaptureTests.log_polls

    def start(self, **env):
        """Starts the script without --serial in a session of its own. Returns it and the read end of a pipe whose
        write end every process of the run inherits: end of file there means none of them is left."""
        alive, inherited = os.pipe()
        self.addCleanup(os.close, alive)
        try:
            proc = subprocess.Popen(
                ["bash", str(dev.UNITY_DIR / "run-device-tests.sh"), "--filter", "Fake"], env=dict(self.env, **env),
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, start_new_session=True,
                pass_fds=(inherited,),
                # A runner started as a background job ignores SIGINT, and bash cannot trap an ignored signal.
                preexec_fn=lambda: signal.signal(signal.SIGINT, signal.SIG_DFL))
        finally:
            os.close(inherited)
        self.addCleanup(self.kill_session, proc)
        return proc, alive

    @staticmethod
    def kill_session(proc, linger=10):
        """Kills what is left of the run and returns the output not yet read."""
        # Only after a failure is anything left; the script's session holds it, whatever its process group.
        for pid in session_pids(proc.pid):
            try:
                os.kill(pid, signal.SIGKILL)
            except OSError:
                pass
        try:
            return proc.communicate(timeout=linger)[0] or ""
        except subprocess.TimeoutExpired as held:
            # A process that left the session holds the output open: keep what was read and stop waiting.
            proc.stdout.close()
            proc.wait()
            return (held.output or b"").decode(errors="replace")

    def finish(self, proc, alive, timeout=60, linger=10):
        """The run's output once the script and every process it started are gone; a failure reports what is left."""
        try:
            out, _ = proc.communicate(timeout=timeout)
        except subprocess.TimeoutExpired:
            self.fail(hang_report(proc, f"the run did not end in {timeout} s", self.calls("adb"), linger))
        ready, _, _ = select.select([alive], [], [], linger)
        if not (ready and os.read(alive, 1) == b""):
            self.fail(hang_report(proc, "a process of the run is still alive", self.calls("adb"), linger, out))
        return out

    def wait_until(self, proc, what, reached):
        deadline = time.monotonic() + 60
        while not reached():
            self.assertIsNone(proc.poll(), "the script ended early")
            self.assertLess(time.monotonic(), deadline, f"never {what}")
            time.sleep(0.01)

    def assert_log_covers_the_run(self):
        held = int(pathlib.Path(f"{self.state}.unity.held").read_text())
        self.assertGreater(held, RING, "the device log was not polled while Unity held the run")
        logged = int(pathlib.Path(f"{self.state}.ring.count").read_text())
        lines = self.devlog().read_text().splitlines()
        self.assertEqual([int(re.search(r"line (\d+)$", l).group(1)) for l in lines], list(range(1, logged + 1)),
                         "every line once, in order, none lost to the ring")
        self.assertEqual([p for p in self.log_polls() if "-t" not in p.split()], self.log_polls()[:1],
                         "the polls after Unity go on where the poll loop stopped")

    def test_results_over_the_player_connection_keep_the_device_log(self):
        self.plan("gone*")
        proc, alive = self.start()
        out = self.finish(proc, alive)
        self.assertEqual(proc.returncode, 0, out)
        self.assertIn("run-tests: total=1 passed=1", out)
        self.assertNotIn("waiting for the device-side result file", out)
        self.assertIn(f"run-device-tests: device log {self.devlog()}", out)
        self.assert_log_covers_the_run()

    def test_device_side_wait_keeps_what_was_polled_while_unity_held_the_run(self):
        self.plan("gone live finish gone*")
        proc, alive = self.start(FAKE_UNITY_NO_RESULTS="1")
        out = self.finish(proc, alive)
        self.assertEqual(proc.returncode, 0, out)
        self.assertIn("waiting for the device-side result file", out)
        self.assert_log_covers_the_run()

    def interrupt(self, what, reached, **env):
        self.plan("gone*")
        proc, alive = self.start(FAKE_UNITY_HOLD_LINES="1000000", **env)
        self.wait_until(proc, what, lambda: pathlib.Path(f"{self.state}.unity.up").exists() and reached())
        os.killpg(proc.pid, signal.SIGINT)  # the terminal's Ctrl-C: the script and Unity, not the poll loop
        out = self.finish(proc, alive)
        self.assertEqual(proc.returncode, 130, out)
        return out

    def test_ctrl_c_during_a_poll_leaves_no_process(self):
        self.interrupt("a poll in flight", pathlib.Path(f"{self.state}.logcat.pids").exists, FAKE_LOGCAT_HANG="1")

    def test_ctrl_c_between_polls_leaves_no_process_and_keeps_the_log(self):
        logs = self.root / "cache" / "turbohttp"
        out = self.interrupt("a poll written", lambda: any(p.stat().st_size for p in logs.glob("logcat-Android-*.txt")),
                             device_poll_s="60")
        self.assertIn(f"run-device-tests: device log {self.devlog()}", out)

    def test_killed_script_leaves_no_poll_loop_behind(self):
        # SIGKILL runs no trap: the loop, in a process group of its own, has to notice that the script is gone.
        self.plan("gone*")
        proc, alive = self.start(FAKE_UNITY_HOLD_LINES="1000000", device_poll_s="60")
        self.wait_until(proc, "polled", pathlib.Path(f"{self.state}.ring.count").exists)
        os.killpg(proc.pid, signal.SIGKILL)
        self.finish(proc, alive)

    def test_unity_that_does_not_start_leaves_no_process(self):
        self.plan("gone*")
        proc, alive = self.start(FAKE_UNITY_NO_LOG="1", FAKE_UNITY_HOLD_LINES="3", device_poll_s="60")
        out = self.finish(proc, alive)
        self.assertEqual(proc.returncode, 2, out)
        self.assertIn("Unity did not start", out)


# The inherited liveness tests already run in test_android_device.py.
for _name in [n for n in dir(dev.DeviceRunLivenessTests) if n.startswith("test_")]:
    setattr(DeviceLogCaptureTests, _name, None)
    setattr(NoSerialDeviceLogTests, _name, None)

if __name__ == "__main__":
    unittest.main()
