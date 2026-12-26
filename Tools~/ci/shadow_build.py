#!/usr/bin/env python3
"""Shadow build: compile every runtime/editor/sample/test asmdef with the .NET SDK and analyzers.

Unity compiles TurboHTTP itself; this build exists so CI and agents get compiler
errors, Roslyn analyzers (.editorconfig) and banned-API checks (BannedSymbols.txt)
without a Unity install or license. Projects are generated from the asmdef files,
so references, unsafe code, define constraints and platform filters stay in sync.

Warnings from TurboHTTP sources are a ratchet: any warning not listed in
Tools~/ci/analyzer-baseline.txt fails the build. Fix it, or (for a deliberate
exception) run with --update-baseline and justify the new line in review.

The Tests/ asmdefs (#297) compile with UNITY_INCLUDE_TESTS against the NUnit and Test Framework
packages Unity 2022.3 bundles (fetch-unity-dlls.sh copies them next to the DLLs), so a compile
error or an NUnit API Unity's NUnit lacks fails here. Tests are outside the analyzer ratchet.

With the tests, the UniTask adapters (TurboHTTP.UniTask, TurboHTTP.UniTask.WebSocket and
TurboHTTP.Tests.UniTask, #311) compile against UniTask's runtime asmdef at the commit pinned in
unitask_pin.py, fetched once with git into .tools/unitask/ and verified against the SHA. Their
TURBOHTTP_UNITASK comes from their versionDefines, as in Unity. UniTask itself is external: no analyzers.

Compile-only define variants (#898, DEFINE_VARIANTS): code behind an opt-in define that no player
variant sets would otherwise never compile here, and a compile error in it would abort the whole Unity
test run of whoever turns the define on. The editor-opt-in variant rebuilds every editor assembly with
  TURBOHTTP_INTEGRATION_TESTS     the TLS / public-host / socket test rows Tools~/unity/run-tests.sh enables
  TURBOHTTP_USE_SYSTEM_TEXT_JSON  the System.Text.Json overload in Runtime/JSON and its test; the
                                  System.Text.Json package (DEFINE_PACKAGES) stands in for the DLL a Unity
                                  project that sets the define has to add itself
into its own output directory, without analyzers, documentation snippets or the warning ratchet:
compiler errors only. No guarded block has an #else branch, so the regular variants cover the other side.
The regular variants set the package's own opt-in defines (OPT_IN_DEFINES: TURBOHTTP_BOUNCYCASTLE,
TURBOHTTP_BACKGROUND_NETWORKING) so that code is compiled and analyzed; the editor-defaults and
android-defaults variants (#870) drop them, the configuration of a project that opts into neither, so an
assembly that needs the BouncyCastle assemblies without the define fails as DROPPED and code that only
compiles with an opt-in define fails as a compile error. Same compile-only rules.
The editor-no-bootstrap variant (#874) sets TURBOHTTP_NO_BOOTSTRAP, the opt-out that leaves TurboHTTP.Complete
out: an assembly that references Complete without the same constraint fails as DROPPED, and
TurboHTTP.Tests.NoBootstrap (the registration calls such a project makes itself) must compile without it.
Two more compile-only variants fix who sees test and harness code (#869, #924):
  editor-harness   the editor with TURBOHTTP_DEV_HARNESS, the only builds that grant the Tools~ harnesses
                   InternalsVisibleTo; Tools~/{tls-interop,h2-interop,soak,fuzz} link these DLLs, not the editor ones
  android-release  an Android player without UNITY_INCLUDE_TESTS: what a release build compiles, so a use of the
                   test trust anchors outside their #if fails here; Tools~/unit-tests/Shipped runs tests on these DLLs
--variant all (check.sh --full, CI) includes them, and leaves out one that Tools~/unit-tests/run.sh --mobile-cleartext
builds for itself (#1917):
  editor-mobile-cleartext  the editor with the mobile default of AllowCleartext (TURBOHTTP_TEST_MOBILE_CLEARTEXT)

Usage:
  Tools~/ci/shadow_build.py                     # editor variant
  Tools~/ci/shadow_build.py --variant all       # editor + ios + android + the compile-only define variants
  Tools~/ci/shadow_build.py --variant editor-opt-in   # only the compile-only opt-in define variant
  Tools~/ci/shadow_build.py --variant editor-defaults # only the editor without the package's opt-in defines
  Tools~/ci/shadow_build.py --no-tests          # runtime assemblies only, compiled as shipped (no UNITY_INCLUDE_TESTS)
  Tools~/ci/shadow_build.py --no-tests --test-define  # the same assemblies as a test build compiles them (unit harness)
  Tools~/ci/shadow_build.py --no-unitask        # offline: skip the UniTask fetch (adapters not built)
  Tools~/ci/shadow_build.py --update-baseline
"""
import argparse
import collections
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
from xml.sax.saxutils import escape

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import doc_snippets  # noqa: E402
import unitask_pin  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
CI = os.path.join(ROOT, "Tools~", "ci")
OUT = os.path.join(ROOT, ".build", "shadow")
BASELINE = os.path.join(CI, "analyzer-baseline.txt")
DOC_REQUIRED = ("TurboHTTP.Core", "TurboHTTP.Transport", "TurboHTTP.Unity", "TurboHTTP.Unity.WebSocket")  # assemblies whose public members need XML docs (CS1591)
# Samples~ is compiled like a runtime module (each sample ships its own asmdef), so a sample that no
# longer compiles against the API fails here instead of in a customer project (#98).
SOURCE_DIRS = ["Runtime", "Editor", "Samples~", "Tests"]
# Test assemblies (#297): built with UNITY_INCLUDE_TESTS, analyzers off, warnings outside the ratchet;
# compile errors still fail. Unity's own NUnit (com.unity.ext.nunit 1.0.6, not NuGet NUnit) is the
# reference, so Assert.Multiple / Assert.ThrowsAsync and other APIs it lacks fail to compile.
TEST_DIRS = ("Tests",)
# The packages Unity 2022.3 bundles in Editor/Data/Resources/PackageManager/Editor; keep in sync with
# fetch-unity-dlls.sh and the com.unity.test-framework pin in Tools~/unity/*.sh.
NUNIT_PACKAGE = "com.unity.ext.nunit-1.0.6.tgz"
TEST_FRAMEWORK_PACKAGE = "com.unity.test-framework-1.1.33.tgz"
# The Test Framework package ships these as source; they are generated as projects like any asmdef.
TEST_RUNNER_ASMDEFS = ("UnityEngine.TestRunner", "UnityEditor.TestRunner")
PACKAGES_OUT = os.path.join(ROOT, ".build", "unity-packages")
DOC_ASSEMBLY = "TurboHTTP.DocSnippets"
# Third-party code compiled but never held to TurboHTTP's analyzer policy.
VENDORED = ("Runtime/Transport/BouncyCastle/Lib/",)

