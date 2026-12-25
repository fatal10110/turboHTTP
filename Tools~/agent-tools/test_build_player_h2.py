"""Tests for build-player.sh's handling of the HTTP/2 row server (#1914): a server the player cannot reach is a setup
error before the player starts, and a failed row shows the server's connection lines. The fakes of
test_android_player_run.py, with a fake server (a stand-in for Tools~/h2-interop/run.sh) or a socket that never
answers.
"""
import pathlib
import shutil
import socket
import subprocess
import unittest

import test_android_player_run as player

REAL_CURL = shutil.which("curl")

# Writes its log, and for a build a Mono player that records its start and logs a passing smoke.
UNITY = r"""#!/usr/bin/env bash
log=""; out=""
while [ $# -gt 0 ]; do
  case "$1" in -logFile) log="$2"; shift ;; -smokeOutput) out="$2"; shift ;; esac
  shift
done
[ -z "$log" ] || echo "fake unity log" > "$log"
[ -n "$out" ] || exit 0
dir="${out%/*}"
mkdir -p "$dir/TurboHttpSmoke_Data/Managed"
for asm in Core Transport WebSocket.Transport Unity.WebSocket Complete JSON Retry Auth; do
  : > "$dir/TurboHttpSmoke_Data/Managed/TurboHTTP.$asm.dll"
done
cat > "$out" <<'PLAYER'
#!/usr/bin/env bash
echo "$*" >> "$FAKE_WSL.player.calls"
log=""
while [ $# -gt 0 ]; do
  [ "$1" != -logFile ] || log="$2"
  shift
done
cp "$FAKE_WSL.logcat" "$log"
PLAYER
chmod +x "$out"
"""

# What run.sh --serve prints, with two connections a client never completed.
SERVER = r"""#!/usr/bin/env bash
echo 'h2-server: 10:00:00.000Z connection 1 accepted from 127.0.0.1:50000'
echo 'h2-server: 10:00:00.010Z connection 1 closed before a ClientHello arrived (0 bytes received)'
echo 'TURBOHTTP_H2_ROWS_URL=https://127.0.0.1:8443'
echo "TURBOHTTP_H2_ROWS_ROOT=$FAKE_H2_ROOT"
echo 'serving until SIGINT (Ctrl+C) or SIGTERM'
PATH=/usr/bin:/bin exec sleep 600
"""

H2_FAIL = ["TURBOHTTP_SMOKE ROW h2-download-bouncycastle FAIL #1210 UHttpException: TLS handshake timed out after "
           "30000 ms.", "TURBOHTTP_SMOKE FAIL rows=h2-download-bouncycastle bc=present"]


