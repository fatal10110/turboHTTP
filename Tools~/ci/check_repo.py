#!/usr/bin/env python3
"""Repository invariants that Unity, the asmdef graph or packaging rely on.

Checks (all on git-tracked files):
  meta      every asset Unity imports has a sibling .meta; no orphan .meta; GUIDs unique
  asmdef    assembly dependency graph follows the module rules in Development~/docs/agents/architecture.md;
            each assembly keeps its expected autoReferenced, defineConstraints and include/excludePlatforms
            (ASMDEF_EXPECTED), TurboHTTP.Complete references exactly COMPLETE_REFS, every Tests/ asmdef is
            constrained to UNITY_INCLUDE_TESTS, a TURBOHTTP_UNITASK constraint comes with its versionDefines
            entry, and an assembly builds on no platform an assembly it references excludes (#877)
  json      every .json/.asmdef parses; package.json has the required UPM fields
  unitynunit  tests use only what Unity 2022.3's NUnit (com.unity.ext.nunit 1.0.6) provides; PR CI
            cannot compile the Unity test assemblies without a license, so this is the only guard. Nor does
            a test wait with `.GetAwaiter().GetResult()` outside Tests/Runtime/AssertAsync.cs (#896): it has no
            bound, so a body that never completes blocks the Unity main thread and ends the run. Use
            AssertAsync.Run/Wait; a wait that has to stay (a synchronous stream double, an allocation-measured
            call) says so in a `// blocking-ok: <reason>` comment on its line or the line above it
  ignores   every skipped test says why: Assert.Ignore/Assert.Inconclusive/[Ignore] carry an issue reference
            (#123) or the [env] marker (TestRequirements.IgnoreEnvironment adds it) in their message (#190)
  reflect   no runtime code names a TurboHTTP type by assembly-qualified string (a by-name lookup
            that managed stripping breaks); modules reach each other through registration APIs (#186)
  coreapi   the public types declared under Runtime/Core match Tools~/ci/api-baseline/core-public-types.txt
            and stay within the cap (#77): a new public Core type fails until the baseline lists it; a type
            split into partial declarations counts once (#1847)
  docs      README.md and Documentation~ name no removed middleware API (*Middleware types, Middlewares,
            the request-level SendAsync()), their fenced csharp blocks parse (snippet directives), and every
            Samples~ folder ships an asmdef that package.json lists (#232, #98); the snippets and samples
            compile in the shadow build
  il2cppfilter  in a try statement with an exception filter (`catch ... when`), only the last catch clause
            throws: IL2CPP (Unity 2021.3) emits the clauses of such a try as nested C++ try blocks, so an
            exception thrown or rethrown by an earlier clause is caught by a later clause of the same try (#320).
            A clause whose body awaits is exempt (the compiler runs its body after the try)
  cecilconst  no C# that reaches a player declares a `const` of a constructed generic or array type (only null fits
            one): the Mono.Cecil of Unity 2022.3 cannot read such a local constant from the portable PDB, so UnityLinker
            crashes and no IL2CPP player builds (#1898). The Editor and CI do not run the linker. Fields are rejected
            too: they are harmless, but a text check cannot tell them from locals. Not seen: a generic type behind a
            `using` alias, or named inside its own generic class without type arguments
  swallowedassert  no test try block that asserts is followed by a catch (Exception) or bare catch that drops what
            it caught: NUnit's AssertionException is an Exception, so such a catch turns a failing assertion into a
            pass (#893). A clause with a `when` filter, a throw, an assertion, or a use of the caught variable passes
  delayassert  no fixed `await Task.Delay(...)` statement in Tests/ is followed by an assertion before the next
            await or the end of its block (#895): wait for the event (a frame, a completion source), poll with
            TestWait.UntilAsync, or drive the next deterministic step. A measurement window or a must-not-happen
            window with no observable event says so in a `// delay-ok: <reason>` comment on the line of the
            delay or the line above it
  logassert  no test under Tests/Runtime names LogAssert.NoUnexpectedReceived (#1721): it also fails on a [Log]
            line from another thread, such as the device runner's heartbeat; use ErrorLogRecorder
  poolbaseline  a test class that reads ByteArrayPool.GetDiagnostics() in a file that names ActiveCount runs pending
            finalizers first (#1988): PoolLeakCheck.DrainFinalizers (or Begin/BeginRecordingRents) in its [SetUp] or
            earlier in the same member, or the PoolLeakCheckedFixture base. The count is process-wide and drops when a
            finalizer abandons an array of an earlier test. Not seen: a [SetUp] behind an #if that Unity does not define
  playerdata  no test data that an IL2CPP player changes (#1514, #1906): no string literal with a lone surrogate
            (the player does not keep it; write `new string((char)0xD800, 1)`) in code that reaches a player, and no
            [TestCase]/[Values] string under Tests/ that ends in a NUL (the player drops it; move the string out of the
            attribute, where a literal keeps it). A NUL before another character survives. Not seen: a constant char
            concatenated to a string (`"x" + (char)0xD800`, `"x" + '\\uD800'`), which the compiler folds into a literal
            with the surrogate; a surrogate or NUL that reaches the attribute through a named constant or is written
            unescaped. Not checked: a TestCaseSource method that stripping removes, which text alone cannot tell from
            one it keeps
  native    every DllImport("__Internal") resolves to a native plugin under Plugins/, and on each player
            platform the plugin importer (platforms + define constraints) includes the plugin exactly when
            the managed #if guard compiles its callers (#176): a caller without the plugin fails the
            Xcode link, a plugin without a caller ships dead native code. Unity 2021.3 ignores a native
            plugin's importer define constraints, so a plugin (.androidlib folders included) with one must
            be listed in GatedPluginPaths of Editor/TurboHttpBackgroundPluginGate.cs, which applies exactly
            its Define, and every listed path must be such a plugin (#877). The SecTrust evaluation written twice (the iOS
            bridge and MacSecTrustVerifier.cs) must keep the same result codes (#278), errSec mapping, SecPolicy*/
            SecTrust* calls with their arguments and certificate size cap; only the macOS test-anchor calls differ (#920).
            A guard or branch added around these on one side is not seen

  namespace  every namespace in Runtime/ and Editor/ C# is its owning assembly's name or a child of it
            (architecture.md "Namespaces are TurboHTTP.<Module>"), except the reasoned NAMESPACE_EXCEPTIONS (#809)

Usage: Tools~/ci/check_repo.py [meta|asmdef|json|unitynunit|ignores|reflect|il2cppfilter|cecilconst|playerdata|swallowedassert|delayassert|logassert|poolbaseline|coreapi|native|docs|namespace ...]   (default: all)
"""
import collections
import json
import os
import re
import subprocess
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import unitask_pin  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

# Top-level entries Unity would import but that are not meant to ship. Empty since #6 renamed
# the internal docs folder to `Development~` (hidden from Unity like every `~` or dot folder).
META_EXEMPT_TOP = set()