UNITY_VERSIONS = ["5_3", "5_4", "5_5", "5_6", "2017_1", "2017_2", "2017_3", "2017_4", "2018_1", "2018_2",
                  "2018_3", "2018_4", "2019_1", "2019_2", "2019_3", "2019_4", "2020_1", "2020_2", "2020_3",
                  "2021_1", "2021_2", "2021_3", "2022_1", "2022_2", "2022_3"]
COMMON_DEFINES = ["UNITY_" + v + "_OR_NEWER" for v in UNITY_VERSIONS] + [
    "UNITY_2022", "UNITY_2022_3", "NET_STANDARD_2_1", "NET_STANDARD", "NETSTANDARD2_1", "NETSTANDARD", "CSHARP_7_3_OR_NEWER", "TRACE"]
# The package's opt-in defines, set in every regular variant and dropped by the *-defaults variants (#870):
#   TURBOHTTP_BOUNCYCASTLE           (#196) compiles the BouncyCastle glue and the vendored TurboHTTP.SecureProtocol
#   TURBOHTTP_BACKGROUND_NETWORKING  (#106) compiles the iOS/Android native background bridge code paths
OPT_IN_DEFINES = ["TURBOHTTP_BOUNCYCASTLE", "TURBOHTTP_BACKGROUND_NETWORKING"]
VARIANTS = {
    # name: (Unity platform name for include/excludePlatforms, extra defines, editor assemblies visible)
    "editor": ("Editor", ["UNITY_EDITOR", "UNITY_EDITOR_64", "UNITY_EDITOR_OSX", "DEBUG", "ENABLE_MONO"], True),
    "ios": ("iOS", ["UNITY_IOS", "UNITY_IPHONE", "ENABLE_IL2CPP"], False),
    "android": ("Android", ["UNITY_ANDROID", "ENABLE_IL2CPP"], False),
}
# What compiles the InternalsVisibleTo grants of the Tools~ harnesses and the player smoke (#869). Also set by
# Tools~/unity/build-player.sh for the smoke project; nothing a customer builds sets it.
HARNESS_DEFINE = "TURBOHTTP_DEV_HARNESS"
# The package's opt-out of TurboHTTP.Complete (the startup registrations), #874. A project sets it in Player Settings.
NO_BOOTSTRAP_DEFINE = "TURBOHTTP_NO_BOOTSTRAP"
# Set by Unity for every assembly of the Editor and of a test player, never for a release player.
TEST_DEFINE = "UNITY_INCLUDE_TESTS"
# Turns the default of AllowCleartext off, as on iOS and Android players (CleartextTrafficPolicy, #1917). It has an
# effect only together with TEST_DEFINE; only the variant below sets it, for Tools~/unit-tests/run.sh --mobile-cleartext.
MOBILE_CLEARTEXT_DEFINE = "TURBOHTTP_TEST_MOBILE_CLEARTEXT"
# Compile-only define variants (#898): name -> (base variant, added defines, removed defines). Every assembly
# of the base variant is rebuilt with the changed define set into <out>/<name>; analyzers off, no doc
# snippets, warnings outside the ratchet. Add a define here when code or tests sit behind an opt-in no
# variant above sets. The *-defaults variants (#870) build what a project without the opt-in defines
# compiles: the editor (with Editor/ and Tests/) and a player (android: the mobile #if branches).
DEFINE_VARIANTS = {
    "editor-opt-in": ("editor", ["TURBOHTTP_INTEGRATION_TESTS", "TURBOHTTP_USE_SYSTEM_TEXT_JSON"], []),
    "editor-defaults": ("editor", [], OPT_IN_DEFINES),
    "android-defaults": ("android", [], OPT_IN_DEFINES),
    "editor-no-bootstrap": ("editor", [NO_BOOTSTRAP_DEFINE], []),
    "editor-harness": ("editor", [HARNESS_DEFINE], []),
    "android-release": ("android", [], [TEST_DEFINE]),
    "editor-mobile-cleartext": ("editor", [MOBILE_CLEARTEXT_DEFINE], []),
}
# NuGet packages an opt-in define needs to compile (#898). Unity 2022.3 ships no System.Text.Json; a project
# that defines TURBOHTTP_USE_SYSTEM_TEXT_JSON adds the DLL itself. Keep the version patched.
# Like Unity's auto-referenced plugin DLLs, a package reaches every asmdef that keeps overrideReferences false;
# one with overrideReferences true gets it only when it lists "<package>.dll" in precompiledReferences.
DEFINE_PACKAGES = {"TURBOHTTP_USE_SYSTEM_TEXT_JSON": [("System.Text.Json", "8.0.5")]}
# Assemblies a variant must build (main() fails when one is skipped or dropped): the opt-in System.Text.Json
# adapter (#1036) exists only behind TURBOHTTP_USE_SYSTEM_TEXT_JSON, so nothing else would notice it vanish.
# TurboHTTP.Tests.PublicApi proves the extension API by compiling without a friend grant (#76), which only this
# build does: the unit harness compiles its files into the friend assembly TurboHTTP.Tests.Runtime.
# TurboHTTP.Samples.CustomInterceptor is the same proof for a whole retry interceptor (#76); the unit harness
# runs this DLL (Tools~/unit-tests/Samples).
REQUIRED_ASSEMBLIES = {"editor": ["TurboHTTP.Tests.PublicApi", "TurboHTTP.Samples.CustomInterceptor"],
                       "editor-opt-in": ["TurboHTTP.JSON.SystemTextJson", "TurboHTTP.Tests.JSON.SystemTextJson"],
                       # The registration calls a project without TurboHTTP.Complete makes itself (#874).
                       "editor-no-bootstrap": ["TurboHTTP.Tests.NoBootstrap"]}
