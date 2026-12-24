"""Tests for the device log of Tools~/unity/run-device-tests.sh on a logcat without -v epoch (before Android 7, #1817).

The stub adb of test_android_devlog.py gets a threadtime ring: every "logcat -d -v threadtime" first logs three new
lines, then answers with the oldest line of the run (a buffer that never wraps, as events) and the newest RING lines.
Lines come in identical pairs that straddle the dumps, and their stamps run over a new day and a new year. The kept
device log must hold every logged line exactly as often as it was logged.

  FAKE_THREADTIME=stall  one heartbeat, then other lines 30 s apart: the heartbeats stopped while the log goes on
  FAKE_THREADTIME=fail   every threadtime dump fails
  FAKE_MARKERS_FIRST=1   the first epoch poll of a logcat with -v epoch answers with a buffer marker alone
"""
import pathlib
import unittest

import test_android_device as dev
import test_android_devlog as devlog_tests
import test_android_suspend as suspend

THREADTIME = r"""
tt_line() {  # $1: the line's number
  local t s day=12-31 p=$((($1 + 1) / 2))
  if [ "${FAKE_THREADTIME:-}" = stall ]; then
    s=$((23 * 3600 + 59 * 60 + 30 * ($1 - 1)))
    if [ "$s" -ge 86400 ]; then s=$((s - 86400)); day=01-01; fi
    t="$(printf '%s %02d:%02d:%02d.000' "$day" $((s / 3600)) $((s / 60 % 60)) $((s % 60)))"
    if [ "$1" = 1 ]; then
      echo "$t  4242  4243 I Unity   : TURBOHTTP_DEVICE_HEARTBEAT n=1 up_s=15 tick_max_ms=1002 pool_ms=1 main_ms=17 test=Fake.Suite.Stuck"
      return 0
    fi
    echo "$t  4242  4243 I Fake    : line $1"
    return 0
  fi
  case "$p" in
    1) t="12-30 23:59:59.900" ;;
    2) t="12-31 00:00:00.100" ;;
    3) t="12-31 23:59:59.900" ;;
    *) t="$(printf '01-01 00:00:%02d.000' "$p")" ;;
  esac
  echo "$t  4242  4243 I Fake    : pair $p"
}
case "$*" in
  'logcat -d -v epoch -b main -b system -b crash -b events')
    if [ "${FAKE_MARKERS_FIRST:-0}" = 1 ] && [ ! -f "$FAKE_WSL.markers" ]; then
      touch "$FAKE_WSL.markers"; echo '--------- beginning of main'; exit 0
    fi ;;
  'logcat -d -v threadtime -b main -b system -b crash -b events')
    if [ "${FAKE_THREADTIME:-}" = fail ]; then exit 1; fi
    k="$(cat "$FAKE_WSL.ring.count" 2>/dev/null || echo 0)"
    for i in 1 2 3; do k=$((k + 1)); tt_line "$k" >> "$FAKE_WSL.ring.all"; done
    echo "$k" > "$FAKE_WSL.ring.count"
    echo '--------- beginning of events'
    head -n 1 "$FAKE_WSL.ring.all"
    echo '--------- beginning of main'
    tail -n +2 "$FAKE_WSL.ring.all" | tail -n RING_SIZE
    exit 0 ;;
esac
""".replace("RING_SIZE", str(devlog_tests.RING))

# Before the stub's other logcat answers: the marker-only reply takes the first epoch poll.
ADB = devlog_tests.ADB.replace("\n" + devlog_tests.LOGCAT, "\n" + THREADTIME + devlog_tests.LOGCAT)
assert ADB != devlog_tests.ADB

OLD = dict(FAKE_SDK="23", FAKE_LOGCAT_OLD="1")
FALLBACK = "logcat -d -b main -b system -b crash -b events"


def threadtime_polls(test):
    return [c for c in test.calls("adb") if c.startswith("logcat ") and "-v threadtime" in c]


def assert_every_line_once(test):
    logged = pathlib.Path(f"{test.state}.ring.all").read_text().splitlines()
    test.assertGreater(len(logged), devlog_tests.RING + 1, "the run logged more than a dump holds")
    test.assertLess(len(set(logged)), len(logged), "the log has identical lines")
    test.assertEqual(test.devlog().read_text().splitlines(), logged,
                     "every line as often as logged, in order, none lost to the ring")


