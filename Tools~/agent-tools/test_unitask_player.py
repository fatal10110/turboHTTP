"""Tests for --with-unitask of the player runners (#1644): the step they share with run-tests.sh
(Tools~/unity/unitask-project.sh) and its pin gate.

No Unity, device or Mac here. The stub editor of test_linux_player_build.py also writes Packages/packages-lock.json as
Unity would resolve the manifest (FAKE_UNITASK_HASH: another commit than the pin) and the -testResults file; the stub
adb is test_android_device.py's. FAKE_RESULTS is what a player or editor run writes, FAKE_CASE the one test a device run
reports.
"""
import json
import os
import pathlib
import shutil
import subprocess
import sys
import unittest

import test_android_device as dev
import test_linux_player_build as linux
from test_wsl_interop import PRELUDE

REPO = linux.REPO
UNITY_DIR = linux.UNITY_DIR
sys.path.insert(0, str(REPO / "Tools~" / "ci"))
import unitask_pin  # noqa: E402

PACKAGE = unitask_pin.PACKAGE
MARKER = "turbohttp-unitask"


def results(*names):
    cases = "".join(f'<test-case name="t" fullname="{n}" result="Passed" />' for n in names)
    return (f'<test-run total="{len(names)}" passed="{len(names)}" failed="0" skipped="0" inconclusive="0" '
            f'duration="0.1">{cases}</test-run>')


ADAPTER = results(unitask_pin.TEST_NAMESPACE + "UniTaskPlayerLoopTimingTests.T")
OTHER = results("TurboHTTP.Tests.Core.T")

# Resolves the manifest of -projectPath into its lock file and writes the -testResults file, then goes on as
# test_linux_player_build's editor.
RESOLVE = r"""project=""; editor_results=""; prev=""
for a in "$@"; do
  case "$prev" in -projectPath) project="$a" ;; -testResults) editor_results="$a" ;; esac
  prev="$a"
done
if [ -n "$project" ]; then
  python3 - "$project/Packages" <<'PY'
import json, os, sys
packages = sys.argv[1]
value = json.load(open(packages + "/manifest.json")).get("dependencies", {}).get("com.cysharp.unitask")
entry = {}
if value and value.startswith("file:"):
    entry = {"com.cysharp.unitask": {"version": value, "source": "local"}}
elif value:
    commit = os.environ.get("FAKE_UNITASK_HASH") or os.environ["PINNED_SHA"]
    entry = {"com.cysharp.unitask": {"version": value, "source": "git", "hash": commit}}
json.dump({"dependencies": entry}, open(packages + "/packages-lock.json", "w"))
PY
fi
# A build-only editor (no FAKE_RESULTS) runs no test, so it writes none.
if [ -n "$editor_results" ] && [ -n "${FAKE_RESULTS:-}" ]; then printf '%s\n' "$FAKE_RESULTS" > "$editor_results"; fi
if [ -n "${TURBOHTTP_DEVICE_APK:-}" ]; then echo apk > "$TURBOHTTP_DEVICE_APK"; fi
"""


def stub_editor():
    body = linux.UNITY[len(PRELUDE):]
    fixed = "echo '<test-run failed=\"0\"/>' > \"$results\""
    assert body.count(fixed) == 1
    body = body.replace(fixed, "echo \"${FAKE_RESULTS:-<test-run failed=\\\"0\\\"/>}\" > \"$results\"")
    return PRELUDE + RESOLVE + body