# Built only by the run that needs it: it differs from the editor variant in one constant, so --variant all skips it.
ON_DEMAND_VARIANTS = ["editor-mobile-cleartext"]
ALL_VARIANTS = [v for v in list(VARIANTS) + list(DEFINE_VARIANTS) if v not in ON_DEMAND_VARIANTS]

DIAG = re.compile(r"^(?P<file>[^(\n]+?)\((?P<line>\d+),\d+\): (?P<kind>warning|error) (?P<rule>[A-Z]+\d+): (?P<msg>.*?)(?: \[[^\]]+\])?$")


def unity_dlls():
    for env in ("UNITY_DLLS",):
        if os.environ.get(env):
            return os.environ[env]
    if os.environ.get("UNITY_PATH"):
        # .../Unity.app/Contents/MacOS/Unity (mac) or .../Editor/Unity (linux/windows)
        editor = os.path.dirname(os.environ["UNITY_PATH"])
        for cand in (os.path.join(editor, "..", "Managed", "UnityEngine"),
                     os.path.join(editor, "Data", "Managed", "UnityEngine")):
            if os.path.isfile(os.path.join(cand, "UnityEngine.dll")):
                return os.path.abspath(cand)
    with open(os.path.join(CI, "unity-version")) as f:
        version = f.read().strip()
    path = os.path.join(ROOT, ".tools", "unity-managed", version)
    if not os.path.isfile(os.path.join(path, "UnityEngine.dll")):
        sys.exit(f"shadow_build: Unity managed DLLs not found at {path}; run Tools~/ci/fetch-unity-dlls.sh "
                 "or set UNITY_DLLS / UNITY_PATH")
    return path