# Allowed references per assembly (Development~/docs/agents/architecture.md, "Assemblies and allowed references"). Anything not listed here may
# reference only TurboHTTP.Core. Expanding an entry needs a documented architecture decision.
ALLOWED_REFS = {
    "TurboHTTP.Core": set(),
    "TurboHTTP.Transport.BouncyCastle": {"TurboHTTP.Core", "TurboHTTP.Transport", "TurboHTTP.SecureProtocol"},
    "TurboHTTP.SecureProtocol": set(),  # vendored BouncyCastle (Runtime/Transport/BouncyCastle/Lib), self-contained
    "TurboHTTP.WebSocket.Transport": {"TurboHTTP.Core", "TurboHTTP.WebSocket", "TurboHTTP.Transport"},
    "TurboHTTP.Unity.WebSocket": {"TurboHTTP.Core", "TurboHTTP.WebSocket", "TurboHTTP.Unity"},
    "TurboHTTP.UniTask": {"TurboHTTP.Core", "UniTask"},
    # The opt-in System.Text.Json IJsonSerializer adapter (#1036); it sees System.Text.Json.dll as an auto-referenced plugin.
    "TurboHTTP.JSON.SystemTextJson": {"TurboHTTP.Core", "TurboHTTP.JSON"},
    "TurboHTTP.UniTask.WebSocket": {"TurboHTTP.Core", "TurboHTTP.WebSocket", "UniTask"},  # split out of TurboHTTP.UniTask (#116)
    "TurboHTTP.Editor": {"TurboHTTP.Core", "TurboHTTP.Observability"},
    # The bundled Public Suffix List registers its matcher with the cookie jar at startup; Middleware never
    # references it, and TurboHTTP.Complete leaves it out (#772).
    "TurboHTTP.PublicSuffix": {"TurboHTTP.Core", "TurboHTTP.Middleware"},
    "TurboHTTP.Complete": None,  # aggregation assembly: exactly COMPLETE_REFS (checked separately)
    "TurboHTTP.Tests.Runtime": None,
    "TurboHTTP.Tests.PublicApi": None,  # no InternalsVisibleTo grant: sees what a customer sees (#76)
    # What a project that sets TURBOHTTP_NO_BOOTSTRAP calls itself; never references TurboHTTP.Complete (#874).
    "TurboHTTP.Tests.NoBootstrap": {"TurboHTTP.Core", "TurboHTTP.Transport", "TurboHTTP.WebSocket",
                                    "TurboHTTP.WebSocket.Transport", "TurboHTTP.JSON", "TurboHTTP.Unity"},
    "TurboHTTP.Tests.Editor": None,
    "TurboHTTP.Tests.UniTask": None,  # compiled only with com.cysharp.unitask installed
    "TurboHTTP.Tests.JSON.SystemTextJson": None,  # compiled only with TURBOHTTP_USE_SYSTEM_TEXT_JSON (#1036)
    # The player smoke's HTTP/2 rows (Tools~/unity/player-smoke/H2Rows, never shipped), #1210.
    "TurboHTTP.PlayerSmoke.H2": {"TurboHTTP.Core", "TurboHTTP.Transport"},
}
# TurboHTTP.Complete's exact references (architecture.md, TurboHTTP.Complete row): every runtime module
# except the opt-in Transport.BouncyCastle, UniTask and UniTask.WebSocket (#877).
COMPLETE_REFS = {
    "TurboHTTP.Core", "TurboHTTP.Transport", "TurboHTTP.WebSocket", "TurboHTTP.WebSocket.Transport",
    "TurboHTTP.Unity.WebSocket", "TurboHTTP.Retry", "TurboHTTP.Cache", "TurboHTTP.Auth", "TurboHTTP.Observability",
    "TurboHTTP.Files", "TurboHTTP.Unity", "TurboHTTP.Testing", "TurboHTTP.RateLimit", "TurboHTTP.JSON",
    "TurboHTTP.Middleware", "TurboHTTP.Parallel",
}
# Who sees an assembly and when Unity compiles it (#877): name -> (autoReferenced, defineConstraints,
# includePlatforms, excludePlatforms). PR CI has no Unity, so this mirrors Tests/Editor/ModuleAutoReferenceTests.cs
# and BackgroundPluginPackagingTests.cs: user-facing modules are visible to Assembly-CSharp, the opt-in ones
# (Testing, BouncyCastle) stay explicit, BouncyCastle (the glue and the vendored SecureProtocol library, #870)
# and the UniTask adapters compile only with their define, socket assemblies skip WebGL. Every Runtime/,
# Editor/ and Tests/ asmdef needs an entry (the SecureProtocol asmdef included: it is TurboHTTP-owned and kept
# by the re-vendor sync, so its settings are ours to check; the vendored code is not). Samples~ asmdefs are
# customer copies checked by the sample rules in check_asmdef and check_docs instead.
_WEBGL = ["WebGL"]
ASMDEF_EXPECTED = {
    "TurboHTTP.Core": (True, [], [], []),
    "TurboHTTP.Transport": (True, [], [], _WEBGL),
    "TurboHTTP.PlayerSmoke.H2": (True, [], [], _WEBGL),  # player smoke only (Tools~/unity/player-smoke/H2Rows)
    "TurboHTTP.Transport.BouncyCastle": (False, ["TURBOHTTP_BOUNCYCASTLE"], [], _WEBGL),
    "TurboHTTP.SecureProtocol": (False, ["TURBOHTTP_BOUNCYCASTLE"], [], _WEBGL),
    "TurboHTTP.WebSocket": (True, [], [], []),
    "TurboHTTP.WebSocket.Transport": (True, [], [], _WEBGL),
    "TurboHTTP.Unity.WebSocket": (True, [], [], []),
    "TurboHTTP.Unity": (True, [], [], []),
    "TurboHTTP.UniTask": (True, ["TURBOHTTP_UNITASK"], [], []),
    "TurboHTTP.UniTask.WebSocket": (True, ["TURBOHTTP_UNITASK"], [], []),
    "TurboHTTP.Auth": (True, [], [], []),
    "TurboHTTP.Cache": (True, [], [], []),
    "TurboHTTP.Files": (True, [], [], []),
    "TurboHTTP.JSON": (True, [], [], []),
    "TurboHTTP.JSON.SystemTextJson": (True, ["TURBOHTTP_USE_SYSTEM_TEXT_JSON"], [], []),  # opt-in adapter (#1036)
    "TurboHTTP.Middleware": (True, [], [], []),
    "TurboHTTP.PublicSuffix": (False, ["!TURBOHTTP_NO_PUBLIC_SUFFIX_LIST"], [], []),  # on by default, opt-out define (#772)
    "TurboHTTP.Observability": (True, [], [], []),
    "TurboHTTP.Parallel": (True, [], [], []),
    "TurboHTTP.RateLimit": (True, [], [], []),
    "TurboHTTP.Retry": (True, [], [], []),
    "TurboHTTP.Testing": (False, [], [], []),
    "TurboHTTP.Complete": (True, ["!TURBOHTTP_NO_BOOTSTRAP"], [], _WEBGL),  # on by default, opt-out define (#874)
    "TurboHTTP.Editor": (False, [], ["Editor"], []),
    "TurboHTTP.Tests.Editor": (False, ["UNITY_INCLUDE_TESTS"], ["Editor"], []),
    # Tests.Runtime uses TurboHTTP.Complete and Tests.PublicApi uses Tests.Runtime, so both leave with it (#874).
    "TurboHTTP.Tests.Runtime": (False, ["UNITY_INCLUDE_TESTS", "!TURBOHTTP_NO_BOOTSTRAP"], [], _WEBGL),
    "TurboHTTP.Tests.PublicApi": (False, ["UNITY_INCLUDE_TESTS", "!TURBOHTTP_NO_BOOTSTRAP"], [], _WEBGL),
    "TurboHTTP.Tests.NoBootstrap": (False, ["UNITY_INCLUDE_TESTS"], [], _WEBGL),
    "TurboHTTP.Tests.UniTask": (False, ["UNITY_INCLUDE_TESTS", "TURBOHTTP_UNITASK"], [], _WEBGL),
    "TurboHTTP.Tests.JSON.SystemTextJson": (False, ["UNITY_INCLUDE_TESTS", "TURBOHTTP_USE_SYSTEM_TEXT_JSON"], [], []),
}
# A define constraint a package's versionDefines must supply, or the assembly never compiles.
# TURBOHTTP_USE_SYSTEM_TEXT_JSON: the UnityNuGet registry publishes the System.Text.Json NuGet package as the UPM
# package org.nuget.system.text.json; a project that adds the DLL by hand sets the define itself (#1036).
VERSION_DEFINES = {"TURBOHTTP_UNITASK": ("com.cysharp.unitask", "2.0.0"),
                   "TURBOHTTP_USE_SYSTEM_TEXT_JSON": ("org.nuget.system.text.json", "8.0.0")}
UNSAFE_ALLOWED = {"TurboHTTP.Transport"}
# Assemblies that compile without UnityEngine/UnityEditor (the non-Unity harnesses under Tools~ load them on plain .NET).
# Core, Observability, Unity and the Unity/UniTask adapters use the engine and are not listed (#866).
ENGINE_FREE = {"TurboHTTP.Transport", "TurboHTTP.SecureProtocol", "TurboHTTP.JSON", "TurboHTTP.JSON.SystemTextJson", "TurboHTTP.WebSocket", "TurboHTTP.WebSocket.Transport",
               "TurboHTTP.Auth", "TurboHTTP.Cache", "TurboHTTP.Files", "TurboHTTP.Middleware", "TurboHTTP.RateLimit",
               "TurboHTTP.Parallel", "TurboHTTP.Retry", "TurboHTTP.Testing"}
# Shipped code (Runtime/, Editor/) whose namespace is neither its owning assembly's name nor a child of it (#809).
# Keyed by (file, namespace); each entry needs a reason, and an entry the file no longer declares is reported.
NAMESPACE_EXCEPTIONS = {
    ("Runtime/Core/HappyEyeballsOptions.cs", "TurboHTTP.Transport.Connection"):
        "public Core type; moving it to TurboHTTP.Core is source-breaking and waits for the v1.2 API-break window (#1607)",
    ("Runtime/Bootstrap/JsonUtilitySerializer.cs", "TurboHTTP.JSON"):
        "public JSON serializer over UnityEngine.JsonUtility; it lives in TurboHTTP.Complete because TurboHTTP.JSON "
        "is engine-free, and keeps the JSON namespace (architecture.md, #271)",
    ("Runtime/Bootstrap/TurboHttpBootstrap.cs", "TurboHTTP"):
        "startup defaults of the TurboHTTP.Complete aggregate, which is not a module and has no namespace of its own (#216)",
    ("Runtime/UniTask.WebSocket/WebSocketUniTaskExtensions.cs", "TurboHTTP.UniTask"):
        "split out of TurboHTTP.UniTask (#116) and keeps its root namespace, so one using covers both adapters (architecture.md)",
    ("Runtime/Transport/Internal/ModuleInitializerAttribute.cs", "System.Runtime.CompilerServices"):
        "polyfill: the C# compiler recognizes [ModuleInitializer] only in this namespace",
}


def tracked():
    # cwd=ROOT locates the repository; the hook's GIT_INDEX_FILE (partial commit) stays so the staged tree is checked.
    env = unitask_pin.clean_git_env(keep=("GIT_INDEX_FILE",))
    out = subprocess.run(["git", "ls-files", "-z"], cwd=ROOT, env=env, capture_output=True, check=True).stdout
    return [p for p in out.decode().split("\0") if p and os.path.exists(os.path.join(ROOT, p))]


def unity_imported(path):
    parts = path.split("/")
    if parts[0] in META_EXEMPT_TOP:
        return False
    return not any(p.startswith(".") or p.endswith("~") for p in parts)


def check_meta(files):
    errors = []
    files_set = set(files)
    assets = set()
    for f in files:
        if not unity_imported(f) or f.endswith(".meta"):
            continue
        assets.add(f)
        parts = f.split("/")
        for i in range(1, len(parts)):
            assets.add("/".join(parts[:i]))
    for a in sorted(assets):
        if a + ".meta" not in files_set:
            errors.append(f"meta: missing {a}.meta (commit the .meta Unity generated, or run Tools~/ci/gen_meta.py)")
    guids = {}
    for f in files:
        if not f.endswith(".meta") or not unity_imported(f):
            continue
        if f[:-5] not in assets:
            errors.append(f"meta: orphan {f} (asset removed or renamed without its .meta)")
        m = re.search(r"^guid: ([0-9a-f]{32})$", open(os.path.join(ROOT, f)).read(), re.M)
        if not m:
            errors.append(f"meta: {f} has no guid")
        elif m.group(1) in guids:
            errors.append(f"meta: duplicate guid {m.group(1)} in {f} and {guids[m.group(1)]}")
        else:
            guids[m.group(1)] = f
    return errors


def asmdef_platforms(a):
    """(includePlatforms, excludePlatforms) as sets; Unity uses one or the other."""
    return set(a.get("includePlatforms") or []), set(a.get("excludePlatforms") or [])