class ThreadtimeLogTests(dev.DeviceRunLivenessTests):
    def setUp(self):
        super().setUp()
        adb = self.root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" / "platform-tools" / "adb"
        self.write_exe(adb, ADB)

    devlog = devlog_tests.DeviceLogCaptureTests.devlog
    log_polls = devlog_tests.DeviceLogCaptureTests.log_polls

    def test_the_log_grows_during_the_wait_without_repeated_lines(self):
        self.plan("gone live live live live live finish gone*")
        result = self.run_device(**OLD)
        self.assert_pulled(result)
        self.assertGreaterEqual(len(threadtime_polls(self)), 4)
        self.assertEqual(len(self.log_polls()), 1, "one epoch poll finds the old logcat")
        assert_every_line_once(self)
        stamps = [line[:5] for line in self.devlog().read_text().splitlines()]
        self.assertEqual(sorted(set(stamps)), ["01-01", "12-30", "12-31"], "over a new day and a new year")
        self.assertNotIn(FALLBACK, self.calls("adb"), "the end-of-run dump is only the fallback")

    def test_a_stalled_heartbeat_is_flagged_and_the_evidence_file_is_written(self):
        self.plan("gone live live live live live live finish gone*")
        result = self.run_device(FAKE_THREADTIME="stall", **OLD)
        self.assert_pulled(result)
        [evidence] = (self.root / "cache" / "turbohttp").glob("stall-Android-*.txt")
        self.assertIn("# stall suspected (silent)", evidence.read_text())
        self.assertIn(f"run-device-tests: stall suspected (silent); host load, threads and native dump in {evidence}",
                      result.stdout)

    def test_end_of_run_dump_is_the_fallback_when_no_threadtime_poll_answers(self):
        self.plan("gone live finish gone*")
        result = self.run_device(FAKE_THREADTIME="fail", **OLD)
        self.assert_pulled(result)
        self.assertIn(FALLBACK, self.calls("adb"))
        self.assertEqual(self.devlog().read_text().strip(), "fallback dump line")

    def test_a_reply_of_markers_alone_does_not_give_up_the_epoch_polls(self):
        self.plan("gone live live live finish gone*")
        result = self.run_device(FAKE_MARKERS_FIRST="1")
        self.assert_pulled(result)
        self.assertEqual(threadtime_polls(self), [])
        self.assertIn("line 1", self.devlog().read_text())


class ThreadtimeNoSerialTests(devlog_tests.NoSerialDeviceLogTests):
    """Without --serial: the background loop polls while Unity holds the run, and the wait goes on in its mode."""

    def setUp(self):
        super().setUp()
        adb = self.root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" / "platform-tools" / "adb"
        self.write_exe(adb, ADB)

    def test_an_old_logcat_is_polled_while_unity_holds_the_run_and_after(self):
        self.plan("gone live finish gone*")
        proc, alive = self.start(FAKE_UNITY_NO_RESULTS="1", **OLD)
        out = self.finish(proc, alive)
        self.assertEqual(proc.returncode, 0, out)
        self.assertGreater(int(pathlib.Path(f"{self.state}.unity.held").read_text()), devlog_tests.RING + 1,
                           "the device log was not polled while Unity held the run")
        assert_every_line_once(self)
        self.assertEqual(len(self.log_polls()), 1, "the wait goes on with threadtime polls")


class ThreadtimeSuspendTests(suspend.SuspendCycleTests):
    """--suspend-cycles finds the player's lines in the polled device log before Android 7 too."""

    def setUp(self):
        super().setUp()
        # The fake player's log, restamped as threadtime.
        poll = r"""
case "$*" in
  'logcat -d -v threadtime '*) sed 's/^[0-9]*\.000 /11-08 20:30:05.000 /' "$FAKE_WSL.log" 2>/dev/null; exit 0 ;;
esac
"""
        adb = self.root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" / "platform-tools" / "adb"
        self.write_exe(adb, suspend.ADB.replace("\n" + suspend.PLAYER, "\n" + poll + suspend.PLAYER))

    def test_the_cycles_are_driven_from_the_polled_log(self):
        result, out = self.run_suspend(FAKE_LOGCAT_OLD="1", FAKE_SDK="23")
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("2 of 2 cycles froze", out)
        # The two Unity dumps are the launch check and the summary after the wait: the driver took none.
        self.assertEqual(self.calls("adb").count("logcat -d -s Unity:V"), 2)


# The inherited tests already run in their own files.
for _case, _base in ((ThreadtimeLogTests, dev.DeviceRunLivenessTests),
                     (ThreadtimeNoSerialTests, devlog_tests.NoSerialDeviceLogTests),
                     (ThreadtimeSuspendTests, suspend.SuspendCycleTests)):
    for _name in [n for n in vars(_base) if n.startswith("test_")]:
        setattr(_case, _name, None)
del _case, _base  # left at module level, they would be loaded as tests again

if __name__ == "__main__":
    unittest.main()