def write_text(path, text):
    with open(path, "w") as f:
        f.write(text)


def load_asmdefs(root=ROOT, dirs=SOURCE_DIRS):
    asmdefs = {}
    for base in dirs:
        for dirpath, dirnames, filenames in os.walk(os.path.join(root, base)):
            dirnames[:] = [d for d in dirnames if not d.endswith("~") and not d.startswith(".")]
            for f in filenames:
                if f.endswith(".asmdef"):
                    with open(os.path.join(dirpath, f), encoding="utf-8-sig") as fh:
                        data = json.load(fh)
                    data["_dir"] = dirpath
                    data["_tests"] = base in TEST_DIRS
                    asmdefs[data["name"]] = data
    return asmdefs


def package_tarball_dirs(dlls):
    # fetch-unity-dlls.sh puts the tarballs in <dlls>/packages; a local editor (UNITY_PATH) has them in
    # Data/Resources/PackageManager/Editor (Unity.app/Contents/Resources/... on macOS).
    dirs = [os.path.join(dlls, "packages")]
    if os.environ.get("UNITY_PATH"):
        editor = os.path.dirname(os.environ["UNITY_PATH"])
        dirs += [os.path.join(editor, "..", "Resources", "PackageManager", "Editor"),
                 os.path.join(editor, "Data", "Resources", "PackageManager", "Editor")]
    return dirs


def extract_package(tgz, dest):
    """Extracts a package tarball once into dest (regular files and directories only, inside dest)."""
    if os.path.isfile(os.path.join(dest, ".extracted")):
        return
    tmp = dest + ".tmp"
    shutil.rmtree(tmp, ignore_errors=True)
    base = os.path.realpath(tmp) + os.sep
    with tarfile.open(tgz, "r:gz") as tar:
        members = [m for m in tar.getmembers() if m.isfile() or m.isdir()]
        for m in members:
            if not os.path.realpath(os.path.join(tmp, m.name)).startswith(base):
                sys.exit(f"shadow_build: {tgz}: entry {m.name!r} escapes the extraction directory")
        if hasattr(tarfile, "data_filter"):
            tar.extractall(tmp, members=members, filter="data")
        else:
            tar.extractall(tmp, members=members)
    write_text(os.path.join(tmp, ".extracted"), "")
    shutil.rmtree(dest, ignore_errors=True)
    os.rename(tmp, dest)


def test_framework(dlls):
    """Unity's test packages: (asmdefs of the TestRunner assemblies, {precompiled dll name: path}).

    Returns (None, None) when the tarballs are not found next to the DLLs or in the UNITY_PATH editor.
    """
    roots = {}
    for name in (NUNIT_PACKAGE, TEST_FRAMEWORK_PACKAGE):
        tgz = next((os.path.join(d, name) for d in package_tarball_dirs(dlls)
                    if os.path.isfile(os.path.join(d, name))), None)
        if tgz is None:
            return None, None
        dest = os.path.join(PACKAGES_OUT, name[:-len(".tgz")])
        extract_package(tgz, dest)
        roots[name] = os.path.join(dest, "package")
    asmdefs = {}
    for name in TEST_RUNNER_ASMDEFS:
        path = os.path.join(roots[TEST_FRAMEWORK_PACKAGE], name, name + ".asmdef")
        with open(path, encoding="utf-8-sig") as fh:
            data = json.load(fh)
        data["_dir"] = os.path.dirname(path)
        data["_external"] = True
        asmdefs[name] = data
    nunit = os.path.join(roots[NUNIT_PACKAGE], "net35", "unity-custom", "nunit.framework.dll")
    return asmdefs, {"nunit.framework.dll": nunit}