def check_asmdef_settings(f, a):
    """autoReferenced, defineConstraints, platforms and versionDefines of one non-sample asmdef (#877)."""
    errors = []
    name = a["name"]
    constraints = a.get("defineConstraints") or []
    if f.startswith("Tests/") and "UNITY_INCLUDE_TESTS" not in constraints:
        errors.append(f"asmdef: {f} must keep defineConstraints UNITY_INCLUDE_TESTS (test code never reaches a player)")
    for define in constraints:
        package = VERSION_DEFINES.get(define)
        if package and not any(v.get("define") == define and v.get("name") == package[0]
                               and v.get("expression") == package[1] for v in a.get("versionDefines") or []):
            errors.append(f"asmdef: {name} is constrained to {define} but has no versionDefines entry "
                          f"{{name: {package[0]}, expression: {package[1]}, define: {define}}}; it would never compile")
    expected = ASMDEF_EXPECTED.get(name)
    if expected is None:
        return errors + [f"asmdef: {f} ({name}) has no ASMDEF_EXPECTED entry in Tools~/ci/check_repo.py; add its "
                         "autoReferenced, defineConstraints and platforms there"]
    auto, want_constraints, include, exclude = expected
    if a.get("autoReferenced", True) is not auto:
        errors.append(f"asmdef: {name} must keep autoReferenced: {str(auto).lower()}")
    if sorted(constraints) != sorted(want_constraints):
        errors.append(f"asmdef: {name} must keep defineConstraints {want_constraints} (has {constraints})")
    if asmdef_platforms(a) != (set(include), set(exclude)):
        errors.append(f"asmdef: {name} must keep includePlatforms {include} and excludePlatforms {exclude} "
                      f"(has {a.get('includePlatforms') or []} and {a.get('excludePlatforms') or []})")
    return errors


def check_reference_platforms(asmdefs):
    """An assembly must not build on a platform where an assembly it references is not built (#877)."""
    errors = []
    for f, a in sorted(asmdefs.items()):
        inc, exc = asmdef_platforms(a)
        for r in a.get("references") or []:
            target = next((t for t in asmdefs.values() if t["name"] == r), None)
            if target is None:
                continue  # Unity's TestRunner assemblies, UniTask
            r_inc, r_exc = asmdef_platforms(target)
            if r_inc and not (inc and inc <= r_inc):
                errors.append(f"asmdef: {a['name']} references {r}, which builds only for {sorted(r_inc)}; "
                              f"set includePlatforms to a subset of it")
            missing = sorted((inc & r_exc) if inc else (r_exc - exc))
            if missing:
                errors.append(f"asmdef: {a['name']} references {r}, which excludes {missing}; exclude them too")
    return errors


def check_asmdef(files):
    errors = []
    settings_checked = {}
    for f in files:
        if not f.endswith(".asmdef"):
            continue
        a = json.load(open(os.path.join(ROOT, f), encoding="utf-8-sig"))
        name, refs = a["name"], a.get("references") or []
        if not f.startswith("Samples~/"):
            errors += check_asmdef_settings(f, a)
            settings_checked[f] = a
        if name == "TurboHTTP.Complete" and (set(refs) != COMPLETE_REFS or len(refs) != len(set(refs))):
            errors.append(f"asmdef: TurboHTTP.Complete must reference exactly {sorted(COMPLETE_REFS)} "
                          f"(missing {sorted(COMPLETE_REFS - set(refs))}, extra {sorted(set(refs) - COMPLETE_REFS)}; "
                          "see the TurboHTTP.Complete row of Development~/docs/agents/architecture.md)")
        for r in refs:
            if r.startswith("GUID:"):
                errors.append(f"asmdef: {f} uses a GUID reference ({r}); use the assembly name")
        allowed = ALLOWED_REFS.get(name, {"TurboHTTP.Core"})
        if f.startswith("Samples~/"):
            # Samples show customer code: any shipped runtime module, never tests or editor tooling.
            allowed = None
            if not name.startswith("TurboHTTP.Samples."):
                errors.append(f"asmdef: {f} must be named TurboHTTP.Samples.<Name> (Package Manager import copies it into Assets)")
            for r in refs:
                if r.startswith("TurboHTTP.Tests") or r == "TurboHTTP.Editor" or r.startswith("UnityEngine.TestRunner"):
                    errors.append(f"asmdef: sample {name} must not reference {r}")
        if allowed is not None:
            for r in refs:
                if r not in allowed and r not in {"UnityEngine.TestRunner", "UnityEditor.TestRunner"}:
                    errors.append(f"asmdef: {name} must not reference {r} (allowed: {sorted(allowed) or 'nothing'}; "
                                  "see Development~/docs/agents/architecture.md)")
        if a.get("allowUnsafeCode") and name not in UNSAFE_ALLOWED:
            errors.append(f"asmdef: {name} enables allowUnsafeCode; only {sorted(UNSAFE_ALLOWED)} may")
        if name in ENGINE_FREE and not a.get("noEngineReferences"):
            errors.append(f"asmdef: {name} must keep noEngineReferences: true")
    for name in sorted(set(ASMDEF_EXPECTED) - {a["name"] for a in settings_checked.values()}):
        errors.append(f"asmdef: ASMDEF_EXPECTED lists {name}, but no asmdef declares it (remove or rename the entry)")
    return errors + check_reference_platforms(settings_checked)


def check_json(files):
    errors = []
    for f in files:
        if not f.endswith((".json", ".asmdef", ".asmref")):
            continue
        try:
            data = json.load(open(os.path.join(ROOT, f), encoding="utf-8-sig"))
        except ValueError as e:
            errors.append(f"json: {f}: {e}")
            continue
        if f == "package.json":
            for key in ("name", "version", "displayName", "unity", "description"):
                if not data.get(key):
                    errors.append(f"json: package.json is missing '{key}'")
            if not re.match(r"^[a-z0-9.-]+$", data.get("name", "")):
                errors.append("json: package.json name must be a lowercase reverse-domain id")
            for s in data.get("samples", []):
                if not os.path.isdir(os.path.join(ROOT, s.get("path", ""))):
                    errors.append(f"json: package.json sample path {s.get('path')} does not exist")
            raw = json.dumps(data).lower()
            for placeholder in ("yourcompany", "your name", "custom/dual"):
                if placeholder in raw:
                    errors.append(f"json: package.json still has the placeholder '{placeholder}'")
            try:
                with open(os.path.join(ROOT, "CHANGELOG.md"), encoding="utf-8") as cl:
                    headings = re.findall(r"^## \[([^\]]+)\]", cl.read(), re.M)
            except OSError:
                headings = []
            # "Unreleased" is the Keep a Changelog heading for changes after the packaged version; the
            # first versioned heading must still match package.json.
            versioned = [h for h in headings if h.lower() != "unreleased"]
            if versioned and versioned[0] != data.get("version"):
                errors.append(
                    f"json: package.json version {data.get('version')} differs from the top versioned CHANGELOG entry {versioned[0]}")
    return errors


# APIs missing from Unity 2022.3's NUnit (checked against com.unity.ext.nunit 1.0.6's nunit.framework.dll).
UNITY_NUNIT_MISSING = [
    # Any position in an attribute list: [NonParallelizable], [TestFixture, NonParallelizable], [...Attribute].
    (re.compile(r"\[[^\]]*?\b(?:[\w.]+\.)?NonParallelizable(?:Attribute)?\b"), "[NonParallelizable] (Unity runs tests serially; drop it)"),
    (re.compile(r"\bAssert\.(?:ThrowsAsync|CatchAsync|ThatAsync)\b"), "Assert.*Async (use AssertAsync.ThrowsAsync)"),
    (re.compile(r"\bAssert\.Multiple\b"), "Assert.Multiple"),
]
ASYNC_TASK_METHOD = re.compile(
    # Task, Task<T> (nested generics and tuples included) and ValueTask returns; generic methods too.
    r"(?:(?:public|internal|private|protected|static|virtual|override|new)\s+)*async\s+(?:Value)?Task(?:<[\w\s,.<>\[\]?()]*>)?\s+\w+\s*(?:<[^>(]*>)?\s*\(")
TEST_ATTRIBUTE = re.compile(r"\[(?:[^\]]*[,\s(])?(?:Test|TestCase|TestCaseSource)(?:Attribute)?\b")


def _async_task_tests(text):
    """Offsets of async Task methods carrying a test attribute: the attributes are the text between the
    previous member boundary (';', '{' or '}' outside the attribute brackets) and the signature."""
    for m in ASYNC_TASK_METHOD.finditer(text):
        i, depth = m.start() - 1, 0
        while i >= 0:
            ch = text[i]
            if ch == "]":
                depth += 1
            elif ch == "[":
                depth -= 1
            elif ch in ";{}" and depth <= 0:
                break
            i -= 1
        if TEST_ATTRIBUTE.search(text[i + 1:m.start()]):
            yield m.start()


_BLOCKING_WAIT = re.compile(r"\.\s*GetAwaiter\s*\(\s*\)\s*\.\s*GetResult\s*\(\s*\)")
_BLOCKING_OK = re.compile(r"//\s*blocking-ok:\s*\S")
ASSERT_ASYNC = "Tests/Runtime/AssertAsync.cs"  # the bounded wait itself


def blocking_waits(src):
    """Line of every `.GetAwaiter().GetResult()` (one statement may split it over lines) without a
    `// blocking-ok: <reason>` comment on the line of its GetAwaiter or the line above."""
    if "GetResult" not in src:
        return []
    code, lines, found = _blank_cs_literals(src), src.split("\n"), []
    for m in _BLOCKING_WAIT.finditer(code):
        line = code.count("\n", 0, m.start()) + 1
        if not any(_BLOCKING_OK.search(lines[n - 1]) for n in (line, line - 1) if n > 0):
            found.append(line)
    return found


def check_unity_nunit(files):
    errors = []
    for f in files:
        if not (f.startswith("Tests/") and f.endswith(".cs")):
            continue
        text = open(os.path.join(ROOT, f), encoding="utf-8-sig").read()
        line = lambda pos: text.count("\n", 0, pos) + 1
        for pattern, what in UNITY_NUNIT_MISSING:
            for m in pattern.finditer(text):
                errors.append(f"unitynunit: {f}:{line(m.start())}: {what} does not exist in Unity's NUnit")
        for pos in _async_task_tests(text):
            errors.append(f"unitynunit: {f}:{line(pos)}: async Task test methods do not run in "
                          "Unity's NUnit; write a void test that wraps the body in AssertAsync.Run")
        for n in blocking_waits(text) if f != ASSERT_ASYNC else ():
            errors.append(f"unitynunit: {f}:{n}: .GetAwaiter().GetResult() waits without a bound, so a hang blocks "
                          "the whole run (#896); use AssertAsync.Run, or AssertAsync.Wait for a started task, or "
                          "justify a wait that must stay with `// blocking-ok: <reason>`")
    return errors


# Skipped tests must say why (#190): an issue reference ("#152"), the environment marker that
# TestRequirements.IgnoreEnvironment prefixes ("[env]"), or the constant that holds it.
_IGNORE_CALL = re.compile(r"\b(?:Assert\.Inconclusive|Assume\.\w+)\s*\(|(?<!\w)(?:\w+\.)*Ignore(?:Attribute)?\s*\(|\bIgnore(?:Reason)?\s*=(?!=)")
_IGNORE_BARE_ATTRIBUTE = re.compile(r"\[\s*(?:[\w.]+\.)?Ignore(?:Attribute)?\s*\]")
_IGNORE_REASON = re.compile(r"#\d+|\[env\]|\bEnvironmentIgnorePrefix\b")