class PlayerUniTaskTests(unittest.TestCase):
    """The Linux Mono and iOS player builds, their runners and run-tests.sh."""

    write_exe = staticmethod(linux.LinuxPlayerBuildTests.write_exe)
    project = staticmethod(linux.LinuxPlayerBuildTests.project)
    build = linux.LinuxPlayerBuildTests.build
    unity_calls = linux.LinuxPlayerBuildTests.unity_calls

    def setUp(self):
        linux.LinuxPlayerBuildTests.setUp(self)
        self.write_exe(self.unity, stub_editor())
        self.env["PINNED_SHA"] = unitask_pin.SHA

    def dependency(self, proj):
        return json.loads((proj / "Packages" / "manifest.json").read_text())["dependencies"].get(PACKAGE)

    def run_player(self, fake_results):
        return subprocess.run(["bash", str(UNITY_DIR / "run-linux-player-tests.sh"), "--out",
                               str(self.root / "player-out"), str(self.out)],
                              env=dict(self.env, FAKE_RESULTS=fake_results), capture_output=True, text=True,
                              timeout=120)

    def test_default_build_has_no_unitask_and_removes_a_leftover(self):
        manifest = self.proj / "Packages" / "manifest.json"
        manifest.write_text(json.dumps({"dependencies": {PACKAGE: unitask_pin.manifest_url()}}))
        result = self.build()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIsNone(self.dependency(self.proj))
        self.assertFalse((self.out / MARKER).exists())
        self.assertNotIn("unitask_pin", result.stdout, "no pin gate without the flag")
        run = self.run_player(OTHER)
        self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
        self.assertNotIn("unitask_pin", run.stdout)

    def test_with_unitask_builds_the_pinned_package_and_marks_the_player(self):
        result = self.build("--with-unitask")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.dependency(self.proj), unitask_pin.manifest_url())
        self.assertIn(f"resolved to {unitask_pin.SHA}", result.stdout)
        self.assertEqual((self.out / MARKER).read_text().strip(), unitask_pin.SHA)

    def test_another_unitask_commit_hands_over_no_player(self):
        result = self.build("--with-unitask", FAKE_UNITASK_HASH="0" * 40)
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("com.cysharp.unitask did not resolve to the pinned commit", result.stderr)
        self.assertFalse((self.out / linux.NAME).exists())
        self.assertFalse((self.out / MARKER).exists())

    def test_a_rebuild_without_the_flag_drops_the_mark(self):
        self.assertEqual(self.build("--with-unitask").returncode, 0)
        self.assertEqual(self.build().returncode, 0)
        self.assertFalse((self.out / MARKER).exists())
        self.assertIsNone(self.dependency(self.proj))

    def test_a_marked_player_must_run_a_unitask_adapter_test(self):
        self.assertEqual(self.build("--with-unitask").returncode, 0)
        ran = self.run_player(ADAPTER)
        self.assertEqual(ran.returncode, 0, ran.stdout + ran.stderr)
        self.assertIn("1 of 1 UniTask adapter test(s) ran", ran.stdout)
        none = self.run_player(OTHER)
        self.assertEqual(none.returncode, 4, none.stdout + none.stderr)

    def ios_build(self, proj, *args, **env):
        # Copies only the staged Xcode project, as the handoff rsync would.
        self.write_exe(self.root / "bin" / "rsync", '#!/usr/bin/env bash\n'
                       'case "$*" in *ios-build/xcode/*) mkdir -p "${@: -1}"; cp -R "${@: -2:1}." "${@: -1}" ;; esac\n')
        return subprocess.run(
            ["bash", str(UNITY_DIR / "build-ios-test-player.sh"), "--out", str(self.root / "handoff" / "xcode"), *args],
            env=dict(self.env, UNITY_IOS_TEST_PROJECT=str(proj), UNITY_IOS_PACKAGE_COPY=str(self.root / "ios-pkg"),
                     **env),
            capture_output=True, text=True, timeout=120)

    def test_ios_build_with_unitask_marks_the_xcode_project(self):
        proj = self.project(self.root / "ios-proj")
        result = self.ios_build(proj, "--with-unitask")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.dependency(proj), unitask_pin.manifest_url())
        self.assertEqual((self.root / "handoff" / "xcode" / MARKER).read_text().strip(), unitask_pin.SHA)
        self.assertTrue((self.root / "handoff" / "READY").exists())

    def test_ios_build_with_another_unitask_commit_is_not_handed_over(self):
        result = self.ios_build(self.project(self.root / "ios-proj"), "--with-unitask", FAKE_UNITASK_HASH="0" * 40)
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertFalse((self.root / "handoff" / "READY").exists())

    def run_ios(self, marked, fake_results):
        """run-ios-player.sh on a stub Mac: xcodebuild leaves an app, the simulator launch writes the results."""
        xcode = self.root / "mac" / "xcode"
        (xcode / "Unity-iPhone.xcodeproj").mkdir(parents=True, exist_ok=True)
        if marked:
            (xcode / MARKER).write_text(unitask_pin.SHA + "\n")
        data = self.root / "mac" / "data"
        (data / "Documents").mkdir(parents=True, exist_ok=True)
        self.write_exe(self.root / "bin" / "xcodebuild", '#!/usr/bin/env bash\nwhile [ $# -gt 0 ]; do\n'
                       '  [ "$1" != -derivedDataPath ] || mkdir -p "$2/Build/Products/Release-iphonesimulator/T.app"\n'
                       '  shift\ndone\n')
        self.write_exe(self.root / "bin" / "xcrun", '#!/usr/bin/env bash\ncase "$2" in\n'
                       '  get_app_container) echo "$FAKE_DATA" ;;\n'
                       '  launch) echo "TURBOHTTP_DEVICE_RUN started tests=1"\n'
                       '    printf "%s\\n" "$FAKE_RESULTS" > "$FAKE_DATA/Documents/results.xml" ;;\nesac\n')
        self.write_exe(self.root / "bin" / "lipo", "#!/usr/bin/env bash\necho arm64\n")
        # An absolute path no PATH stub can take; bash lets a function have its name.
        mac = self.root / "mac" / "env.sh"
        mac.write_text("function /usr/libexec/PlistBuddy { echo com.turbohttp.devicetests; }\n")
        return subprocess.run(
            ["bash", str(UNITY_DIR / "run-ios-player.sh"), str(xcode), "--simulator", "0-0-0-0-0"],
            env=dict(self.env, BASH_ENV=str(mac), FAKE_DATA=str(data), FAKE_RESULTS=fake_results),
            capture_output=True, text=True, timeout=120)

    def test_ios_run_of_a_marked_build_must_run_a_unitask_adapter_test(self):
        ran = self.run_ios(True, ADAPTER)
        self.assertEqual(ran.returncode, 0, ran.stdout + ran.stderr)
        self.assertIn("1 of 1 UniTask adapter test(s) ran", ran.stdout)
        none = self.run_ios(True, OTHER)
        self.assertEqual(none.returncode, 1, none.stdout + none.stderr)
        self.assertIn("0 of 0 UniTask adapter test(s) ran", none.stdout)

    def run_tests_sh(self, *args, **env):
        return subprocess.run(
            ["bash", str(UNITY_DIR / "run-tests.sh"), "--platform", "PlayMode", "--filter", "T", *args],
            env=dict(self.env, UNITY_TEST_PROJECT=str(self.proj), UNITY_PACKAGE_COPY=str(self.root / "pkg"),
                     FAKE_RESULTS=ADAPTER, **env),
            capture_output=True, text=True, timeout=120)

    def test_run_tests_keeps_its_gate_through_the_shared_step(self):
        result = self.run_tests_sh("--with-unitask")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.dependency(self.proj), unitask_pin.manifest_url())
        moved = self.run_tests_sh("--with-unitask", FAKE_UNITASK_HASH="0" * 40)
        self.assertEqual(moved.returncode, 2, moved.stdout + moved.stderr)
        self.assertIn("run-tests: com.cysharp.unitask did not resolve to the pinned commit", moved.stderr)
        default = self.run_tests_sh()
        self.assertEqual(default.returncode, 0, default.stdout + default.stderr)
        self.assertIsNone(self.dependency(self.proj))

    def test_local_mode_installs_a_copy_of_the_verified_checkout(self):
        # A repository of its own with a checkout fetch() already verified, so nothing is fetched.
        repo = self.root / "repo"
        for name in ("Tools~/ci/unitask_pin.py", "Tools~/unity/unitask-project.sh"):
            (repo / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(REPO / name, repo / name)
        checkout = repo / ".tools" / "unitask" / unitask_pin.SHA
        (checkout / unitask_pin.PACKAGE_PATH).mkdir(parents=True)
        (checkout / ".turbohttp-verified").write_text("ok\n")
        self.write_exe(self.root / "bin" / "git", '#!/usr/bin/env bash\n'
                       f'if [ "$*" = "rev-parse HEAD" ]; then echo {unitask_pin.SHA}; fi\n')
        script = ('set -euo pipefail; repo="$1"; cache="$2"; topath() { printf "%s\\n" "$1"; }\n'
                  '. "$repo/Tools~/unity/unitask-project.sh"\n'
                  'unitask_install test local "$3/Packages/manifest.json"\n'
                  'printf \'{"dependencies":{"com.cysharp.unitask":{"source":"local","version":"%s"}}}\' '
                  '"$unitask_url" > "$3/Packages/packages-lock.json"\n'
                  'unitask_check_lock test "$3" /dev/null\n')
        cache = self.root / "unitask-cache"
        cache.mkdir()
        result = subprocess.run(["bash", "-c", script, "bash", str(repo), str(cache), str(self.proj)],
                                env=self.env, capture_output=True, text=True, timeout=120)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.dependency(self.proj), f"file:{cache / ('unitask-' + unitask_pin.SHA)}")
        self.assertIn("verified local copy", result.stdout)