class BuildPlayerH2ServerTests(unittest.TestCase):
    setUp_base = player.AndroidPlayerRunTests.setUp_base
    tearDown = player.AndroidPlayerRunTests.tearDown
    write_exe = staticmethod(player.AndroidPlayerRunTests.write_exe)
    plan = player.AndroidPlayerRunTests.plan
    calls = player.AndroidPlayerRunTests.calls
    run_script = player.AndroidPlayerRunTests.run_script
    logcat = player.AndroidPlayerRunTests.logcat
    run_apk = player.AndroidPlayerRunTests.run_apk
    h2_server = player.AndroidPlayerRunTests.h2_server

    def setUp(self):
        player.AndroidPlayerRunTests.setUp(self)
        self.logcat(player.PASS_LOG[:2] + ["TURBOHTTP_SMOKE ROW tls-sslstream PASS #141 status=200"]
                    + player.h2_log("sslstream") + player.PASS_LOG[3:])

    def assert_setup_error(self, result):
        out = result.stdout + result.stderr
        self.assertEqual(result.returncode, 2, out)
        self.assertIn(f"setup error: the HTTP/2 row server does not answer at {player.H2_URL}", result.stderr)
        self.assertNotIn("TURBOHTTP_SMOKE ROW", out, "no row is reported")

    def test_an_unreachable_server_is_a_setup_error_before_the_app_starts(self):
        result = self.run_apk("--network", FAKE_H2_DOWN="1", **self.h2_server(root=False))
        self.assert_setup_error(result)
        # From WSL it is Windows's curl that asks: the path adb reverse and a Windows player take.
        calls = self.calls("curl")
        self.assertEqual(len(calls), 3, calls)
        self.assertIn(f"{player.H2_URL}/small.txt", calls[0])
        self.assertIn("curl.exe exit 28: curl: (28) Operation timed out", result.stderr)
        self.assertFalse([c for c in self.calls("adb") if "am start" in c or c.startswith("reverse")])
        self.assertIn("'h2-server:' connection lines", result.stderr)

    @unittest.skipIf(REAL_CURL is None, "no curl")
    def test_a_server_that_accepts_and_never_answers_is_a_setup_error(self):
        # A port forwarder that takes the connection and passes nothing on (#1914), with the real curl.
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen(8)
            url = f"https://127.0.0.1:{listener.getsockname()[1]}"
            self.write_exe(self.root / "bin" / "curl.exe", f'#!/usr/bin/env bash\nexec {REAL_CURL} "$@"\n')
            result = self.run_apk("--network", TURBOHTTP_H2_PROBE_S="1", **self.h2_server(url=url, root=False))
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn(f"does not answer at {url} (curl.exe exit 28:", result.stderr)
        self.assertFalse([c for c in self.calls("adb") if "am start" in c])

    def test_a_server_that_answers_lets_the_app_start(self):
        result = self.run_apk("--network", **self.h2_server(root=False))
        out = result.stdout + result.stderr
        self.assertEqual(result.returncode, 0, out)
        self.assertIn("the HTTP/2 row server answers curl.exe", out)
        self.assertEqual(len(self.calls("curl")), 1)

    def test_a_url_the_device_connects_to_itself_is_not_asked_from_the_host(self):
        result = self.run_apk("--network", FAKE_H2_DOWN="1",
                              **self.h2_server(url="https://h2.example.test", root=False))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.calls("curl"), [])

    def run_windows(self, **env):
        self.write_exe(self.unity, UNITY)
        (self.unity.parent / "Data" / "PlaybackEngines" / "windowsstandalonesupport" / "Variations" /
         "win64_player_nondevelopment_mono").mkdir(parents=True)
        work = self.root / "smoke"
        proj = work / "testproj"
        (proj / "ProjectSettings").mkdir(parents=True)
        (proj / "Packages").mkdir()
        (proj / "ProjectSettings" / "ProjectSettings.asset").write_text("PlayerSettings:\n  scriptingDefineSymbols: {}\n")
        (proj / "Packages" / "manifest.json").write_text("{}")
        return self.run_script("build-player.sh", "--target", "win64-mono", "--network", UNITY_SMOKE_DIR=str(work),
                               **env)

    def test_a_windows_player_is_not_started_against_an_unreachable_server(self):
        result = self.run_windows(FAKE_H2_DOWN="1", **self.h2_server(root=False))
        self.assert_setup_error(result)
        self.assertEqual(self.calls("player"), [])

    def test_a_windows_player_starts_when_the_server_answers(self):
        result = self.run_windows(**self.h2_server(root=False))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(len(self.calls("player")), 1)

    def started_server_run(self):
        """build-player.sh in a copy of the tools whose run.sh is the fake server; the app's log is self.logcat."""
        tools = self.root / "repo" / "Tools~"
        for name in ("unity/build-player.sh", "unity/wsl-interop.sh", "unity/android-adb.sh", "ci/unity-version"):
            (tools / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(player.REPO / "Tools~" / name, tools / name)
        self.write_exe(tools / "h2-interop" / "run.sh", SERVER)
        self.write_exe(self.root / "bin" / "dotnet", "#!/usr/bin/env bash\n")
        root = self.root / "h2-root.der"
        root.write_bytes(player.H2_ROOT_DER)
        return subprocess.run(
            ["bash", str(tools / "unity" / "build-player.sh"), "--target", "android-il2cpp", "--apk", str(self.apk),
             "--bouncycastle", "--network"], env=dict(self.env, FAKE_H2_ROOT=str(root), TMPDIR=str(self.root)),
            capture_output=True, text=True, timeout=120)

    def test_a_failed_h2_row_shows_the_servers_connection_lines_and_keeps_its_log(self):
        self.logcat(H2_FAIL)
        result = self.started_server_run()
        out = result.stdout + result.stderr
        self.assertEqual(result.returncode, 1, out)
        self.assertIn("  h2-server: 10:00:00.010Z connection 1 closed before a ClientHello arrived (0 bytes received)",
                      result.stdout)
        kept = list(self.apk.parent.glob("logcat-*-h2-server.log"))
        self.assertEqual(len(kept), 1, out)
        self.assertIn("connection 1 accepted", kept[0].read_text())

    def test_passing_h2_rows_print_no_server_lines(self):
        self.logcat([player.PASS_LOG[0], "TURBOHTTP_SMOKE ROW tls-sslstream PASS #141 status=200",
                     "TURBOHTTP_SMOKE ROW tls-bouncycastle PASS #258 status=200"] + player.h2_log("bouncycastle")
                    + ["TURBOHTTP_SMOKE PASS rows=7 bc=present"])
        result = self.started_server_run()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertNotIn("h2-server:", result.stdout)


if __name__ == "__main__":
    unittest.main()