def _ignore_argument(text, pos):
    """The source text of the call/attribute argument starting at pos (after the opening paren, or after '=')."""
    i, depth, n = pos, 1, len(text)
    in_attr_assign = text[pos - 1] != "("
    while i < n:
        c = text[i]
        if c == '"':
            verbatim = i > 0 and (text[i - 1] == "@" or text[i - 2:i] in ("$@", "@$"))
            i += 1
            while i < n:
                if text[i] == '"':
                    if verbatim and i + 1 < n and text[i + 1] == '"':
                        i += 2
                        continue
                    break
                if text[i] == "\\" and not verbatim:
                    i += 1
                i += 1
        elif c == "'":
            i += 1
            while i < n and text[i] != "'":
                i += 2 if text[i] == "\\" else 1
        elif in_attr_assign and c in ",;]":
            return text[pos:i]
        elif c == "(":
            depth += 1
        elif c == ")":
            depth -= 1
            if depth == 0 and not in_attr_assign:
                return text[pos:i]
        i += 1
    return text[pos:]


def check_ignores(files):
    errors = []
    for f in files:
        if not (f.startswith("Tests/") and f.endswith(".cs")):
            continue
        with open(os.path.join(ROOT, f), encoding="utf-8-sig") as fh:
            text = fh.read()
        line = lambda pos: text.count("\n", 0, pos) + 1
        for m in _IGNORE_CALL.finditer(text):
            start = text.rfind("\n", 0, m.start()) + 1
            if text[start:m.start()].lstrip().startswith("//"):
                continue
            if not _IGNORE_REASON.search(_ignore_argument(text, m.end())):
                errors.append(f"ignores: {f}:{line(m.start())}: skipped test without an issue reference (#123) or the [env] "
                              "marker; use TestRequirements.IgnoreEnvironment for a missing capability (#190)")
        for m in _IGNORE_BARE_ATTRIBUTE.finditer(text):
            errors.append(f"ignores: {f}:{line(m.start())}: [Ignore] without a reason (#190)")
    return errors


# "TurboHTTP.Some.Type, TurboHTTP.Assembly": the string Type.GetType needs to cross an assembly.
_QUALIFIED_TURBO_TYPE = re.compile(r'"TurboHTTP\.[A-Za-z0-9_.+]+,\s*TurboHTTP[A-Za-z0-9_.]*')


def check_reflect(files):
    errors = []
    for f in files:
        if not (f.startswith("Runtime/") and f.endswith(".cs")) or f.startswith("Runtime/Transport/BouncyCastle/Lib/"):
            continue
        path = os.path.join(ROOT, f)
        if not os.path.exists(path):
            continue
        for n, line in enumerate(open(path, encoding="utf-8-sig"), 1):
            if _QUALIFIED_TURBO_TYPE.search(line):
                errors.append(f"reflect: {f}:{n} names a TurboHTTP type by assembly-qualified string; "
                              "use a registration API instead (#186)")
    return errors


# Characters that cannot start a comment, string or char literal.
_PLAIN_CS = re.compile(r"""[^/"'@$]+""")


def _blank_cs_literals(src, literals=None):
    """Blanks comments, string and char literals (keeping newlines and offsets) so brace matching and
    keyword searches only see code. `literals` collects (offset, content) of every string literal that has
    escapes (not the verbatim ones)."""
    out, i, n = [], 0, len(src)
    while i < n:
        plain = _PLAIN_CS.match(src, i)
        if plain:
            out.append(plain.group(0))
            i = plain.end()
            continue
        c = src[i]
        if src.startswith("//", i):
            j = src.find("\n", i)
            j = n if j < 0 else j
            out.append(" " * (j - i))
            i = j
            continue
        if src.startswith("/*", i):
            j = src.find("*/", i + 2)
            j = n if j < 0 else j + 2
            out.append(re.sub(r"[^\n]", " ", src[i:j]))
            i = j
            continue
        verbatim = re.match(r'\$?@\$?"', src[i:i + 3])
        if verbatim:
            j = i + len(verbatim.group(0))
            while j < n and not (src[j] == '"' and src[j + 1:j + 2] != '"'):
                j += 2 if src[j] == '"' else 1
            out.append(re.sub(r"[^\n]", " ", src[i:j + 1]))
            i = j + 1
            continue
        if c == '"' or (c == "$" and src[i + 1:i + 2] == '"'):
            interpolated = c == "$"
            j, depth = i + (2 if interpolated else 1), 0
            while j < n:
                if src[j] == "\\":
                    j += 2
                    continue
                if interpolated and src[j] == "{":
                    if src[j + 1:j + 2] == "{":
                        j += 2
                        continue
                    depth += 1
                elif interpolated and src[j] == "}" and depth:
                    depth -= 1
                elif src[j] == '"' and not depth:
                    break
                j += 1
            if literals is not None:
                literals.append((i, src[i + (2 if interpolated else 1):j]))
            out.append(" " * (j + 1 - i))
            i = j + 1
            continue
        if c == "'":
            char = re.match(r"'(\\u[0-9a-fA-F]{4}|\\.|[^\\'])'", src[i:i + 8])
            if char:
                out.append(" " * len(char.group(0)))
                i += len(char.group(0))
                continue
        out.append(c)
        i += 1
    return "".join(out)


def _closing(code, i, open_ch, close_ch):
    depth = 0
    for j in range(i, len(code)):
        if code[j] == open_ch:
            depth += 1
        elif code[j] == close_ch:
            depth -= 1
            if depth == 0:
                return j
    return -1


def _skip_ws(code, i):
    while i < len(code) and code[i].isspace():
        i += 1
    return i


_THROWS = re.compile(r"\bthrow\b|\.Throw\(\)")
_AWAITS = re.compile(r"\bawait\b")


def il2cpp_filter_hazards(src):
    """(line, clause) of every catch clause that throws while a later clause of the same try statement
    can catch it under IL2CPP: the try has a `when` filter and the clause is not the last one."""
    code, hazards = _blank_cs_literals(src), []
    for m in re.finditer(r"\btry\b", code):
        i = _skip_ws(code, m.end())
        if i >= len(code) or code[i] != "{":
            continue
        k = _skip_ws(code, _closing(code, i, "{", "}") + 1)
        clauses = []
        while code.startswith("catch", k) and not re.match(r"\w", code[k + 5:k + 6]):
            start, k, filtered = k, _skip_ws(code, k + 5), False
            if code[k] == "(":
                k = _skip_ws(code, _closing(code, k, "(", ")") + 1)
            if code.startswith("when", k) and not re.match(r"\w", code[k + 4:k + 5]):
                k = _skip_ws(code, k + 4)
                k = _skip_ws(code, _closing(code, k, "(", ")") + 1)
                filtered = True
            if k >= len(code) or code[k] != "{":
                break
            end = _closing(code, k, "{", "}")
            if end < 0:
                break
            clauses.append((start, code[k:end + 1], filtered))
            k = _skip_ws(code, end + 1)
        if not any(filtered for _, _, filtered in clauses):
            continue
        for start, body, _ in clauses[:-1]:
            if _THROWS.search(body) and not _AWAITS.search(body):
                hazards.append((src.count("\n", 0, start) + 1, " ".join(src[start:src.find("{", start)].split())))
    return hazards


def check_il2cpp_filters(files):
    errors = []
    for f in files:
        if not (f.startswith(("Runtime/", "Tests/", "Editor/", "Samples~/")) and f.endswith(".cs")) or \
                f.startswith("Runtime/Transport/BouncyCastle/Lib/"):
            continue
        path = os.path.join(ROOT, f)
        if not os.path.exists(path):
            continue
        for line, clause in il2cpp_filter_hazards(open(path, encoding="utf-8-sig").read()):
            errors.append(f"il2cppfilter: {f}:{line}: `{clause}` throws, but its try has a `when` filter and a "
                          "later catch clause, which catches that exception under IL2CPP (#320); use one catch "
                          "clause (dispatch with if) or fold the pass-through into the next clause's filter")
    return errors


_CONST_DECLARATION = re.compile(r"\bconst\s+([^=;{}]+?)\s*\b(\w+)\s*=")


def cecil_const_hazards(src):
    """(line, type, name) of every const declaration of a constructed generic or array type."""
    if not _CONST_DECLARATION.search(src):
        return []
    return [(src.count("\n", 0, m.start()) + 1, " ".join(m.group(1).split()), m.group(2))
            for m in _CONST_DECLARATION.finditer(_blank_cs_literals(src)) if re.search(r"[<\[]", m.group(1))]


def check_cecil_consts(files):
    errors = []
    for f in files:
        # Vendored code is included: a re-vendor that brings one in breaks the player build as well.
        if not (f.startswith(("Runtime/", "Tests/", "Samples~/")) and f.endswith(".cs")) or f.startswith("Tests/Editor/"):
            continue
        path = os.path.join(ROOT, f)
        if not os.path.exists(path):
            continue
        for line, const_type, name in cecil_const_hazards(open(path, encoding="utf-8-sig").read()):
            errors.append(f"cecilconst: {f}:{line}: `const {const_type} {name}` crashes UnityLinker, so no IL2CPP player "
                          "builds (#1898); use an ordinary local, or cast null where it is passed")
    return errors


_CS_ESCAPE = re.compile(r"\\(?:u([0-9a-fA-F]{4})|U([0-9a-fA-F]{8})|x([0-9a-fA-F]{1,4})|(.))|([^\\])", re.S)
# Only a source with one of these escapes can hold a lone surrogate or a NUL, so only those are tokenized.
_PLAYER_DATA_PREFILTER = re.compile(r"\\(?:0|u0000|x0|u[dD][89a-fA-F]|x[dD][89a-fA-F]|U0000[dD])")
_TEST_DATA_ATTRIBUTE = re.compile(r"[\[,]\s*(?:NUnit\.Framework\.)?(?:TestCase|Values)(?:Attribute)?\s*\(")


def _string_code_points(content):
    """The values of a regular string literal's content; other simple escapes keep their letter."""
    for u, big_u, x, simple, plain in _CS_ESCAPE.findall(content):
        digits = u or big_u or x
        yield int(digits, 16) if digits else 0 if simple == "0" else ord(simple or plain)


