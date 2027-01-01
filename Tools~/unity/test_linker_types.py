"""Tests for the linker report (linker_types.py) and build-player.sh --minimal.

The reader is checked against System.Reflection.Metadata on the assemblies of the editor shadow build, which the
tests build when it is not there. Those and the compile of the minimal app need dotnet and the Unity managed DLLs
(UNITY_DLLS) and are skipped without them. The build-player tests use a fake Unity and need neither.
"""
import collections
import contextlib
import io
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = pathlib.Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path[:0] = [str(HERE), str(REPO / "Tools~" / "ci"), str(REPO / "Tools~" / "agent-tools")]
import api_baseline  # noqa: E402
import linker_types  # noqa: E402
import shadow_build  # noqa: E402
import test_wsl_interop as wsl  # noqa: E402

SHADOW_BIN = REPO / ".build" / "shadow" / "editor" / "bin" / "Debug" / "netstandard2.1"
APP = HERE / "player-smoke" / "Minimal" / "TurboHttpMinimalApp.cs"
BUILDER = HERE / "player-smoke" / "Editor" / "TurboHttpPlayerBuild.cs"
REAL_RSYNC = shutil.which("rsync")
WEBSOCKET_ROW = "#863 TurboHTTP.Unity.WebSocket types (expected present, always linked, #1280)"


def unity_dlls():
    if shutil.which("dotnet") is None:
        raise unittest.SkipTest("[env] dotnet not installed")
    try:
        return pathlib.Path(shadow_build.unity_dlls())
    except SystemExit as missing:
        raise unittest.SkipTest(f"[env] {missing}") from None


def shadow_assemblies(test):
    """A folder with the shipping assemblies of the editor shadow build (built now when check.sh has not), as a
    player holds them: check.sh --full leaves test, sample and snippet assemblies beside them."""
    unity_dlls()
    if not (SHADOW_BIN / "TurboHTTP.Core.dll").exists():
        subprocess.run([sys.executable, str(REPO / "Tools~" / "ci" / "shadow_build.py"), "--variant", "editor",
                        "--no-tests"], cwd=REPO, check=True, capture_output=True)
    tmp = tempfile.TemporaryDirectory()
    test.addClassCleanup(tmp.cleanup)
    folder = pathlib.Path(tmp.name)
    for name in api_baseline.shipping_assemblies():
        dll = SHADOW_BIN / f"{name}.dll"
        if dll.exists():  # the editor variant builds no opt-in assembly
            shutil.copy(dll, folder)
    return folder