class DeviceUniTaskTests(unittest.TestCase):
    """run-device-tests.sh --serial: a stub editor builds the APK, the stub adb runs it."""

    write_exe = staticmethod(dev.DeviceRunLivenessTests.write_exe)
    tearDown = dev.DeviceRunLivenessTests.tearDown
    plan = dev.DeviceRunLivenessTests.plan
    calls = dev.DeviceRunLivenessTests.calls

    def setUp(self):
        dev.DeviceRunLivenessTests.setUp(self)
        editor = self.root / "Editor"
        self.write_exe(editor / "Unity", stub_editor())
        case = '<test-case name="T" fullname="Fake.T" result="Passed" />'
        assert dev.ADB.count(case) == 1 and dev.ADB.count("cat <<'XML'") == 1
        adb = dev.ADB.replace(case, '<test-case name="T" fullname="${FAKE_CASE:-Fake.T}" result="Passed" />')
        self.write_exe(editor / "Data" / "PlaybackEngines" / "AndroidPlayer" / "SDK" / "platform-tools" / "adb",
                       adb.replace("cat <<'XML'", "cat <<XML"))
        self.write_exe(self.root / "bin" / "rsync", "#!/usr/bin/env bash\nexit 0\n")
        self.proj = linux.LinuxPlayerBuildTests.project(self.root / "device-proj")
        self.cache = self.root / "cache" / "turbohttp"
        self.env.update(PATH=f"{self.root / 'bin'}{os.pathsep}{os.environ['PATH']}", PINNED_SHA=unitask_pin.SHA,
                        UNITY_DEVICE_TEST_PROJECT=str(self.proj), UNITY_DEVICE_PACKAGE_COPY=str(self.root / "pkg"),
                        FAKE_RESULT_ON_LAUNCH="1", FAKE_CASE=unitask_pin.TEST_NAMESPACE + "X.T")
        self.apk = self.cache / f"device-tests-High-arm64-unitask-{unitask_pin.SHA}.apk"

    def run_device(self, *args, **env):
        self.plan("gone live*")
        return subprocess.run(["bash", str(UNITY_DIR / "run-device-tests.sh"), "--serial", dev.SERIAL, "--filter",
                               "UniTask", *args], env=dict(self.env, **env), capture_output=True, text=True,
                              timeout=120)

    def dependency(self):
        return json.loads((self.proj / "Packages" / "manifest.json").read_text())["dependencies"].get(PACKAGE)

    def installs(self):
        return [c for c in self.calls("adb") if c.startswith("install ")]

    def test_with_unitask_builds_installs_and_gates_an_apk_of_its_own(self):
        result = self.run_device("--with-unitask")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.dependency(), unitask_pin.manifest_url())
        self.assertEqual(self.installs(), [f"install -r {self.apk}"])
        self.assertIn("1 of 1 UniTask adapter test(s) ran", result.stdout)

    def test_a_run_without_an_adapter_test_fails_the_gate(self):
        result = self.run_device("--with-unitask", FAKE_CASE="Fake.T")
        self.assertEqual(result.returncode, 4, result.stdout + result.stderr)

    def test_another_unitask_commit_is_not_installed(self):
        result = self.run_device("--with-unitask", FAKE_UNITASK_HASH="0" * 40)
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("run-device-tests: com.cysharp.unitask did not resolve to the pinned commit", result.stderr)
        self.assertEqual(self.installs(), [])
        self.assertFalse(self.apk.exists(), "--skip-build must not find it")

    def test_skip_build_never_takes_the_apk_without_unitask(self):
        # setUp of the liveness tests left device-tests-High-arm64.apk, the APK of a run without UniTask.
        result = self.run_device("--with-unitask", "--skip-build")
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn(f"no {self.apk} from an earlier --serial build", result.stderr)

    def test_default_build_removes_a_leftover_and_keeps_its_apk_name(self):
        (self.proj / "Packages" / "manifest.json").write_text(
            json.dumps({"dependencies": {PACKAGE: unitask_pin.manifest_url()}}))
        result = self.run_device(FAKE_CASE="Fake.T")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIsNone(self.dependency())
        self.assertEqual(self.installs(), [f"install -r {self.cache / 'device-tests-High-arm64.apk'}"])
        self.assertNotIn("unitask_pin", result.stdout)


if __name__ == "__main__":
    unittest.main()