def _has_lone_surrogate(points):
    high = False
    for p in points:
        if high != (0xDC00 <= p <= 0xDFFF):
            return True
        high = 0xD800 <= p <= 0xDBFF
    return high


def player_data_hazards(src):
    """(line, kind) of every string literal an IL2CPP player changes: "surrogate" for a lone surrogate anywhere,
    "nul" for a [TestCase]/[Values] string that ends in a NUL."""
    if not _PLAYER_DATA_PREFILTER.search(src):
        return []
    literals = []
    code = _blank_cs_literals(src, literals)
    attributes = [(m.end(), _closing(code, m.end() - 1, "(", ")")) for m in _TEST_DATA_ATTRIBUTE.finditer(code)]
    hazards = []
    for offset, content in literals:
        points = list(_string_code_points(content))
        line = src.count("\n", 0, offset) + 1
        if _has_lone_surrogate(points):
            hazards.append((line, "surrogate"))
        if points and points[-1] == 0 and any(start <= offset < end for start, end in attributes):
            hazards.append((line, "nul"))
    return hazards


def check_player_data(files):
    errors = []
    for f in files:
        # Editor tests never run in a player; the vendored code cannot be edited.
        if not (f.startswith(("Runtime/", "Tests/", "Samples~/")) and f.endswith(".cs")) \
                or f.startswith(("Tests/Editor/", "Runtime/Transport/BouncyCastle/Lib/")):
            continue
        path = os.path.join(ROOT, f)
        if not os.path.exists(path):
            continue
        for line, kind in player_data_hazards(open(path, encoding="utf-8-sig").read()):
            if kind == "surrogate":
                errors.append(f"playerdata: {f}:{line}: a string literal does not keep a lone surrogate in an IL2CPP "
                              "player; use new string((char)0xD800, 1) (#1906)")
            elif f.startswith("Tests/"):
                errors.append(f"playerdata: {f}:{line}: an IL2CPP player drops the NUL at the end of an attribute "
                              "string; move it into the method body or a static readonly source field (#1906)")
    return errors


# A call on any *Assert* type or helper: Assert.X, StringAssert.X, LogAssert.X, AssertAsync.X, Http2FailureAssert.X ...
# or of an *Assert* member: TestHelpers.AssertThrowsAsync<T>(...), recorder.AssertNone() ...
_ASSERTION = re.compile(r"(?:\b\w*Assert\w*\s*\.\s*\w+|\.\s*Assert\w*)\s*[<(]")
_CATCH_ALL_TYPES = ("Exception", "System.Exception")


def swallowed_assertions(src):
    """(line, clause) of every unfiltered catch (Exception)/bare catch after a try block that asserts, when the
    clause neither rethrows, asserts nor uses the exception it caught: it would swallow an AssertionException."""
    code, found = _blank_cs_literals(src), []
    for m in re.finditer(r"\btry\b", code):
        i = _skip_ws(code, m.end())
        if i >= len(code) or code[i] != "{":
            continue
        try_end = _closing(code, i, "{", "}")
        if try_end < 0:
            continue
        asserts = _ASSERTION.search(code, i, try_end) is not None
        k = _skip_ws(code, try_end + 1)
        while code.startswith("catch", k) and not re.match(r"\w", code[k + 5:k + 6]):
            start, k, filtered, declaration = k, _skip_ws(code, k + 5), False, ""
            if code[k] == "(":
                close = _closing(code, k, "(", ")")
                declaration = code[k + 1:close].strip()
                k = _skip_ws(code, close + 1)
            if code.startswith("when", k) and not re.match(r"\w", code[k + 4:k + 5]):
                k = _skip_ws(code, k + 4)
                k = _skip_ws(code, _closing(code, k, "(", ")") + 1)
                filtered = True
            if k >= len(code) or code[k] != "{":
                break
            end = _closing(code, k, "{", "}")
            if end < 0:
                break
            body = code[k:end + 1]
            parts = declaration.split()
            catch_all = not parts or parts[0] in _CATCH_ALL_TYPES
            variable = parts[1] if len(parts) > 1 else None
            if asserts and catch_all and not filtered and not _THROWS.search(body) and not _ASSERTION.search(body) \
                    and not (variable and re.search(r"\b%s\b" % re.escape(variable), body)):
                found.append((src.count("\n", 0, start) + 1, " ".join(src[start:src.find("{", start)].split())))
            k = _skip_ws(code, end + 1)
    return found


def check_swallowed_assertions(files):
    errors = []
    for f in files:
        if not (f.startswith("Tests/") and f.endswith(".cs")) or not os.path.exists(os.path.join(ROOT, f)):
            continue
        for line, clause in swallowed_assertions(open(os.path.join(ROOT, f), encoding="utf-8-sig").read()):
            errors.append(f"swallowedassert: {f}:{line}: `{clause}` drops what it caught after a try block that "
                          "asserts, so a failing assertion passes (#893); assert the failure with "
                          "TestHelpers.AssertThrowsAsync/AssertAsync.ThrowsAsync or catch the specific type")
    return errors


_DELAY_STATEMENT = re.compile(r"(?:(?<=[;{}])|^)\s*await\s+Task\s*\.\s*Delay\s*\(", re.M)
_DELAY_OK = re.compile(r"//\s*delay-ok:\s*\S")
_AWAIT = re.compile(r"\bawait\b")


def _is_loop_body(code, i):
    """True when the statement at i is the braceless body of a while/for/foreach loop."""
    j = i - 1
    while j >= 0 and code[j].isspace():
        j -= 1
    if j < 0 or code[j] != ")":
        return False
    depth = 0
    while j >= 0:
        if code[j] == ")":
            depth += 1
        elif code[j] == "(":
            depth -= 1
            if depth == 0:
                break
        j -= 1
    return re.search(r"\b(?:while|for|foreach)\s*$", code[max(0, j - 20):max(0, j)]) is not None


def delays_then_assert(src):
    """Line of every `await Task.Delay(...);` statement followed by an assertion before the next await or the
    end of its block, without a `// delay-ok: <reason>` comment on its line or the line above."""
    code, found = _blank_cs_literals(src), []
    lines = src.split("\n")
    for m in _DELAY_STATEMENT.finditer(code):
        if _is_loop_body(code, code.index("await", m.start())):
            continue  # a bounded poll: `while (!condition) await Task.Delay(...);`
        open_paren = code.index("(", m.end() - 1)
        close = _closing(code, open_paren, "(", ")")
        if close < 0:
            continue
        end_statement = code.find(";", close)
        if end_statement < 0:
            continue
        next_await = _AWAIT.search(code, end_statement)
        limit = next_await.start() if next_await else len(code)
        depth = 0
        for j in range(end_statement + 1, limit):
            if code[j] == "{":
                depth += 1
            elif code[j] == "}":
                depth -= 1
                if depth < 0:
                    limit = j
                    break
        if not _ASSERTION.search(code, end_statement + 1, limit):
            continue
        line = code.count("\n", 0, m.end()) + 1
        if any(_DELAY_OK.search(lines[n - 1]) for n in (line, line - 1) if 0 < n <= len(lines)):
            continue
        found.append(line)
    return found


def heartbeat_log_asserts(src):
    """Lines that name LogAssert.NoUnexpectedReceived in code (not in a comment or string)."""
    code = _blank_cs_literals(src)
    return [code.count("\n", 0, m.start()) + 1 for m in re.finditer(r"\bNoUnexpectedReceived\b", code)]


def check_log_assert(files):
    errors = []
    for f in files:
        if not (f.startswith("Tests/Runtime/") and f.endswith(".cs")) or not os.path.exists(os.path.join(ROOT, f)):
            continue
        for line in heartbeat_log_asserts(open(os.path.join(ROOT, f), encoding="utf-8-sig").read()):
            errors.append(f"logassert: {f}:{line}: LogAssert.NoUnexpectedReceived also fails on a [Log] line, such "
                          "as the device runner's heartbeat (#1721); assert with ErrorLogRecorder "
                          "(includeWarnings: true when a warning must fail the test too)")
    return errors


_POOL_READ = re.compile(r"\bByteArrayPool\s*\.\s*GetDiagnostics\s*\(")
_POOL_DRAIN = re.compile(r"\bPoolLeakCheck\s*\.\s*(?:DrainFinalizers|Begin|BeginRecordingRents)\s*\(")
_TYPE_BODY = re.compile(r"\b(?:class|struct)\s+(\w+)(?:\s*<[^>{]*>)?(?:\s*:\s*([^{]+))?\s*\{")
_SETUP_ATTRIBUTE = re.compile(r"\[\s*(?:\w+\s*,\s*)*SetUp\b")


def _type_members(code, start, end):
    """(start, end) of every member of the type body code[start:end], attributes included."""
    found, depth, begin, i = [], 0, start, start
    while i < end:
        c = code[i]
        if c in "{([":
            depth += 1
        elif c in "})]":
            depth -= 1
        # A brace ends a member, except the accessors of a property with an initializer: that one ends at its `;`.
        if depth == 0 and (c == ";" or (c == "}" and not code[_skip_ws(code, i + 1):end].startswith("="))):
            found.append((begin, i + 1))
            begin = i + 1
        i += 1
    return found


def undrained_pool_reads(sources):
    """(file, line) of every ByteArrayPool.GetDiagnostics() read, in a file that names ActiveCount, that no drain of
    pending finalizers precedes: none earlier in the same member, in a [SetUp] of the class (any of its partial files)
    or of a base class. `sources` is a list of (file, source)."""
    drained, bases, reads = {"PoolLeakCheckedFixture"}, collections.defaultdict(set), []
    for f, src in sources:
        code = _blank_cs_literals(src)
        counts = re.search(r"\bActiveCount\b", code) is not None
        end = 0
        for m in _TYPE_BODY.finditer(code):
            if m.start() < end:
                continue  # nested: part of the outer type
            end = _closing(code, m.end() - 1, "{", "}")
            if end < 0:
                break
            name = m.group(1)
            bases[name].update(b.strip().split(".")[-1] for b in (m.group(2) or "").split(","))
            if not _POOL_DRAIN.search(code, m.end(), end) and not (counts and _POOL_READ.search(code, m.end(), end)):
                continue
            for a, b in _type_members(code, m.end(), end):
                read = _POOL_READ.search(code, a, b) if counts else None
                drains = _POOL_DRAIN.search(code, a, read.start() if read else b)
                if drains and _SETUP_ATTRIBUTE.search(code, a, b):
                    drained.add(name)
                if read and not drains:
                    reads.append((f, code.count("\n", 0, read.start()) + 1, name))

    def is_drained(name, seen=()):
        return name in drained or any(is_drained(b, (*seen, name)) for b in bases.get(name, ()) if b not in seen)

    return [(f, line) for f, line, name in reads if not is_drained(name)]