def unitask_package(package_dir):
    """UniTask's runtime asmdef from a fetched package directory, as an external assembly."""
    path = os.path.join(package_dir, "Runtime", "UniTask.asmdef")
    with open(path, encoding="utf-8-sig") as fh:
        data = json.load(fh)
    if data.get("name") != "UniTask":
        sys.exit(f"shadow_build: {path} is {data.get('name')!r}, expected the 'UniTask' assembly")
    data["_dir"] = os.path.dirname(path)
    data["_external"] = True
    return {"UniTask": data}


def _version(text):
    parts = [int(p) for p in re.findall(r"\d+", text.split("-", 1)[0])[:3]]
    return tuple(parts + [0] * (3 - len(parts)))


def version_matches(version, expression):
    """Unity versionDefines expression: "x.y.z" (>= x.y.z) or an interval like "[1.0,2.0)"."""
    expression = expression.strip()
    if not expression:
        return True
    if expression[0] not in "[(":
        return _version(version) >= _version(expression)
    lo, _, hi = expression[1:-1].partition(",")
    if "," not in expression:  # "[x]": exactly x
        return _version(version) == _version(lo)
    v = _version(version)
    if lo.strip() and not (v >= _version(lo) if expression[0] == "[" else v > _version(lo)):
        return False
    if hi.strip() and not (v <= _version(hi) if expression[-1] == "]" else v < _version(hi)):
        return False
    return True


def asmdef_defines(asm, defines, packages):
    """The variant defines plus the asmdef's versionDefines whose package is installed (Unity applies
    versionDefines to their own asmdef only)."""
    extra = {v["define"] for v in asm.get("versionDefines") or []
             if v.get("name") in packages and version_matches(packages[v["name"]], v.get("expression", ""))}
    return defines | extra


def sources(asmdef_dir):
    files = []
    for dirpath, dirnames, filenames in os.walk(asmdef_dir):
        dirnames[:] = sorted(d for d in dirnames if not d.endswith("~") and not d.startswith(".")
                             and not any(x.endswith((".asmdef", ".asmref"))
                                         for x in os.listdir(os.path.join(dirpath, d))))
        files += [os.path.join(dirpath, f) for f in sorted(filenames) if f.endswith(".cs")]
    return files


def constraint_ok(expr, defines):
    # defineConstraints entries: "SYMBOL", "!SYMBOL", or "A || B".
    return any((s.strip()[1:] not in defines) if s.strip().startswith("!") else (s.strip() in defines)
               for s in expr.split("||"))


def platform_ok(asm, platform):
    inc, exc = asm.get("includePlatforms") or [], asm.get("excludePlatforms") or []
    return (not inc or platform in inc) and platform not in exc


def included(asm, platform, defines):
    return platform_ok(asm, platform) and all(constraint_ok(c, defines) for c in asm.get("defineConstraints") or [])


def nuget_references(asm, nuget):
    """The DEFINE_PACKAGES entries an asmdef compiles against (see DEFINE_PACKAGES)."""
    if asm.get("_external"):
        return []
    if not asm.get("overrideReferences"):
        return list(nuget)
    listed = set(asm.get("precompiledReferences") or [])
    return [(n, v) for n, v in nuget if n + ".dll" in listed]


