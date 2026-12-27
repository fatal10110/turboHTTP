"""Tests for Tools~/unity/build-linux-test-player.sh (#1524) and the test-project writer it shares with the iOS build.

No Unity here: a stub editor records its arguments, writes the -logFile and builds a fake player where the build hook
would (TURBOHTTP_LINUX_OUT / TURBOHTTP_IOS_OUT). The fake player is a shell script that logs like the real one, so
run-linux-player-tests.sh runs the folder the build produced. cmd.exe, wslpath and rsync are test_wsl_interop.py's.
"""
import json
import os
import pathlib
import shutil
import subprocess
import tempfile
import unittest

from test_wsl_interop import CMD, PRELUDE, RSYNC, WSLPATH

REPO = pathlib.Path(__file__).resolve().parents[1].parent
UNITY_DIR = REPO / "Tools~" / "unity"
NAME = "TurboHttpTests.x86_64"
DATA = "TurboHttpTests_Data"

UNITY = PRELUDE + r"""printf '%s\n' "$*" >> "$FAKE_WSL.unity.calls"
[ "$(plan_next unity)" = ok ] || outage
printf '%s\n' "${WSLENV:-}" > "$FAKE_WSL.wslenv"
printf '%s\n' "${TURBOHTTP_LINUX_BACKEND:-}" > "$FAKE_WSL.backend"
log=""
while [ $# -gt 0 ]; do
  case "$1" in -logFile) log="$2"; shift ;; esac
  shift
done
echo "Build Finished, Result: ${FAKE_BUILD_RESULT:-Success}." > "$log"
if [ -n "${TURBOHTTP_IOS_OUT:-}" ]; then mkdir -p "$TURBOHTTP_IOS_OUT/Unity-iPhone.xcodeproj"; fi
out="${TURBOHTTP_LINUX_OUT:-}"
if [ -n "$out" ] && [ "${FAKE_NO_PLAYER:-0}" != 1 ]; then
  dir="$(dirname "$out")"
  mkdir -p "$dir/TurboHttpTests_Data"
  echo "engine" > "$dir/UnityPlayer.so"
  echo "wait-for-native-debugger=0" > "$dir/TurboHttpTests_Data/boot.config"
  [ "${FAKE_INCREMENTAL_GC:-0}" != 1 ] || echo "gc-max-time-slice=3" >> "$dir/TurboHttpTests_Data/boot.config"
  cat > "$out" <<'PLAYER'
#!/usr/bin/env bash
log=""
while [ $# -gt 0 ]; do case "$1" in -logFile) log="$2"; shift ;; esac; shift; done
results="$log.results.xml"
echo '<test-run failed="0"/>' > "$results"
echo "TURBOHTTP_DEVICE_RUN started tests=1 unity=2022.3.62f3 incrementalGc=False" > "$log"
echo "TURBOHTTP_DEVICE_RUN finished total=1 passed=1 failed=0 skipped=0 path=$results" >> "$log"
PLAYER
  chmod 644 "$out"
fi
exit "${FAKE_UNITY_EXIT:-0}"
"""


class LinuxPlayerBuildTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = pathlib.Path(self.tmp.name)
        self.root = root
        bin_dir = root / "bin"
        for name, body in (("cmd.exe", CMD), ("wslpath", WSLPATH), ("rsync", RSYNC)):
            self.write_exe(bin_dir / name, body)
        self.unity = root / "Editor" / "Unity"
        self.windows_unity = root / "Editor" / "Unity.exe"
        self.write_exe(self.unity, UNITY)
        self.write_exe(self.windows_unity, UNITY)
        engines = root / "Editor" / "Data" / "PlaybackEngines"
        self.linux_module = engines / "LinuxStandaloneSupport"
        for backend in ("mono", "il2cpp"):
            (self.linux_module / "Variations" / f"linux64_player_development_{backend}").mkdir(parents=True)
        (engines / "iOSSupport").mkdir()
        self.state = root / "state"
        self.localappdata = root / "localappdata"
        self.localappdata.mkdir()
        self.proj = self.project(root / "linux-proj")
        self.out = root / "out"
        self.env = dict(os.environ, PATH=f"{bin_dir}{os.pathsep}{os.environ['PATH']}", FAKE_WSL=str(self.state),
                        FAKE_LOCALAPPDATA=str(self.localappdata), wsl_poll_s="0", UNITY_PATH=str(self.unity),
                        XDG_CACHE_HOME=str(root / "cache"), UNITY_LINUX_TEST_PROJECT=str(self.proj),
                        UNITY_LINUX_PACKAGE_COPY=str(root / "pkg"))
        for name in ("TURBOHTTP_LINUX_OUT", "TURBOHTTP_IOS_OUT", "WSLENV"):
            self.env.pop(name, None)

    @staticmethod
    def write_exe(path, body):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(body)
        path.chmod(0o755)

    @staticmethod
    def project(proj, settings="PlayerSettings:\n  scriptingDefineSymbols: {}\n  gcIncremental: 1\n"):
        (proj / "ProjectSettings").mkdir(parents=True, exist_ok=True)
        (proj / "Packages").mkdir(exist_ok=True)
        (proj / "ProjectSettings" / "ProjectSettings.asset").write_text(settings)
        (proj / "Packages" / "manifest.json").write_text("{}")
        return proj

    def build(self, *args, out=True, **env):
        out_args = ["--out", str(self.out)] if out else []
        return subprocess.run(["bash", str(UNITY_DIR / "build-linux-test-player.sh"), *out_args, *args],
                              env=dict(self.env, **env), capture_output=True, text=True, timeout=120)

    def unity_calls(self):
        path = pathlib.Path(f"{self.state}.unity.calls")
        return path.read_text().splitlines() if path.exists() else []

    def settings(self, proj=None):
        return ((proj or self.proj) / "ProjectSettings" / "ProjectSettings.asset").read_text()

    def assert_player_in(self, out):
        self.assertTrue(os.access(out / NAME, os.X_OK), "the player is executable")
        self.assertTrue((out / DATA / "boot.config").is_file())
        self.assertTrue((out / "UnityPlayer.so").is_file())

    def test_one_command_builds_a_player_without_running_it(self):
        result = self.build()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        [call] = self.unity_calls()
        self.assertIn(f"-batchmode -projectPath {self.proj} -runTests -testPlatform StandaloneLinux64 "
                      "-buildTarget Linux64 -logFile ", call)
        self.assertNotIn("-testFilter", call)
        self.assertIn("    Standalone: TURBOHTTP_BOUNCYCASTLE\n", self.settings())
        self.assertNotIn("TURBOHTTP_INTEGRATION_TESTS", self.settings())
        self.assertIn("  gcIncremental: 0\n", self.settings())
        self.assertNotIn("gcIncremental: 1", self.settings())
        manifest = json.loads((self.proj / "Packages" / "manifest.json").read_text())
        self.assertEqual(manifest["dependencies"]["com.turbohttp.complete"], f"file:{self.root / 'pkg'}")
        self.assert_player_in(self.out)
        self.assertFalse((self.root / "cache" / "turbohttp" / "linux-build" / "player").exists())
        self.assertIn(f"run-linux-player-tests.sh '{self.out}'", result.stdout)

    def test_hooks_turn_incremental_gc_off_and_make_the_player_quit(self):
        result = self.build()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        hook = (self.proj / "Assets" / "Editor" / "TurboHttpLinuxTestBuild.cs").read_text()
        for text in ("PlayerSettings.gcIncremental = false;", "ScriptingImplementation.Mono2x",
                     "ManagedStrippingLevel.Disabled", "~(BuildOptions.AutoRunPlayer | BuildOptions.ConnectToHost)",
                     'GetEnvironmentVariable("TURBOHTTP_LINUX_OUT")', "BuildTarget.StandaloneLinux64"):
            self.assertIn(text, hook)
        callback = (self.proj / "Assets" / "DeviceResults" / "TurboHttpDeviceResults.cs").read_text()
        self.assertIn("Application.Quit(", callback)
        self.assertIn("TURBOHTTP_DEVICE_RUN finished", callback)

    @unittest.skipUnless(shutil.which("timeout"), "run-linux-player-tests.sh needs GNU coreutils timeout")
    def test_the_runner_runs_the_built_folder(self):
        result = self.build()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        run = subprocess.run(["bash", str(UNITY_DIR / "run-linux-player-tests.sh"), "--out",
                              str(self.root / "run"), str(self.out)], env=self.env, capture_output=True, text=True,
                             timeout=60)
        self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
        self.assertIn("TURBOHTTP_DEVICE_RUN finished total=1 passed=1 failed=0", run.stdout)

    def test_default_output_folder_and_test_selection(self):
        result = self.build("--filter", "Http2", "--category", "ExternalNetwork", out=False)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assert_player_in(self.root / "cache" / "turbohttp" / "linux-test-player")
        [call] = self.unity_calls()
        self.assertIn("-testFilter Http2 -testCategory ExternalNetwork", call)
        self.assertIn("    Standalone: TURBOHTTP_BOUNCYCASTLE;TURBOHTTP_INTEGRATION_TESTS\n", self.settings())

    def test_backend_reaches_the_build_hook(self):
        for args, backend in (((), "Mono"), (("--backend", "Mono"), "Mono"), (("--backend", "IL2CPP"), "IL2CPP")):
            with self.subTest(args):
                result = self.build(*args)
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual(pathlib.Path(f"{self.state}.backend").read_text().strip(), backend)
        hook = (self.proj / "Assets" / "Editor" / "TurboHttpLinuxTestBuild.cs").read_text()
        for text in ('GetEnvironmentVariable("TURBOHTTP_LINUX_BACKEND") == "IL2CPP"', "ScriptingImplementation.IL2CPP",
                     "ManagedStrippingLevel.High"):
            self.assertIn(text, hook)

    def test_a_project_without_the_gc_key_gets_it(self):
        self.project(self.proj, "PlayerSettings:\n  scriptingDefineSymbols: {}\n")
        result = self.build()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue(self.settings().endswith("  gcIncremental: 0\n"), self.settings())

    def test_a_failed_build_leaves_no_player(self):
        for env, message in (({"FAKE_UNITY_EXIT": "1"}, "player build failed (Unity exit 1"),
                             ({"FAKE_BUILD_RESULT": "Failure"}, "player build failed (Unity exit 0"),
                             ({"FAKE_NO_PLAYER": "1"}, "player build failed (Unity exit 0"),
                             ({"FAKE_INCREMENTAL_GC": "1"}, "the built player has incremental GC on")):
            with self.subTest(env):
                self.write_exe(self.out / NAME, "#!/bin/sh\n")  # an earlier build's player
                result = self.build(**env)
                self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                self.assertIn(message, result.stderr)
                self.assertFalse((self.out / NAME).exists())

    def test_unity_or_module_missing_exits_3(self):
        result = self.build(UNITY_PATH=str(self.root / "nowhere" / "Unity"))
        self.assertEqual(result.returncode, 3, result.stdout + result.stderr)
        self.assertIn("UNITY_UNAVAILABLE", result.stdout)
        for backend in ("il2cpp", "mono"):
            (self.linux_module / "Variations" / f"linux64_player_development_{backend}").rmdir()
            result = self.build("--backend", {"il2cpp": "IL2CPP", "mono": "Mono"}[backend])
            self.assertEqual(result.returncode, 3, result.stdout + result.stderr)
            self.assertIn("UNITY_UNAVAILABLE: Linux Build Support", result.stdout)
        self.assertEqual(self.unity_calls(), [])

    def test_unknown_argument_exits_2(self):
        for args in (("--stripping", "High"), ("--filter",), ("--backend", "Il2cpp"), ("--backend",)):
            result = self.build(*args)
            self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
            self.assertIn("usage:", result.stderr)
        self.assertEqual(self.unity_calls(), [])

    def test_windows_editor_from_wsl_builds_in_the_windows_cache(self):
        cache = self.localappdata / "turbohttp"
        proj = self.project(cache / "linux-testproj")
        env = dict(self.env, UNITY_PATH=str(self.windows_unity))
        del env["UNITY_LINUX_TEST_PROJECT"], env["UNITY_LINUX_PACKAGE_COPY"]
        self.env = env
        result = self.build()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn(f"-projectPath {proj} ", self.unity_calls()[0])
        self.assertIn(str(cache / "linux-build" / "player"), result.stdout)
        self.assertIn("TURBOHTTP_LINUX_OUT:TURBOHTTP_LINUX_BACKEND", pathlib.Path(f"{self.state}.wslenv").read_text())
        self.assert_player_in(self.out)

    def test_wsl_interop_outage_exits_5(self):
        for tool in ("cmd", "unity"):
            with self.subTest(tool):
                pathlib.Path(f"{self.state}.{tool}.plan").write_text("fail*\n")
                self.project(self.localappdata / "turbohttp" / "linux-testproj")
                result = self.build(UNITY_PATH=str(self.windows_unity))
                self.assertEqual(result.returncode, 5, result.stdout + result.stderr)
                self.assertIn("build-linux-test-player: WSL interop unavailable", result.stderr)
                pathlib.Path(f"{self.state}.{tool}.plan").unlink()

    def test_scripts_start_unity_through_the_helper(self):
        for name in ("build-linux-test-player.sh", "test-player-project.sh"):
            text = (UNITY_DIR / name).read_text()
            self.assertIn("wsl_unity_launch ", text, name)
            lines = text.splitlines()
            for i, line in enumerate(lines):
                if line.lstrip().startswith('"$unity" '):
                    self.assertIn("wsl_unity_launch ", lines[i - 1], f"{name}:{i + 1} starts Unity directly")

    def test_ios_build_gets_the_same_project_for_its_own_group(self):
        proj = self.project(self.root / "ios-proj")
        handoff = self.root / "handoff"
        result = subprocess.run(
            ["bash", str(UNITY_DIR / "build-ios-test-player.sh"), "--out", str(handoff / "xcode")],
            env=dict(self.env, UNITY_IOS_TEST_PROJECT=str(proj), UNITY_IOS_PACKAGE_COPY=str(self.root / "ios-pkg")),
            capture_output=True, text=True, timeout=120)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue((handoff / "READY").exists())
        self.assertIn("    iPhone: TURBOHTTP_BOUNCYCASTLE\n", self.settings(proj))
        self.assertIn("  gcIncremental: 1\n", self.settings(proj), "only the Linux player turns incremental GC off")
        self.assertTrue((proj / "Assets" / "Editor" / "TurboHttpIosTestBuild.cs").is_file())
        self.assertFalse((proj / "Assets" / "Editor" / "TurboHttpLinuxTestBuild.cs").exists())
        self.assertTrue((proj / "Assets" / "DeviceResults" / "TurboHttpDeviceResults.cs").is_file())
        self.assertTrue((proj / "Assets" / "DeviceResults" / "TurboHttp.DeviceResults.asmdef").is_file())


if __name__ == "__main__":
    unittest.main()