def check_pool_baselines(files):
    sources = [(f, open(os.path.join(ROOT, f), encoding="utf-8-sig").read()) for f in files
               if f.startswith("Tests/") and f.endswith(".cs") and f != "Tests/Runtime/PoolLeakCheck.cs"
               and os.path.exists(os.path.join(ROOT, f))]
    return [f"poolbaseline: {f}:{line}: the pool's ActiveCount is process-wide and drops when a finalizer abandons an "
            "array of an earlier test (#1988); call PoolLeakCheck.DrainFinalizers() in [SetUp] or before this read"
            for f, line in undrained_pool_reads(sources)]


def check_delay_then_assert(files):
    errors = []
    for f in files:
        if not (f.startswith("Tests/") and f.endswith(".cs")) or not os.path.exists(os.path.join(ROOT, f)):
            continue
        for line in delays_then_assert(open(os.path.join(ROOT, f), encoding="utf-8-sig").read()):
            errors.append(f"delayassert: {f}:{line}: a fixed Task.Delay is followed by an assertion (#895); await the "
                          "event, poll with TestWait.UntilAsync or drive the next step, or justify a measurement or "
                          "must-not-happen window with `// delay-ok: <reason>`")
    return errors


CORE_API_BASELINE = "Tools~/ci/api-baseline/core-public-types.txt"
CORE_PUBLIC_TYPE_CAP = 60  # #77 acceptance criterion; raising it needs an architecture decision
_PUBLIC_TYPE = re.compile(
    r"^\s*public\s+(?:(?:static|sealed|abstract|readonly|partial|unsafe|new|ref)\s+)*"
    r"(class|struct|enum|interface|delegate|record)\s+(.*)$")
_NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)")


def core_public_types(files):
    """(`Namespace.Name` (generic types as `Name`N`), path, is partial) for every line in Runtime/Core/**/*.cs
    that declares a public type, top-level or nested, whatever #if guards it. Same rule as the baseline header."""
    found = []
    for path in files:
        if not (path.startswith("Runtime/Core/") and path.endswith(".cs")):
            continue
        namespace = ""
        with open(os.path.join(ROOT, path), encoding="utf-8-sig") as fh:
            for line in fh:
                ns = _NAMESPACE.match(line)
                if ns:
                    namespace = ns.group(1)
                    continue
                m = _PUBLIC_TYPE.match(line)
                if not m:
                    continue
                kind, rest = m.groups()
                if kind == "delegate":
                    name = re.search(r"(\w+)\s*(<[^>]*>)?\s*\(", rest)
                else:
                    name = re.match(r"(\w+)\s*(<[^>]*>)?", rest)
                if not name:
                    continue
                arity = name.group(2).count(",") + 1 if name.group(2) else 0
                partial = "partial" in line[:m.start(1)].split()
                found.append((f"{namespace}.{name.group(1)}" + (f"`{arity}" if arity else ""), path, partial))
    return found


def check_core_api(files):
    errors = []
    declared = core_public_types(files)
    names = {n for n, _, _ in declared}
    baseline_path = os.path.join(ROOT, CORE_API_BASELINE)
    if not os.path.exists(baseline_path):
        return [f"coreapi: {CORE_API_BASELINE} is missing"]
    with open(baseline_path, encoding="utf-8") as fh:
        lines = [l.strip() for l in fh]
    listed = [l for l in lines if l and not l.startswith("#")]
    for dup in sorted({n for n in listed if listed.count(n) > 1}):
        errors.append(f"coreapi: {CORE_API_BASELINE} lists {dup} more than once")
    for name, path, _ in declared:
        if name not in listed:
            errors.append(f"coreapi: {path}: public type {name} is not in {CORE_API_BASELINE}; make it internal, "
                          "or add it to the baseline in the same PR (new public Core API needs a PR mention)")
    # Lines of one name are one type only when each is partial. Otherwise a second type (nested in another
    # one, say) would pass as the listed one and go uncounted.
    for name in sorted(names):
        parts = [(path, partial) for n, path, partial in declared if n == name]
        if len(parts) > 1 and not all(partial for _, partial in parts):
            errors.append(f"coreapi: public type {name} is declared {len(parts)} times "
                          f"({', '.join(sorted({path for path, _ in parts}))}) and not every declaration is partial; "
                          "rename one if they are two types, or mark each partial if they are one")
    for name in sorted(set(listed) - names):
        errors.append(f"coreapi: {CORE_API_BASELINE} lists {name}, which Runtime/Core no longer declares public; "
                      "remove the line")
    count = [l for l in lines if l.startswith("# count:")]
    if not count or count[0].split(":", 1)[1].strip() != str(len(listed)):
        errors.append(f"coreapi: {CORE_API_BASELINE} needs a '# count: {len(listed)}' header matching its entries")
    if len(names) > CORE_PUBLIC_TYPE_CAP:
        errors.append(f"coreapi: Runtime/Core declares {len(names)} public types; the cap is {CORE_PUBLIC_TYPE_CAP} (#77)")
    return errors


# Player platforms a native plugin importer can target, with the symbols Unity defines for them.
# tvOS defines UNITY_TVOS, not UNITY_IOS, which is why plugins guarded by UNITY_IOS must not ship to tvOS.
NATIVE_PLATFORMS = {"iPhone": {"UNITY_IOS", "UNITY_IPHONE"}, "tvOS": {"UNITY_TVOS"}, "Android": {"UNITY_ANDROID"}}
NATIVE_SOURCES = (".mm", ".m", ".c", ".cpp")
# Android library folders are plugins too: Unity imports the folder (its .meta holds the PluginImporter).
NATIVE_FOLDERS = (".androidlib",)
# Unity 2021.3 ignores a native plugin importer's defineConstraints (an Android build without the define
# still packaged the .androidlib), so this editor gate is what keeps a constrained plugin out of a build.
PLUGIN_GATE = "Editor/TurboHttpBackgroundPluginGate.cs"


# AGP 8 (Unity 6) requires an Android library module to declare its namespace in build.gradle and no longer
# takes it from the source manifest's package attribute; it also replaces lintOptions {} with lint {} (#865).
GRADLE_NAMESPACE = re.compile(r"""^\s*namespace\s*(?:=\s*)?['"]([\w.]+)['"]""", re.M)
MANIFEST_PACKAGE = re.compile(r'<manifest\b[^>]*?\spackage\s*=\s*"([^"]*)"', re.S)


def check_androidlib(files, folder):
    """An .androidlib's build.gradle declares a namespace (matching any manifest package) and a lint {} block."""
    gradle, manifest = folder + "/build.gradle", folder + "/AndroidManifest.xml"
    if gradle not in files:
        return [f"native: {folder} has no build.gradle; Unity needs one to add the folder as a Gradle library module"]
    # Drop // comments (a // inside a quoted string, e.g. a URL, is preceded by a non-space and survives).
    text = re.sub(r"(?m)(^|\s)//.*$", r"\1", open(os.path.join(ROOT, gradle), encoding="utf-8").read())
    errors = []
    namespaces = GRADLE_NAMESPACE.findall(text)
    if not namespaces:
        errors.append(f"native: {gradle} declares no namespace; AGP 8 (Unity 6) fails to configure the module "
                      "(guard it with if (project.android.hasProperty('namespace')) for older AGP lines)")
    if re.search(r"\blintOptions\s*\{", text) and not re.search(r"\blint\s*\{", text):
        errors.append(f"native: {gradle} uses lintOptions {{}} without a lint {{}} block; current AGP lines need "
                      "lint {} (guard it with if (project.android.hasProperty('lint')))")
    if manifest in files:
        package = MANIFEST_PACKAGE.search(open(os.path.join(ROOT, manifest), encoding="utf-8").read())
        if package and any(n != package.group(1) for n in namespaces):
            errors.append(f"native: {gradle} namespace {sorted(set(namespaces))} differs from the package "
                          f"\"{package.group(1)}\" of {manifest}; AGP fails the manifest merge")
    return errors


def plugin_gate(files):
    """(Define, [package-relative GatedPluginPaths]) parsed from PLUGIN_GATE, or None when it is missing."""
    if PLUGIN_GATE not in files:
        return None
    text = open(os.path.join(ROOT, PLUGIN_GATE), encoding="utf-8").read()
    define = re.search(r'\bconst\s+string\s+Define\s*=\s*"(\w+)"\s*;', text)
    paths = re.search(r"\bGatedPluginPaths\s*=\s*(?:new\s*(?:string\s*)?\[\s*\]\s*)?\{(.*?)\}\s*;", text, re.S)
    if not define or not paths:
        return define and define.group(1), None
    return define.group(1), re.findall(r'"([^"]+)"', paths.group(1))


def plugin_importer(meta_text):
    """(enabled platforms, define constraints) of a PluginImporter .meta, or None for other importers."""
    if "PluginImporter:" not in meta_text:
        return None
    enabled = set(re.findall(r"^      (\w+): \w*\n    second:\n      enabled: 1$", meta_text, re.M))
    m = re.search(r"^  defineConstraints:(.*)\n((?:  - .*\n)*)", meta_text, re.M)
    constraints = []
    if m:
        constraints = [c.strip() for c in m.group(2).replace("  - ", "").splitlines() if c.strip()]
    return enabled, constraints


def preprocessor_guards(text):
    """Yield (line index, active #if condition) for every line of a C# file."""
    stack = []  # per level: [conditions of earlier branches, current branch condition]
    for i, line in enumerate(text.splitlines()):
        d = re.match(r"\s*#\s*(if|elif|else|endif)\b(.*)", line)
        if d:
            kind, expr = d.group(1), re.sub(r"//.*", "", d.group(2)).strip()
            if kind == "if":
                stack.append([[], expr])
            elif kind == "elif" and stack:
                stack[-1][0].append(stack[-1][1])
                stack[-1][1] = expr
            elif kind == "else" and stack:
                stack[-1][0].append(stack[-1][1])
                stack[-1][1] = "true"
            elif kind == "endif" and stack:
                stack.pop()
        parts = []
        for earlier, current in stack:
            parts += [f"!({e})" for e in earlier] + [f"({current})"]
        yield i, " && ".join(parts) or "true"