def generate(variant, asmdefs, dlls, out=OUT, precompiled=None, tests=True, docs=True, packages=None, test_define=None):
    """Writes <out>/<variant>/All.csproj; returns (path, projects, skipped, dropped).

    packages maps an installed UPM package name to its version for versionDefines (com.cysharp.unitask
    when UniTask was fetched). dropped lists (name, missing references) for asmdefs that pass their
    platform and define constraints but reference an assembly the build cannot provide; main() fails on them.
    test_define sets UNITY_INCLUDE_TESTS or not; None follows tests.
    """
    base, added, removed = DEFINE_VARIANTS.get(variant, (variant, [], []))
    compile_only = variant in DEFINE_VARIANTS
    docs = docs and not compile_only
    platform, extra, editor_visible = VARIANTS[base]
    precompiled = precompiled or {}
    packages = packages or {}
    defines = set(COMMON_DEFINES + OPT_IN_DEFINES + extra + added + ([TEST_DEFINE] if (tests if test_define is None else test_define) else [])) - set(removed)
    nuget = sorted({p for d in defines for p in DEFINE_PACKAGES.get(d, [])})
    candidates = {n: a for n, a in asmdefs.items() if tests or not (a.get("_tests") or a.get("_external"))}
    chosen = {n: a for n, a in candidates.items() if included(a, platform, asmdef_defines(a, defines, packages))}

    # Like Unity, ignore a reference to an assembly that is not built for this platform (the runtime
    # tests' UnityEditor.TestRunner reference in a player build). Any other unsatisfied reference drops
    # the asmdef, transitively.
    def unresolved(a):
        return [r for r in a.get("references") or []
                if r not in chosen and not (r in candidates and not platform_ok(candidates[r], platform))]

    dropped = []
    changed = True
    while changed:
        changed = False
        for n, a in list(chosen.items()):
            missing = unresolved(a)
            if missing:
                del chosen[n]
                dropped.append((n, missing))
                changed = True

    engine = sorted(f for f in os.listdir(dlls) if f.startswith("UnityEngine") and f.endswith(".dll"))
    editor = sorted(f for f in os.listdir(dlls) if f.startswith("UnityEditor") and f.endswith(".dll"))
    vdir = os.path.join(out, variant)
    projects = []
    for name, a in sorted(chosen.items()):
        pdir = os.path.join(vdir, name)
        os.makedirs(pdir, exist_ok=True)
        refs = []
        if not a.get("noEngineReferences"):
            refs = [os.path.join(dlls, d) for d in engine + (editor if editor_visible else [])]
        # Only the precompiled DLLs the build knows (nunit.framework.dll); the Test Framework's unused
        # Mono.Cecil entries have no counterpart and nothing references them.
        refs += [precompiled[p] for p in a.get("precompiledReferences") or [] if p in precompiled]
        lines = [
            '<Project Sdk="Microsoft.NET.Sdk">',
            f'  <Import Project="{escape(os.path.join(CI, "Shadow.props"))}" />',
            "  <PropertyGroup>",
            f"    <AssemblyName>{name}</AssemblyName>",
            f"    <AllowUnsafeBlocks>{'true' if a.get('allowUnsafeCode') else 'false'}</AllowUnsafeBlocks>",
            f"    <DefineConstants>$(DefineConstants);{';'.join(sorted(asmdef_defines(a, defines, packages)))}</DefineConstants>",
        ]
        if name in DOC_REQUIRED and not a.get("_tests") and not a.get("_external"):
            # Public API of these assemblies must be documented (#811, #1004): CS1591 stays a warning that
            # goes through the baseline ratchet instead of being muted by Shadow.props.
            lines.append("    <GenerateDocumentationFile>true</GenerateDocumentationFile>")
            lines.append("    <NoWarn>$(NoWarn.Replace('CS1591', ''))</NoWarn>")
        if a.get("_tests") or a.get("_external") or compile_only:
            # Tests, Unity's Test Framework source and the opt-in define variants: compiler errors only.
            lines.append("    <RunAnalyzers>false</RunAnalyzers>")
        lines += ["  </PropertyGroup>", "  <ItemGroup>"]
        lines += [f'    <PackageReference Include="{n}" Version="{v}" />' for n, v in nuget_references(a, nuget)]
        lines += [f'    <Compile Include="{escape(s)}" />' for s in sources(a["_dir"])]
        lines += [f'    <ProjectReference Include="../{r}/{r}.csproj" />' for r in a.get("references") or [] if r in chosen]
        lines += [f'    <Reference Include="{escape(r)}" Private="false" />' for r in refs]
        lines += ["  </ItemGroup>", "</Project>", ""]
        write_text(os.path.join(pdir, name + ".csproj"), "\n".join(lines))
        projects.append(name)

    if docs:
        projects.append(generate_doc_snippets(vdir, chosen, defines, dlls, engine + (editor if editor_visible else [])))

    lines = ['<Project Sdk="Microsoft.NET.Sdk">',
             "  <PropertyGroup><TargetFramework>netstandard2.1</TargetFramework>"
             "<EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>",
             "  <ItemGroup>"]
    lines += [f'    <ProjectReference Include="{p}/{p}.csproj" />' for p in projects]
    lines += ["  </ItemGroup>", "</Project>", ""]
    os.makedirs(vdir, exist_ok=True)
    write_text(os.path.join(vdir, "All.csproj"), "\n".join(lines))
    skipped = sorted(set(candidates) - set(chosen))
    return os.path.join(vdir, "All.csproj"), projects, skipped, dropped


