"""Tests for the bounds of the device-side wait of Tools~/unity/run-device-tests.sh (#1658): a device that stops
answering adb shell, a player that never starts its tests and heartbeats that stop advancing each end the run with
exit 6; a slow run that still advances does not.

The stub adb of test_android_device.py gets the heartbeat lines and a scripted device shell:
  <state>.probe.plan  one word per "adb shell echo" check: ok (default), mute (no output), hang (never returns)
  FAKE_BEATS          what the Unity log holds, one heartbeat state per log poll:
                        advance  a new heartbeat every FAKE_BEAT_EVERY-th poll (default 1), naming a test
                        frozen   the same heartbeat every time, naming a test
                        idle     a new heartbeat every poll with an empty test= (no test started)
                        none     no heartbeat at all
                        died     a heartbeat, then the heartbeat thread's error line
FAKE_LOGCAT_OLD=1 (Android 6) has no epoch polls: the heartbeats are only in the "logcat -d -s Unity:V" dumps.
FAKE_DUMP=advance|empty overrides what those dumps hold.
No test sleeps: a bound of 0 s judges at the first check, so a run that keeps going proves each check saw progress.
"""
import os
import pathlib
import unittest

import test_android_device as dev

BOUNDS = r"""
beat_line() {  # $1: n, $2: the test name
  printf '17000%05d.000  4242  4243 I Unity   : TURBOHTTP_DEVICE_HEARTBEAT n=%d up_s=%d tick_max_ms=1002 ' "$1" "$1" $(($1 * 15))
  printf 'pool_ms=1236 main_ms=%s workers=399/400 io=200/200 min=4/4 pending=n/a threads=52 gc=31 mem_mb=88 test=%s\n' \
    "${FAKE_MAIN_MS:-17}" "$2"
}
beats() {  # $1: the kind (FAKE_BEATS), $2: the counter file
  local k
  k=$(($(cat "$2" 2>/dev/null || echo 0) + 1))
  echo "$k" > "$2"
  case "$1" in
    advance) beat_line $(((k - 1) / ${FAKE_BEAT_EVERY:-1} + 1)) Fake.Suite.Slow ;;
    frozen) beat_line 3 Fake.Suite.Stuck ;;
    idle) beat_line "$k" '' ;;
    none) printf '17000%05d.000  4242  4243 I Unity   : TURBOHTTP_DEVICE_RUN tmp=/cache\n' "$k" ;;
    died)
      beat_line 1 Fake.Suite.Slow
      printf '1700000002.000  4242  4243 I Unity   : TURBOHTTP_DEVICE_HEARTBEAT error=IOException gone\n' ;;
  esac
}
case "$*" in
  'shell echo turbohttp-alive')
    case "$(plan_next probe)" in
      mute) exit 0 ;;
      hang) exec sleep 60 ;;
    esac ;;
  'logcat -d -v epoch -b main -b system -b crash -b events'|'logcat -v epoch -b main -b system -b crash -b events -t '*)
    if [ "${FAKE_LOGCAT_OLD:-0}" = 1 ]; then echo "Invalid parameter epoch to -v"; exit 0; fi
    beats "${FAKE_BEATS:-none}" "$FAKE_WSL.polls"
    exit 0 ;;
  'logcat -d -s Unity:V')
    if [ "${FAKE_DUMP:-}" = empty ]; then exit 0; fi
    echo "--------- beginning of main"
    if [ -f "$FAKE_WSL.foreground" ]; then
      echo "11-08 20:30:05.000 26650 26700 I Unity   : TURBOHTTP_DEVICE_RUN started tests=1"
    fi
    # The dump holds what the polls do, unless FAKE_DUMP says it is ahead of them.
    if [ "${FAKE_DUMP:-}" = advance ]; then beats advance "$FAKE_WSL.dumps"
    elif [ "${FAKE_LOGCAT_OLD:-0}" = 1 ]; then beats "${FAKE_BEATS:-none}" "$FAKE_WSL.dumps"
    elif [ -f "$FAKE_WSL.polls" ]; then
      k="$(cat "$FAKE_WSL.polls")"
      echo $((k - 1)) > "$FAKE_WSL.replay"
      beats "${FAKE_BEATS:-none}" "$FAKE_WSL.replay"
    fi
    exit 0 ;;
esac
""".replace("\r", "")

MAIN_CASE = '\ncase "$*" in\n  get-state)'
assert dev.ADB.count(MAIN_CASE) == 1
ADB = dev.ADB.replace(MAIN_CASE, "\n" + BOUNDS + MAIN_CASE)

STOPPED = 6