def eval_guard(expr, defined):
    tokens = re.findall(r"&&|\|\||==|!=|!|\(|\)|\w+", expr)
    out = []
    for t in tokens:
        out.append({"&&": " and ", "||": " or ", "!": " not ", "==": " == ", "!=": " != ", "(": "(", ")": ")",
                    "true": " True ", "false": " False "}.get(t, f" {t in defined} "))
    return bool(eval("".join(out) or "True", {"__builtins__": {}}))


def guard_symbols(expr):
    return {t for t in re.findall(r"\w+", expr) if t not in ("true", "false")}


def check_native(files):
    errors = []
    exports = {}  # native symbol -> plugin path
    importers = {}
    folders = sorted({f[:-len(".meta")] for f in files if f.startswith("Plugins/") and f.endswith(".meta")
                      and f[:-len(".meta")].endswith(NATIVE_FOLDERS)})
    for f in list(files) + folders:
        is_folder = f in folders
        if not f.startswith("Plugins/") or not (is_folder or f.endswith(NATIVE_SOURCES)) or f + ".meta" not in files:
            continue
        info = plugin_importer(open(os.path.join(ROOT, f + ".meta"), encoding="utf-8").read())
        if info is None:
            errors.append(f"native: {f}.meta is not a PluginImporter")
            continue
        importers[f] = info
        if is_folder:
            errors += check_androidlib(files, f)
            continue  # Java/Kotlin: reached through AndroidJavaObject, not DllImport
        src = open(os.path.join(ROOT, f), encoding="utf-8", errors="replace").read()
        for name in re.findall(r'extern\s+"C"\s+[^;{(]*?\b(\w+)\s*\(', src):
            exports[name] = f
    callers = {}  # plugin -> [(cs file, line, guard)]
    for f in files:
        if not f.endswith(".cs") or not f.startswith("Runtime/") or f.startswith("Runtime/Transport/BouncyCastle/Lib/"):
            continue
        text = open(os.path.join(ROOT, f), encoding="utf-8", errors="replace").read()
        if '"__Internal"' not in text:
            continue
        lines = text.splitlines()
        guards = dict(preprocessor_guards(text))
        for i, line in enumerate(lines):
            if '"__Internal"' not in line:
                continue
            decl = next((l for l in lines[i + 1:i + 4] if " extern " in l), "")
            m = re.search(r"\bextern\s+[\w<>\[\],. ]+?\s+(\w+)\s*\(", decl)
            if not m:
                continue
            name = m.group(1)
            if name not in exports:
                errors.append(f"native: {f}:{i + 1}: DllImport(\"__Internal\") {name} has no extern \"C\" definition under Plugins/")
                continue
            callers.setdefault(exports[name], []).append((f, i + 1, guards[i]))
    for plugin, (enabled, constraints) in sorted(importers.items()):
        uses = callers.get(plugin, [])
        custom = set(constraints)
        for _, _, guard in uses:
            custom |= {s for s in guard_symbols(guard) if not s.startswith(("UNITY_", "ENABLE_"))}
        custom = sorted(custom)
        for platform, symbols in NATIVE_PLATFORMS.items():
            for mask in range(1 << len(custom)):
                user = {c for b, c in enumerate(custom) if mask >> b & 1}
                defined = symbols | user
                included = platform in enabled and all(eval_guard(c, defined) for c in constraints)
                called = [(cf, ln) for cf, ln, guard in uses if eval_guard(guard, defined)]
                where = f"{platform}" + (f" with {', '.join(sorted(user))}" if user else "")
                if called and not included:
                    cf, ln = called[0]
                    errors.append(f"native: {cf}:{ln} calls {plugin} on {where}, but its importer does not include it there")
                elif included and not called and uses:
                    errors.append(f"native: {plugin} ships to {where}, but no managed caller compiles there "
                                  "(disable that platform or the define constraint in its .meta, or extend the #if)")
    return errors + check_plugin_gate(files, importers) + check_result_codes(files) + check_sectrust_drift(files)


def check_plugin_gate(files, importers):
    """The importer define constraints check_native evaluates take effect only through PLUGIN_GATE (#877)."""
    gate = plugin_gate(files)
    if gate is None:
        return [f"native: {PLUGIN_GATE} is missing; it gates the plugins whose importer has define constraints"]
    define, gated = gate
    if not define or gated is None:
        return [f"native: cannot parse the Define const and the GatedPluginPaths list of {PLUGIN_GATE}"]
    errors = []
    for path in gated:
        if path not in importers:
            errors.append(f"native: {PLUGIN_GATE} gates {path}, which is not a native plugin under Plugins/")
        elif importers[path][1] != [define]:
            errors.append(f"native: {path} is gated by {define}; its .meta defineConstraints must be exactly "
                          f"[{define}] (has {importers[path][1]})")
    for plugin, (_, constraints) in sorted(importers.items()):
        if constraints and plugin not in gated:
            errors.append(f"native: {plugin}.meta has defineConstraints {constraints}, which Unity 2021.3 ignores for "
                          f"native plugins; add it to GatedPluginPaths in {PLUGIN_GATE} or drop the constraint")
    return errors


# Native bridge result codes mirrored in C# (#278): same names and values on both sides, 0 reserved for
# "not set" (a rejection), success non-zero. (native source, enum prefix, C# file, const prefix)
RESULT_CODE_PAIRS = [("Plugins/iOS/TurboHttpSecTrustVerifier.mm", "kTurboTrust",
                      "Runtime/Transport/Tls/AppleTrustVerifier.cs", "Result")]


def _int_literal(text):
    return int(text, 16) if text.lower().startswith("0x") else int(text)


def check_result_codes(files):
    errors = []
    for native, native_prefix, managed, managed_prefix in RESULT_CODE_PAIRS:
        if native not in files or managed not in files:
            errors.append(f"native: result-code pair {native} / {managed} is missing")
            continue
        src = open(os.path.join(ROOT, native), encoding="utf-8", errors="replace").read()
        cs = open(os.path.join(ROOT, managed), encoding="utf-8", errors="replace").read()
        native_codes = {n: _int_literal(v) for n, v in
                        re.findall(rf"\b{native_prefix}(\w+)\s*=\s*(0x[0-9A-Fa-f]+|-?\d+)\s*,", src)}
        managed_codes = {n: _int_literal(v) for n, v in
                         re.findall(rf"\bconst\s+int\s+{managed_prefix}(\w+)\s*=\s*(0x[0-9A-Fa-f]+|-?\d+)\s*;", cs)}
        if native_codes != managed_codes:
            errors.append(f"native: result codes differ between {native} {sorted(native_codes.items())} "
                          f"and {managed} {sorted(managed_codes.items())}")
        for where, codes in ((native, native_codes), (managed, managed_codes)):
            if codes.get("Trusted", 0) == 0:
                errors.append(f"native: {where}: the Trusted result code must exist and be non-zero (#278)")
            if [n for n, v in codes.items() if v == 0] != ["NotSet"]:
                errors.append(f"native: {where}: 0 must be the NotSet code and nothing else (#278)")
    return errors


# The SecTrust evaluation written twice (#920): the iOS bridge and the macOS P/Invoke verifier, which takes its
# errSec mapping from AppleTrustVerifier.cs. (bridge, macOS verifier, C# mapping)
SECTRUST_FILES = ("Plugins/iOS/TurboHttpSecTrustVerifier.mm",
                  "Runtime/Transport/Tls/MacSecTrustVerifier.cs",
                  "Runtime/Transport/Tls/AppleTrustVerifier.cs")

# SecBase.h values of the errSec names the bridge switches on; C# declares its own numbers, so a new case
# needs its value here.
SECBASE_CODES = {"errSecCertificateExpired": -67818, "errSecCertificateNotValidYet": -67819,
                 "errSecNotTrusted": -67843, "errSecCreateChainFailed": -25318}

# The one difference allowed: calls only the macOS verifier makes, and only inside its test-anchor block
# (loopback fixtures; production registers no anchors).
SECTRUST_TEST_ANCHOR_GUARD = "if (testAnchors != null && testAnchors.Length > 0)"
SECTRUST_TEST_ANCHOR_CALLS = ("SecTrustSetAnchorCertificates(trust, anchors)",
                              "SecTrustSetAnchorCertificatesOnly(trust, 1)")

# Spellings of one argument that differ between the Objective-C++ and the C# call.
SECTRUST_ARGUMENT_ALIASES = {"true": "1", "false": "0", "IntPtr.Zero": "NULL", "certs": "certificates",
                             "trustRef": "trust", "errorRef": "error"}


def errsec_mapping(code):
    """{errSec name or "default": result name} of MapEvaluationError in blanked code, or None when the function
    is anything but one switch whose cases only return."""
    function = re.search(r"\bMapEvaluationError\s*\([^()]*\)\s*\{", code)
    if function is None:
        return None
    body = code[function.end():_closing(code, function.end() - 1, "{", "}")]
    switch = re.search(r"\bswitch\s*\(\s*\w+\s*\)\s*\{", body)
    if switch is None:
        return None
    close = _closing(body, switch.end() - 1, "{", "}")
    if close < 0 or re.search(r"\b(if|return|switch)\b", body[:switch.start()] + body[close + 1:]):
        return None
    cases = body[switch.end():close]
    group = re.compile(r"((?:(?:\bcase\s+-?\w+|\bdefault)\s*:\s*)+)return\s+(\w+)\s*;")
    if group.sub("", cases).strip():
        return None
    mapping = {}
    for labels, result in group.findall(cases):
        for case, default in re.findall(r"\bcase\s+(-?\w+)|\b(default)\b", labels):
            mapping[re.sub(r"^ErrSec", "errSec", case or default)] = re.sub(r"^(kTurboTrust|Result)", "", result)
    return mapping if "default" in mapping else None


def sectrust_calls(code):
    """(offset, "Name(arguments)") of every SecPolicy*/SecTrust* call in blanked code, arguments normalized so
    the two spellings of one call compare equal. P/Invoke declarations are not calls."""
    calls = []
    for m in re.finditer(r"\b(Sec(?:Policy|Trust)\w*)\s*\(", code):
        statement = max(code.rfind(c, 0, m.start()) for c in ";{}]")
        if re.search(r"\bextern\b", code[statement + 1:m.start()]):
            continue
        arguments = []
        for argument in code[m.end():_closing(code, m.end() - 1, "(", ")")].split(","):
            argument = re.sub(r"\(\s*(?:\w+Ref|IntPtr)\s*\)|\bout\s+(?:IntPtr\s+)?|&|\.ref\b|\s", "", argument)
            arguments.append(SECTRUST_ARGUMENT_ALIASES.get(argument, argument))
        calls.append((m.start(), f"{m.group(1)}({', '.join(arguments)})"))
    return calls