def dotnet_build(directory, name, properties, sources, references):
    """Builds a throwaway C# project; returns its DLL. Fails the test with the compiler's output."""
    items = "".join(f'<Compile Include="{s}" />' for s in sources)
    items += "".join(f'<Reference Include="{r.stem}"><HintPath>{r}</HintPath></Reference>' for r in references)
    project = directory / f"{name}.csproj"
    project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><LangVersion>9.0</LangVersion>'
                       f"<EnableDefaultCompileItems>false</EnableDefaultCompileItems>{properties}</PropertyGroup>"
                       f"<ItemGroup>{items}</ItemGroup></Project>")
    result = subprocess.run(["dotnet", "build", str(project), "-nologo", "-v:q", "-clp:NoSummary",
                             "-o", str(directory / "out")], capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return directory / "out" / f"{name}.dll"


# The same list from the runtime's own metadata reader: "file<TAB>type<TAB>IL bytes".
ORACLE = r"""using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

foreach (var path in args)
{
    using var pe = new PEReader(File.OpenRead(path));
    var md = pe.GetMetadataReader();
    string FullName(TypeDefinition type)
    {
        var name = md.GetString(type.Name);
        if (type.IsNested)
            return FullName(md.GetTypeDefinition(type.GetDeclaringType())) + "/" + name;
        var ns = md.GetString(type.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    foreach (var handle in md.TypeDefinitions)
    {
        var type = md.GetTypeDefinition(handle);
        var il = 0;
        foreach (var methodHandle in type.GetMethods())
        {
            var method = md.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress != 0 &&
                (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL)
                il += pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader().Length;
        }

        if (FullName(type) != "<Module>")
            Console.WriteLine(Path.GetFileNameWithoutExtension(path) + "\t" + FullName(type) + "\t" + il);
    }
}
"""


def report(folder, *args):
    out = io.StringIO()
    with contextlib.redirect_stdout(out):
        code = linker_types.main([str(folder), *args])
    assert code == 0
    return out.getvalue().splitlines()


def rows(lines):
    """{row label: state} of the minimal app's table."""
    return {label: state for label, _, state in
            (line[len("linker-types: "):].partition(": ") for line in lines) if label.startswith("#")}


class ReaderTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.bin = shadow_assemblies(cls)
        with tempfile.TemporaryDirectory() as tmp:
            tmp = pathlib.Path(tmp)
            (tmp / "Program.cs").write_text(ORACLE)
            oracle = dotnet_build(tmp, "Oracle", "<OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>",
                                  ["Program.cs"], [])
            dlls = sorted(str(p) for p in cls.bin.glob("TurboHTTP*.dll"))
            result = subprocess.run(["dotnet", str(oracle), *dlls], capture_output=True, text=True, check=True)
        cls.oracle = collections.Counter(result.stdout.splitlines())

    def test_types_and_il_sizes_match_system_reflection_metadata(self):
        read = collections.Counter()
        for name, types in linker_types.read_folder(str(self.bin)).items():
            self.assertIsNotNone(types, name)
            read.update(f"{name}\t{linker_types._full_name(t)}\t{t.il}" for t in types)
        self.assertGreater(len(read), 1000)
        self.assertEqual(sorted((self.oracle - read).elements())[:20], [], "missed or wrong")
        self.assertEqual(sorted((read - self.oracle).elements())[:20], [], "invented or wrong")

    def test_http2_share_is_the_namespace_over_the_transport_assembly(self):
        total = part = 0
        for line, count in self.oracle.items():
            assembly, name, il = line.split("\t")
            if assembly != "TurboHTTP.Transport":
                continue
            total += int(il) * count
            if name.startswith("TurboHTTP.Transport.Http2."):
                part += int(il) * count
        self.assertGreater(part, 0)
        line = next(l for l in report(self.bin) if "HTTP/2 share (#872): TurboHTTP.Transport.Http2:" in l)
        self.assertIn(f"{part} of {total} IL bytes of TurboHTTP.Transport.dll ({100.0 * part / total:.1f}%)", line)

    def test_every_name_in_the_table_exists_in_the_unstripped_build(self):
        # A renamed or moved type would otherwise read as "absent" in the next player report.
        lines = report(self.bin, "--app", "minimal")
        table = rows(lines)
        self.assertEqual(sorted(table), sorted(row[0] for row in linker_types.ROWS))
        for label, state in table.items():
            self.assertTrue(state.startswith("present ("), f"{label}: {state}")
        self.assertIn(f"TurboHTTP.Unity.dll: {len(linker_types.DECODERS)};", table["#1008 TurboHTTP.Unity.Decoders types"])
        self.assertIn("TurboHTTP.Observability.dll: 3;", table["#1060 MonitorInterceptor, MonitorHandler, HttpMonitorEvent"])
        for name in ("Http2Connection", "Http2Stream", "HpackEncoder", "HpackDecoder"):
            self.assertIn(name, table["#872 Http2Connection, Http2Stream, HPACK types (expected present)"])
        controls = [l for l in lines if "control, the app calls it" in l]
        self.assertEqual(len(controls), len(linker_types.CONTROLS))
        self.assertTrue(all(l.endswith(": present") for l in controls), controls)

    def test_a_type_that_is_not_in_the_folder_is_absent_and_an_unreadable_file_unknown(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = pathlib.Path(tmp)
            for name in ("Core", "Transport", "JSON"):
                shutil.copy(self.bin / f"TurboHTTP.{name}.dll", folder)
            table = rows(report(folder, "--app", "minimal"))
            for label in ("#863 TurboHTTP.Unity types", WEBSOCKET_ROW, "#863 Testing types",
                          "#863 WebSocket.Transport types", "#1008 TurboHTTP.Unity.Decoders types",
                          "#1136 WebSocketHealthMonitor",
                          "#1060 MonitorInterceptor, MonitorHandler, HttpMonitorEvent"):
                self.assertEqual(table[label], "absent", label)
            self.assertTrue(table["#1046 LiteJsonSerializer"].startswith("present ("), table)
            controls = [l for l in report(folder, "--app", "minimal") if "control, the app calls it" in l]
            self.assertTrue(controls[-1].endswith("MetricsInterceptor: NOT FOUND"), controls)

            # Half a real assembly: it cannot be read, so nothing that could be in it is "absent".
            data = (self.bin / "TurboHTTP.Unity.dll").read_bytes()
            (folder / "TurboHTTP.Unity.dll").write_bytes(data[:len(data) // 2])
            lines = report(folder, "--app", "minimal")
            self.assertIn("linker-types: TurboHTTP.Unity.dll: unreadable", lines)
            table = rows(lines)
            self.assertEqual(table["#863 TurboHTTP.Unity types"], "unknown (unreadable: TurboHTTP.Unity)")
            self.assertEqual(table[WEBSOCKET_ROW], "absent")
            self.assertEqual(table["#863 Testing types"], "absent")
            self.assertTrue(table["#1008 TurboHTTP.Unity.Decoders types"].startswith("unknown ("), table)


    def test_the_always_linked_websocket_assembly_is_not_counted_as_unity(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = pathlib.Path(tmp)
            for name in ("Core", "Unity.WebSocket"):
                shutil.copy(self.bin / f"TurboHTTP.{name}.dll", folder)
            table = rows(report(folder, "--app", "minimal"))
            self.assertEqual(table["#863 TurboHTTP.Unity types"], "absent")
            self.assertTrue(table[WEBSOCKET_ROW].startswith("present (TurboHTTP.Unity.WebSocket.dll: "), table)

            (folder / "TurboHTTP.Unity.WebSocket.dll").write_bytes(b"MZ")
            table = rows(report(folder, "--app", "minimal"))
            self.assertEqual(table["#863 TurboHTTP.Unity types"], "absent")
            self.assertEqual(table[WEBSOCKET_ROW], "unknown (unreadable: TurboHTTP.Unity.WebSocket)")


class UnreadableTests(unittest.TestCase):
    def test_files_that_are_not_assemblies_are_unreadable_and_no_row_is_absent(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = pathlib.Path(tmp)
            for name, data in (("Core", b""), ("Transport", b"MZ"), ("JSON", b"MZ" + b"\xff" * 200),
                               ("Auth", b"MZ" + b"\0" * 200), ("Retry", b"not a PE file")):
                (folder / f"TurboHTTP.{name}.dll").write_bytes(data)
            lines = report(folder, "--app", "minimal", "--types", str(folder / "types.txt"))
            self.assertEqual(sum(l.endswith(".dll: unreadable") for l in lines), 5, lines)
            self.assertEqual(set(rows(lines).values()), {"unknown (no readable TurboHTTP.Core.dll)"})
            self.assertIn("linker-types: HTTP/2 share (#872): unknown (no readable TurboHTTP.Transport.dll)", lines)
            self.assertEqual((folder / "types.txt").read_text(), "")

    def test_the_smoke_report_has_no_table(self):
        with tempfile.TemporaryDirectory() as tmp:
            self.assertEqual(rows(report(tmp)), {})


class MinimalAppCompileTests(unittest.TestCase):
    """Tools~ is in no shadow build: compile the app as each define set of --minimal builds it."""

    def test_the_app_and_the_builder_compile(self):
        dlls = unity_dlls()
        assemblies = shadow_assemblies(type(self))
        references = sorted(dlls.glob("UnityEngine.*Module.dll")) + [
            assemblies / f"TurboHTTP.{name}.dll"
            for name in ("Core", "Transport", "JSON", "Observability", "Unity")]
        editor = sorted(dlls.glob("UnityEditor.*Module.dll"))
        properties = "<TargetFramework>netstandard2.1</TargetFramework><DefineConstants>{}</DefineConstants>"
        for i, defines in enumerate(("", "UNITY_ANDROID", "TURBOHTTP_NO_BOOTSTRAP",
                                     "TURBOHTTP_NO_BOOTSTRAP;UNITY_ANDROID")):
            with self.subTest(defines=defines), tempfile.TemporaryDirectory() as tmp:
                dotnet_build(pathlib.Path(tmp), f"App{i}", properties.format(defines), [APP], references)
        with tempfile.TemporaryDirectory() as tmp:
            dotnet_build(pathlib.Path(tmp), "Builder", properties.format("UNITY_EDITOR"), [BUILDER],
                         sorted(dlls.glob("UnityEngine.*Module.dll")) + editor)


# Records what the editor was given (arguments, app sources, defines); the "player" is the DLLs of FAKE_DLLS and a
# script that logs FAKE_WSL.logcat.
UNITY = r"""#!/usr/bin/env bash
log=""; out=""; proj=""
echo "$*" >> "$FAKE_WSL.unity.calls"
while [ $# -gt 0 ]; do
  case "$1" in -logFile) log="$2"; shift ;; -smokeOutput) out="$2"; shift ;; -projectPath) proj="$2"; shift ;; esac
  shift
done
[ -z "$log" ] || echo "fake unity log" > "$log"
(cd "$proj/Assets/TurboHttpSmoke" && find . -name '*.cs' -o -name '*.asmdef' | sort) > "$FAKE_WSL.sources"
cp "$proj/ProjectSettings/ProjectSettings.asset" "$FAKE_WSL.settings"
dir="${out%/*}"
mkdir -p "$dir/TurboHttpSmoke_Data/Managed"
cp "$FAKE_DLLS"/*.dll "$dir/TurboHttpSmoke_Data/Managed/"
printf '#!/usr/bin/env bash\nwhile [ $# -gt 0 ]; do [ "$1" != -logFile ] || cp "$FAKE_WSL.logcat" "$2"; shift; done\n' > "$out"
chmod +x "$out"
"""

# A stand-in for hosts without rsync: copies what build-player.sh syncs into the project (no --delete: the script
# removes the other app's folder itself), and skips the package copy, which nothing here reads.
RSYNC_STAND_IN = r"""#!/usr/bin/env python3
import fnmatch, os, shutil, sys
flags = [a for a in sys.argv[1:] if a.startswith("-")]
*sources, dest = [a for a in sys.argv[1:] if not a.startswith("-")]
if dest.rstrip("/").endswith("/package"):
    sys.exit(0)
excludes = [f.split("=", 1)[1] for f in flags if f.startswith("--exclude=")]
for source in sources:
    base = source if source.endswith("/") else os.path.dirname(source)

    def skipped(path):
        relative = os.path.relpath(path, base)
        return any(relative == e.strip("/") if e.startswith("/") else fnmatch.fnmatch(os.path.basename(path), e.rstrip("/"))
                   for e in excludes)

    for folder, folders, files in os.walk(source):
        folders[:] = [d for d in folders if not skipped(os.path.join(folder, d))]
        target = os.path.join(dest, os.path.relpath(folder, base))
        os.makedirs(target, exist_ok=True)
        for name in files:
            if not skipped(os.path.join(folder, name)):
                shutil.copy(os.path.join(folder, name), target)
"""

SMOKE_DLLS = ("Core", "Transport", "WebSocket.Transport", "Unity.WebSocket", "Complete", "JSON", "Retry", "Auth")
MINIMAL_DLLS = ("Core", "Transport", "JSON", "Observability", "Complete")


class BuildPlayerMinimalTests(unittest.TestCase):
    setUp_base = wsl.WslInteropTests.setUp
    tearDown = wsl.WslInteropTests.tearDown
    write_exe = staticmethod(wsl.WslInteropTests.write_exe)
    run_script = wsl.WslInteropTests.run_script

    def setUp(self):
        self.setUp_base()
        # A real sync, not the fake of test_wsl_interop: these tests look at what reaches the project.
        self.write_exe(self.root / "bin" / "rsync",
                       f'#!/usr/bin/env bash\nexec {REAL_RSYNC} "$@"\n' if REAL_RSYNC else RSYNC_STAND_IN)
        self.write_exe(self.unity, UNITY)
        (self.unity.parent / "Data" / "PlaybackEngines" / "windowsstandalonesupport" / "Variations" /
         "win64_player_nondevelopment_mono").mkdir(parents=True)
        self.work = self.root / "smoke"
        proj = self.work / "testproj"
        (proj / "ProjectSettings").mkdir(parents=True)
        (proj / "Packages").mkdir()
        (proj / "ProjectSettings" / "ProjectSettings.asset").write_text("PlayerSettings:\n  scriptingDefineSymbols: {}\n")
        (proj / "Packages" / "manifest.json").write_text("{}")
        pathlib.Path(f"{self.state}.logcat").write_text("TURBOHTTP_SMOKE PASS minimal status=200\n")

    def build(self, *args, dlls=MINIMAL_DLLS, real=None):
        """Builds with a player made of the named assemblies: empty files, or copies from the folder `real`."""
        folder = self.root / "dlls"
        shutil.rmtree(folder, ignore_errors=True)
        folder.mkdir()
        for name in dlls:
            path = folder / f"TurboHTTP.{name}.dll"
            path.write_bytes((real / path.name).read_bytes() if real else b"")
        return self.run_script("build-player.sh", "--target", "win64-mono", *args, UNITY_SMOKE_DIR=str(self.work),
                               FAKE_DLLS=str(folder))

    def editor_saw(self):
        sources = pathlib.Path(f"{self.state}.sources").read_text().split()
        settings = pathlib.Path(f"{self.state}.settings").read_text()
        defines = settings.split("Standalone: ")[1].split()[0].split(";") if "Standalone: " in settings else []
        return sources, defines, pathlib.Path(f"{self.state}.unity.calls").read_text().splitlines()[-1]

    def assert_passed(self, result):
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_each_app_reaches_the_project_alone_with_its_defines(self):
        self.assert_passed(self.build(dlls=SMOKE_DLLS))
        smoke_sources, defines, args = self.editor_saw()
        self.assertIn("./TurboHttpPlayerSmoke.cs", smoke_sources)
        self.assertIn("./H2Rows/TurboHTTP.PlayerSmoke.H2.asmdef", smoke_sources)
        self.assertNotIn("./Minimal/TurboHttpMinimalApp.cs", smoke_sources)
        self.assertEqual(defines, ["TURBOHTTP_DEV_HARNESS"])
        self.assertIn("-smokeMinimal 0 -smokeNoBootstrap 0", args)

        minimal_sources = ["./Editor/TurboHttpPlayerBuild.cs", "./Minimal/TurboHttpMinimalApp.cs"]
        result = self.build("--minimal", "--no-bootstrap", dlls=MINIMAL_DLLS[:-1])
        self.assert_passed(result)
        self.assertIn("build-player: PASS (win64-mono-nobc-min-nobootstrap)", result.stdout)
        sources, defines, args = self.editor_saw()
        self.assertEqual(sources, minimal_sources)
        self.assertEqual(defines, ["TURBOHTTP_NO_BOOTSTRAP"])
        self.assertIn("-smokeMinimal 1 -smokeNoBootstrap 1", args)

        # The project is reused: the define must not outlive its build.
        result = self.build("--minimal")
        self.assert_passed(result)
        self.assertIn("build-player: PASS (win64-mono-nobc-min)", result.stdout)
        sources, defines, args = self.editor_saw()
        self.assertEqual(sources, minimal_sources)
        self.assertEqual(defines, [])
        self.assertIn("-smokeMinimal 1 -smokeNoBootstrap 0", args)

        self.assert_passed(self.build(dlls=SMOKE_DLLS))
        self.assertEqual(self.editor_saw()[0], smoke_sources)

    def test_the_build_checks_follow_the_app(self):
        result = self.build("--minimal", "--no-bootstrap")
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("FAIL TurboHTTP.Complete.dll present with TURBOHTTP_NO_BOOTSTRAP", result.stdout)
        result = self.build("--minimal", dlls=MINIMAL_DLLS[:3] + ("Complete",))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("FAIL TurboHTTP.Observability.dll missing", result.stdout)
        # The smoke still needs its own assemblies.
        result = self.build()
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("FAIL TurboHTTP.Retry.dll missing", result.stdout)

    def test_unreadable_assemblies_are_reported_unknown_and_fail_nothing(self):
        result = self.build("--minimal")
        self.assert_passed(result)
        self.assertIn("linker-types: TurboHTTP.Core.dll: unreadable", result.stdout)
        self.assertIn("linker-types: #1046 LiteJsonSerializer: unknown", result.stdout)

    def test_present_rows_are_printed_kept_and_fail_nothing(self):
        result = self.build("--minimal", real=shadow_assemblies(type(self)))
        self.assert_passed(result)
        self.assertIn("linker-types: #1046 LiteJsonSerializer: present (TurboHTTP.JSON.dll: 1; LiteJsonSerializer)",
                      result.stdout)
        [report_file] = self.work.glob("builds/*/linker-report.txt")
        self.assertIn("linker-types: #1046 LiteJsonSerializer: present", report_file.read_text())
        self.assertIn("TurboHTTP.JSON\tTurboHTTP.JSON.Lite.LiteJsonSerializer\t",
                      report_file.with_name("linker-types.txt").read_text())

    def test_the_smoke_build_is_reported_without_the_table(self):
        result = self.build(dlls=SMOKE_DLLS)
        self.assertIn("linker-types: TurboHTTP.Core.dll: unreadable", result.stdout)
        self.assertNotIn("expected absent", result.stdout)

    def test_options_that_do_not_combine(self):
        for args, message in ((("--no-bootstrap",), "--no-bootstrap applies to --minimal"),
                              (("--minimal", "--network"), "--minimal takes none of"),
                              (("--minimal", "--bouncycastle"), "--minimal takes none of"),
                              (("--minimal", "--background"), "--minimal takes none of")):
            with self.subTest(args=args):
                result = self.build(*args)
                self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                self.assertIn(message, result.stderr)


if __name__ == "__main__":
    unittest.main()