class DeviceRunBoundsTests(dev.DeviceRunLivenessTests):
    def setUp(self):
        super().setUp()
        adb = self.root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" / "platform-tools" / "adb"
        self.write_exe(adb, ADB)
        # A run the bounds fail to stop ends with exit 2 after a minute instead of hanging the test.
        self.env["TURBOHTTP_DEVICE_TEST_WAIT_MIN"] = "1"

    def probe_plan(self, words):
        pathlib.Path(f"{self.state}.probe.plan").write_text(words + "\n")

    def probes(self):
        return [c for c in self.calls("adb") if c == "shell echo turbohttp-alive"]

    def assert_stopped(self, result, reason):
        out = result.stdout + result.stderr
        self.assertEqual(result.returncode, STOPPED, out)
        last = [line for line in result.stdout.splitlines() if line.startswith("run-device-tests: ")][-1]
        self.assertEqual(last, f"run-device-tests: run stopped: {reason}; not a test result, rerun it (exit 6)")
        self.assertNotIn("run-tests: total=", out)

    # --- (a) the device stops answering adb shell ---

    def assert_unresponsive(self, result, checks):
        self.assert_stopped(result, f"the device did not answer adb shell on {checks} checks in a row (restart it)")
        self.assertEqual(len(self.probes()), checks)
        # Once silent, the device is asked nothing that would take minutes to fail: only the checks themselves.
        calls = self.calls("adb")
        after = set(calls[calls.index("shell echo turbohttp-alive"):])
        self.assertEqual(after, {"shell echo turbohttp-alive", "devices"})

    def test_device_that_stops_answering_adb_shell_stops_the_run(self):
        self.plan("gone live*")
        self.probe_plan("mute*")
        self.assert_unresponsive(self.run_device(TURBOHTTP_DEVICE_SHELL_CHECKS="3"), 3)

    def test_unanswered_checks_that_are_not_in_a_row_do_not_stop_the_run(self):
        self.plan("gone live live live finish live*")
        self.probe_plan("mute mute ok mute mute ok*")
        result = self.run_device(TURBOHTTP_DEVICE_SHELL_CHECKS="3")
        self.assert_pulled(result)

    def test_a_shell_call_that_never_returns_is_bounded(self):
        self.plan("gone live*")
        self.probe_plan("hang*")
        result = self.run_device(TURBOHTTP_DEVICE_SHELL_CHECKS="2", TURBOHTTP_DEVICE_SHELL_TIMEOUT_S="1")
        self.assert_unresponsive(result, 2)

    def test_a_shell_call_that_never_returns_is_bounded_without_timeout_1(self):
        # Stock macOS has no timeout(1): the script is told "command -v timeout" finds nothing (BASH_ENV).
        hide = self.root / "no-timeout.sh"
        hide.write_text('command() {\n  if [ "$*" = "-v timeout" ]; then echo asked >> "$FAKE_WSL.hidden"; return 1; fi\n'
                        '  builtin command "$@"\n}\n')
        self.plan("gone live*")
        self.probe_plan("hang*")
        result = self.run_device(BASH_ENV=str(hide), TURBOHTTP_DEVICE_SHELL_CHECKS="2",
                                 TURBOHTTP_DEVICE_SHELL_TIMEOUT_S="1")
        self.assert_unresponsive(result, 2)
        self.assertTrue(pathlib.Path(f"{self.state}.hidden").exists(), "the script looked for timeout(1)")

    def test_a_device_silent_during_the_launch_checks_goes_to_the_bound(self):
        # Each launch check of a hung shell takes minutes (adbr retries): one without an answer ends them.
        self.plan("gone fail*")
        self.probe_plan("mute*")
        result = self.run_device(TURBOHTTP_DEVICE_SHELL_CHECKS="3")
        self.assert_stopped(result, "the device did not answer adb shell on 3 checks in a row (restart it)")
        self.assertEqual(len(self.calls("proc")), 6, "the guard's check and one launch check of 5 tries")

    # --- (b) no test started, or no heartbeat advanced ---

    def assert_no_test(self, result, why):
        self.assert_stopped(result, f"no test started within 0 s ({why})")
        self.assertNotIn(f"shell am force-stop {dev.PKG}", self.calls("adb"), "the player is left for a look")
        self.assertIn(f"stop it with adb -s {dev.SERIAL} shell am force-stop {dev.PKG}", result.stdout)

    def test_player_that_never_starts_its_tests_stops_the_run(self):
        # Heartbeats advance, test= stays empty: the process lives and only this bound ends the wait.
        self.plan("gone live*")
        result = self.run_device(FAKE_BEATS="idle", TURBOHTTP_DEVICE_START_WAIT_S="0")
        self.assert_no_test(result, "the heartbeats name no running test")

    def test_player_that_logs_no_heartbeat_stops_the_run(self):
        self.plan("gone live*")
        result = self.run_device(FAKE_BEATS="none", TURBOHTTP_DEVICE_START_WAIT_S="0")
        self.assert_no_test(result, "no heartbeat was logged")

    def test_heartbeats_that_stop_advancing_stop_the_run(self):
        self.plan("gone live*")
        result = self.run_device(FAKE_BEATS="frozen", TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S="0")
        self.assert_stopped(result, "no new heartbeat for 0 s")
        # The first check saw the heartbeat; three more without a new one.
        self.assertEqual(len(self.calls("proc")), 6)

    def test_slow_but_advancing_suite_is_not_cut_off(self):
        # A heartbeat only every third check, with the phone run's blocked-main-thread values.
        self.plan("gone live " + "live " * 12 + "finish live*")
        result = self.run_device(FAKE_BEATS="advance", FAKE_BEAT_EVERY="3", FAKE_MAIN_MS="106000",
                                 TURBOHTTP_DEVICE_START_WAIT_S="0", TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S="0")
        self.assert_pulled(result)
        self.assertGreaterEqual(int(pathlib.Path(f"{self.state}.polls").read_text()), 12)

    def test_android_6_reads_the_heartbeats_from_the_unity_dump(self):
        self.plan("gone live " + "live " * 12 + "finish live*")
        result = self.run_device(FAKE_SDK="23", FAKE_LOGCAT_OLD="1", FAKE_BEATS="advance",
                                 TURBOHTTP_DEVICE_START_WAIT_S="0", TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S="0")
        self.assert_pulled(result)
        self.assertGreaterEqual(int(pathlib.Path(f"{self.state}.dumps").read_text()), 4)

    def test_android_6_stops_on_heartbeats_that_stop_advancing(self):
        self.plan("gone live*")
        result = self.run_device(FAKE_SDK="23", FAKE_LOGCAT_OLD="1", FAKE_BEATS="frozen",
                                 TURBOHTTP_DEVICE_START_WAIT_S="0", TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S="0")
        self.assert_stopped(result, "no new heartbeat for 0 s")

    def test_android_6_stops_on_a_player_that_never_starts_its_tests(self):
        self.plan("gone live*")
        result = self.run_device(FAKE_SDK="23", FAKE_LOGCAT_OLD="1", FAKE_BEATS="idle",
                                 TURBOHTTP_DEVICE_START_WAIT_S="0")
        self.assert_no_test(result, "the heartbeats name no running test")

    def test_a_polled_log_that_fell_behind_is_checked_against_a_fresh_dump(self):
        # A guest clock that stepped back: the polls bring nothing new while the run goes on.
        self.plan("gone live " + "live " * 12 + "finish live*")
        result = self.run_device(FAKE_BEATS="frozen", FAKE_DUMP="advance", TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S="0")
        self.assert_pulled(result)

    def test_an_empty_dump_decides_nothing(self):
        self.plan("gone live live live live live live finish live*")
        result = self.run_device(FAKE_BEATS="frozen", FAKE_DUMP="empty",
                                 FAKE_FOCUS=f"Window{{77 u0 {dev.PKG}/com.unity3d.player.UnityPlayerActivity}}",
                                 TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S="0")
        self.assert_pulled(result)

    def test_a_dead_heartbeat_thread_does_not_stop_the_run(self):
        self.plan("gone live live live live live live finish live*")
        result = self.run_device(FAKE_BEATS="died", TURBOHTTP_DEVICE_START_WAIT_S="0",
                                 TURBOHTTP_DEVICE_HEARTBEAT_WAIT_S="0")
        self.assert_pulled(result)

    def test_a_result_file_written_before_the_stop_is_reported(self):
        self.plan("gone live finish live*")
        result = self.run_device(FAKE_BEATS="idle", TURBOHTTP_DEVICE_START_WAIT_S="0")
        self.assert_pulled(result)
        self.assertNotIn("run stopped", result.stdout)

    def test_a_bound_that_is_not_a_number_is_a_setup_error(self):
        for name, value in (("SHELL_CHECKS", "0"), ("SHELL_TIMEOUT_S", "0"), ("START_WAIT_S", "10m"),
                            ("HEARTBEAT_WAIT_S", "-1"),
                            ("SHELL_CHECKS", "10 5")):
            with self.subTest(name, value=value):
                result = self.run_device(**{f"TURBOHTTP_DEVICE_{name}": value})
                self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                self.assertIn(f"TURBOHTTP_DEVICE_{name} takes a whole number", result.stderr)
                self.assertEqual(self.calls("adb"), [])


# The inherited liveness tests already run in test_android_device.py.
for _name in [n for n in dir(dev.DeviceRunLivenessTests) if n.startswith("test_")]:
    if _name not in DeviceRunBoundsTests.__dict__:
        setattr(DeviceRunBoundsTests, _name, None)

if __name__ == "__main__":
    unittest.main()