def check_sectrust_drift(files):
    if any(f not in files for f in SECTRUST_FILES):
        return [f"native: a SecTrust implementation file is missing: {', '.join(SECTRUST_FILES)}"]
    native_path, mac_path, mapping_path = SECTRUST_FILES
    sources = [open(os.path.join(ROOT, f), encoding="utf-8-sig", errors="replace").read() for f in SECTRUST_FILES]
    native, mac, managed = (_blank_cs_literals(s) for s in sources)
    errors = []

    native_map, managed_map = errsec_mapping(native), errsec_mapping(managed)
    for path, mapping in ((native_path, native_map), (mapping_path, managed_map)):
        if mapping is None:
            errors.append(f"native: {path}: MapEvaluationError must be one switch with a default whose cases only "
                          "return, or the errSec mapping cannot be compared (#920)")
    if native_map is not None and managed_map is not None:
        if native_map != managed_map:
            errors.append(f"native: errSec mappings differ between {native_path} {sorted(native_map.items())} "
                          f"and {mapping_path} {sorted(managed_map.items())} (#920)")
        declared = {"errSec" + n: int(v) for n, v in
                    re.findall(r"\bconst\s+int\s+ErrSec(\w+)\s*=\s*(-?\d+)\s*;", managed)}
        for name in sorted((set(native_map) | set(managed_map)) - {"default"}):
            if name not in SECBASE_CODES:
                errors.append(f"native: errSec mapping uses {name}; add its SecBase.h value to SECBASE_CODES (#920)")
            elif name in managed_map and declared.get(name) != SECBASE_CODES[name]:
                errors.append(f"native: {mapping_path}: {name} must be {SECBASE_CODES[name]} (SecBase.h), "
                              f"is {declared.get(name)} (#920)")
    # The bridge defines its function and must also call it; the macOS verifier calls the C# one.
    if len(re.findall(r"\bMapEvaluationError\s*\(", native)) < 2:
        errors.append(f"native: {native_path} must map evaluation errors with MapEvaluationError (#920)")
    if not re.search(r"\bAppleTrustVerifier\.MapEvaluationError\s*\(", mac):
        errors.append(f"native: {mac_path} must map evaluation errors with AppleTrustVerifier.MapEvaluationError (#920)")

    anchor_block = range(0)
    guard = mac.find(SECTRUST_TEST_ANCHOR_GUARD)
    if guard >= 0:
        brace = _skip_ws(mac, guard + len(SECTRUST_TEST_ANCHOR_GUARD))
        if mac.startswith("{", brace):
            anchor_block = range(brace, _closing(mac, brace, "{", "}"))
    allowed = list(SECTRUST_TEST_ANCHOR_CALLS)
    mac_calls = []
    for offset, call in sectrust_calls(mac):
        if offset in anchor_block and call in allowed:
            allowed.remove(call)
        else:
            mac_calls.append(call)
    native_calls = [call for _, call in sectrust_calls(native)]
    only_native = sorted((collections.Counter(native_calls) - collections.Counter(mac_calls)).elements())
    only_mac = sorted((collections.Counter(mac_calls) - collections.Counter(native_calls)).elements())
    if only_native or only_mac:
        errors.append(f"native: SecTrust evaluation options differ: only in {native_path} {only_native}, "
                      f"only in {mac_path} {only_mac} (#920)")
    if not any(call.startswith("SecTrustEvaluateWithError(") for call in native_calls):
        errors.append(f"native: {native_path}: no SecTrustEvaluateWithError call found (#920)")

    caps = [re.search(rf"\b{name}\s*=\s*([^;]+);", code) for name, code in
            (("kTurboTrustMaxCertificateBytes", native), ("MaxCertificateBytes", mac))]
    if None in caps or len({re.sub(r"\s", "", c.group(1)) for c in caps}) != 1:
        errors.append(f"native: the certificate size cap differs between {native_path} and {mac_path} "
                      f"({[c.group(1) if c else None for c in caps]}) (#920)")
    return errors


# Removed pipeline vocabulary (#232): the interceptor API replaced *Middleware types and Options.Middlewares;
# the request-level SendAsync() became SendBufferedAsync()/SendStreamingAsync(). The TurboHTTP.Middleware
# module/namespace still exists, so its name is allowed; a line that says "formerly" is a history note.
STALE_DOC_NAME = re.compile(r"\b\w*Middleware\w*\b|\bMiddlewares\b|\bSendAsync\(\s*\)|`SendAsync\(request\)`")
STALE_DOC_ALLOWED = re.compile(r"TurboHTTP\.Middleware\b|\(formerly [^)]*\)")


def check_docs(files):
    errors = []
    sys.path.insert(0, os.path.join(ROOT, "Tools~", "ci"))
    import doc_snippets
    _, problems = doc_snippets.all_snippets()
    errors += [f"docs: {p}" for p in problems]
    for f in files:
        if not (f == "README.md" or (f.startswith(("Documentation~/", "Samples~/")) and f.endswith((".md", ".cs")))):
            continue
        for n, line in enumerate(open(os.path.join(ROOT, f), encoding="utf-8").read().splitlines(), 1):
            for m in STALE_DOC_NAME.finditer(STALE_DOC_ALLOWED.sub("", line)):
                errors.append(f"docs: {f}:{n}: '{m.group(0)}' names an API that does not exist "
                              "(interceptors replaced middleware; use SendBufferedAsync/SendStreamingAsync)")
    samples = {s.get("path") for s in json.load(open(os.path.join(ROOT, "package.json"), encoding="utf-8-sig")).get("samples", [])}
    folders = {os.path.dirname(f) for f in files if f.startswith("Samples~/") and f.endswith(".asmdef")}
    for folder in sorted(samples - folders):
        errors.append(f"docs: package.json sample {folder} has no .asmdef (each sample compiles in the shadow build)")
    for folder in sorted({os.path.dirname(f) for f in files if f.startswith("Samples~/") and f.endswith(".cs")} - folders):
        errors.append(f"docs: {folder} has C# files but no .asmdef")
    for folder in sorted(folders - samples):
        errors.append(f"docs: {folder} has an .asmdef but package.json does not list it under samples (#877)")
    return errors


_TYPE_DECLARATION = re.compile(
    r"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|internal|private|protected|static|sealed|abstract|partial|unsafe|readonly|ref|new)\s+)*"
    r"(?:class|struct|interface|enum|delegate|record)\b")


def owning_assembly(path, asmdef_dirs):
    """Name of the asmdef in the nearest ancestor folder of `path` (how Unity assigns a script), or None."""
    d = os.path.dirname(path)
    while True:
        if d in asmdef_dirs:
            return asmdef_dirs[d]
        if not d:
            return None
        d = os.path.dirname(d)


def check_namespaces(files):
    """Every namespace declared in Runtime/ and Editor/ C# is its owning assembly's name or a child of it
    ("Namespaces are TurboHTTP.<Module>", architecture.md), except the reasoned NAMESPACE_EXCEPTIONS (#809).
    Tests/ follow their own TurboHTTP.Tests.<Area> convention and are not checked; vendored Lib/ is skipped."""
    errors = []
    asmdef_dirs = {}
    for f in files:
        if f.endswith(".asmdef"):
            asmdef_dirs[os.path.dirname(f)] = json.load(open(os.path.join(ROOT, f), encoding="utf-8-sig"))["name"]
    seen = set()
    for f in files:
        if not (f.startswith(("Runtime/", "Editor/")) and f.endswith(".cs")) or f.startswith("Runtime/Transport/BouncyCastle/Lib/"):
            continue
        assembly = owning_assembly(f, asmdef_dirs)
        if assembly is None:
            errors.append(f"namespace: {f} is in no assembly (no .asmdef in its folder or above)")
            continue
        with open(os.path.join(ROOT, f), encoding="utf-8-sig") as fh:
            in_namespace = False
            for n, line in enumerate(fh, 1):
                m = _NAMESPACE.match(line)
                if not m:
                    # C# 9 has no file-scoped namespaces: a type before the first namespace block is global.
                    if not in_namespace and _TYPE_DECLARATION.match(line):
                        errors.append(f"namespace: {f}:{n}: type declared outside any namespace (it belongs in "
                                      f"{assembly} or a child of it, Development~/docs/agents/architecture.md)")
                        in_namespace = True  # one report per file
                    continue
                in_namespace = True
                ns = m.group(1)
                if ns == assembly or ns.startswith(assembly + "."):
                    continue
                if (f, ns) in NAMESPACE_EXCEPTIONS:
                    seen.add((f, ns))
                    continue
                errors.append(f"namespace: {f}:{n}: namespace {ns} is not {assembly} or a child of it "
                              "(namespaces follow the owning assembly, Development~/docs/agents/architecture.md)")
    for f, ns in sorted(set(NAMESPACE_EXCEPTIONS) - seen):
        errors.append(f"namespace: NAMESPACE_EXCEPTIONS lists {f} ({ns}), which no longer declares it; remove the entry")
    return errors


def main():
    wanted = sys.argv[1:] or ["meta", "asmdef", "json", "unitynunit", "ignores", "reflect", "il2cppfilter", "cecilconst",
                              "playerdata", "swallowedassert", "delayassert", "logassert", "poolbaseline", "coreapi", "native", "docs",
                              "namespace"]
    files = tracked()
    checks = {"meta": check_meta, "asmdef": check_asmdef, "json": check_json, "unitynunit": check_unity_nunit,
              "ignores": check_ignores,
              "reflect": check_reflect, "il2cppfilter": check_il2cpp_filters,
              "cecilconst": check_cecil_consts,
              "playerdata": check_player_data,
              "swallowedassert": check_swallowed_assertions, "delayassert": check_delay_then_assert, "logassert": check_log_assert,
              "poolbaseline": check_pool_baselines, "coreapi": check_core_api, "native": check_native, "docs": check_docs,
              "namespace": check_namespaces}
    errors = []
    for w in wanted:
        errors += checks[w](files)
    for e in errors:
        print(e)
    print(f"check_repo: {len(errors)} problem(s) in {', '.join(wanted)}")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