def generate_doc_snippets(vdir, chosen, defines, dlls, unity_refs):

    # Documentation snippets (README.md, Documentation~): one generated file per fenced csharp block,
    # compiled against every module so a documented API that does not exist fails the build (#232).
    # UniTask snippets (<!-- snippet: requires unitask -->) compile when UniTask was fetched (#621).
    available = {"unitask"} if "UniTask" in chosen and "TurboHTTP.UniTask" in chosen else set()
    files, skipped, _ = doc_snippets.write_project_sources(os.path.join(vdir, DOC_ASSEMBLY, "src"), available)
    for sn, reason in skipped:
        print(f"  doc snippet not compiled: {sn.path}:{sn.line}: {reason}")
    pdir = os.path.join(vdir, DOC_ASSEMBLY)
    doc_refs = sorted(n for n, a in chosen.items()
                      if not n.startswith("TurboHTTP.Samples.") and not a.get("_tests")
                      and n not in TEST_RUNNER_ASMDEFS)
    lines = [
        '<Project Sdk="Microsoft.NET.Sdk">',
        f'  <Import Project="{escape(os.path.join(CI, "Shadow.props"))}" />',
        "  <PropertyGroup>",
        f"    <AssemblyName>{DOC_ASSEMBLY}</AssemblyName>",
        f"    <DefineConstants>$(DefineConstants);{';'.join(sorted(defines))}</DefineConstants>",
        # Snippets are illustrations: unused locals and async methods without await are fine.
        "    <RunAnalyzers>false</RunAnalyzers>",
        "    <NoWarn>$(NoWarn);CS0168;CS0219;CS1998;CS8321;CS0162;CS0649;CS0414</NoWarn>",
        "  </PropertyGroup>",
        "  <ItemGroup>",
    ]
    lines += [f'    <Compile Include="{escape(s)}" />' for s in files]
    lines += [f'    <ProjectReference Include="../{r}/{r}.csproj" />' for r in doc_refs]
    lines += [f'    <Reference Include="{escape(os.path.join(dlls, d))}" Private="false" />' for d in unity_refs]
    lines += ["  </ItemGroup>", "</Project>", ""]
    write_text(os.path.join(pdir, DOC_ASSEMBLY + ".csproj"), "\n".join(lines))
    return DOC_ASSEMBLY


def build(project):
    proc = subprocess.run(["dotnet", "build", project, "-nologo", "-v:q", "-clp:NoSummary",
                           "-p:TreatWarningsAsErrors=false"], capture_output=True, text=True)
    diags = []
    for line in (proc.stdout + proc.stderr).splitlines():
        m = DIAG.match(line.strip())
        if m:
            diags.append(m.groupdict())
    return proc.returncode, diags, proc.stdout + proc.stderr


def baseline_key(d):
    path = os.path.relpath(os.path.abspath(d["file"]), ROOT)
    try:
        with open(os.path.join(ROOT, path), encoding="utf-8-sig") as f:
            text = f.read().splitlines()[int(d["line"]) - 1].strip()
    except (OSError, IndexError):
        text = ""
    return f"{d['rule']}|{path}|{text}"


def run_variants(variants, asmdefs, dlls, out=OUT, precompiled=None, tests=True, docs=True, packages=None,
                 required=None, test_define=None):
    """Generates and builds each variant; returns (failed, ratchet warning keys, errors).

    required maps a variant to the assemblies it must build (main() passes REQUIRED_ASSEMBLIES; the Tests/
    entries apply only when tests are built)."""
    found = collections.Counter()
    failed = False
    all_errors = []
    for v in variants:
        project, projects, skipped, dropped = generate(v, asmdefs, dlls, out, precompiled, tests, docs, packages,
                                                        test_define)
        _, added, removed = DEFINE_VARIANTS.get(v, (v, [], []))
        print(f"shadow_build[{v}]: {len(projects)} assemblies (skipped: {', '.join(skipped) or 'none'})"
              + (f"; compile-only with {', '.join(added)}" if added else "")
              + (f"; compile-only without {', '.join(removed)}" if removed else ""))
        for name, missing in dropped:
            # A silently skipped assembly would hide every error in it (e.g. all of Tests/Runtime).
            failed = True
            all_errors.append({"file": "", "line": "0", "rule": "DROPPED", "msg": name})
            print(f"  error DROPPED {name}: references not built in [{v}]: {', '.join(missing)}")
        for name in (required or {}).get(v, []):
            if name not in projects and (tests or ".Tests." not in name):
                failed = True
                all_errors.append({"file": "", "line": "0", "rule": "MISSING", "msg": name})
                print(f"  error MISSING {name}: [{v}] must build it (REQUIRED_ASSEMBLIES)")
        code, diags, output = build(project)
        errors = [d for d in diags if d["kind"] == "error"]
        all_errors += errors
        if code != 0 or errors:
            failed = True
            shown = errors or [{"file": "", "line": "0", "rule": "BUILD", "msg": output[-3000:]}]
            for d in shown[:50]:
                print(f"  error {d['rule']} {os.path.relpath(d['file'], ROOT) if d['file'] else ''}:{d['line']} {d['msg']}")
        variant_keys = collections.Counter()
        seen = set()
        for d in diags:
            if d["kind"] != "warning" or v in DEFINE_VARIANTS:  # opt-in variants: compile errors only (#898)
                continue
            rel = os.path.relpath(os.path.abspath(d["file"]), ROOT)
            if rel.startswith(("..", ".build", ".tools")) or rel.startswith(VENDORED) or rel.endswith(".md"):
                continue
            if rel.startswith(tuple(t + os.sep for t in TEST_DIRS)):
                continue  # tests: compile errors only (#297), no warning ratchet
            # MSBuild prints each diagnostic once per project that reports it; dedupe exact repeats.
            ident = (d["file"], d["line"], d["rule"], d["msg"])
            if ident in seen:
                continue
            seen.add(ident)
            variant_keys[baseline_key(d)] += 1
        for k, n in variant_keys.items():
            found[k] = max(found[k], n)
    return failed, found, all_errors


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--variant", default="editor", choices=ALL_VARIANTS + ON_DEMAND_VARIANTS + ["all"])
    ap.add_argument("--update-baseline", action="store_true")
    ap.add_argument("--no-tests", action="store_true",
                    help="skip the Tests/ asmdefs (for tools that only need the runtime assemblies)")
    ap.add_argument("--test-define", action="store_true",
                    help="with --no-tests: still define UNITY_INCLUDE_TESTS, as Unity does for every assembly of a test build")
    ap.add_argument("--no-unitask", action="store_true",
                    help="do not fetch UniTask (offline); the UniTask adapters are then not built")
    args = ap.parse_args()

    dlls = unity_dlls()
    asmdefs = load_asmdefs()
    precompiled = None
    if not args.no_tests:
        framework, precompiled = test_framework(dlls)
        if framework is None:
            sys.exit(f"shadow_build: {NUNIT_PACKAGE} / {TEST_FRAMEWORK_PACKAGE} not found in "
                     f"{' or '.join(package_tarball_dirs(dlls))}; run Tools~/ci/fetch-unity-dlls.sh "
                     "(it completes an older cache), or pass --no-tests")
        asmdefs.update(framework)
    packages = {}
    # The UniTask adapters (#311) build with the tests: --no-tests (interop, soak, fuzz) stays network-free.
    if not args.no_tests and not args.no_unitask:
        try:
            package_dir = unitask_pin.fetch()
        except unitask_pin.PinError as e:
            sys.exit(f"shadow_build: UniTask {unitask_pin.TAG}: {e}\n"
                     "  (offline: pass --no-unitask; the UniTask adapters are then not compiled)")
        asmdefs.update(unitask_package(package_dir))
        packages[unitask_pin.PACKAGE] = unitask_pin.TAG
    elif not args.no_tests:
        print("shadow_build: --no-unitask: TurboHTTP.UniTask, TurboHTTP.UniTask.WebSocket and "
              "TurboHTTP.Tests.UniTask are not compiled")
    variants = ALL_VARIANTS if args.variant == "all" else [args.variant]
    failed, found, _ = run_variants(variants, asmdefs, dlls, precompiled=precompiled, tests=not args.no_tests,
                                    packages=packages, required=REQUIRED_ASSEMBLIES,
                                    test_define=not args.no_tests or args.test_define)

    if args.update_baseline:
        with open(BASELINE, "w") as f:
            f.write("# Accepted analyzer warnings (rule|file|source line). Generated by\n"
                    "# Tools~/ci/shadow_build.py --update-baseline; shrink it, never grow it casually.\n")
            for k in sorted(found.elements()):
                f.write(k + "\n")
        print(f"shadow_build: baseline updated ({sum(found.values())} entries)")
        return 1 if failed else 0

    base = collections.Counter(l.rstrip("\n") for l in open(BASELINE) if l.strip() and not l.startswith("#")) \
        if os.path.exists(BASELINE) else collections.Counter()
    new = found - base
    stale = base - found
    for k in sorted(new.elements()):
        rule, path, text = k.split("|", 2)
        print(f"  new warning {rule} {path}: {text}")
    if stale and args.variant == "all":
        print(f"shadow_build: {sum(stale.values())} baseline entries no longer occur; "
              "run with --update-baseline to shrink the baseline")
    if new:
        print(f"shadow_build: {sum(new.values())} new analyzer warning(s); fix them "
              "(see .editorconfig / Tools~/ci/BannedSymbols.txt for why each rule exists)")
    return 1 if failed or new else 0


if __name__ == "__main__":
    sys.exit(main())
