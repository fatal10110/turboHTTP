#!/usr/bin/env python3
"""Regression test for compiling the Tests/ asmdefs in the shadow build (#297).

Runs the real generator (shadow_build.generate / run_variants) on scratch test asmdefs shaped like
Tests/Runtime (UNITY_INCLUDE_TESTS constraint, UnityEngine/UnityEditor.TestRunner references,
nunit.framework.dll as a precompiled reference) against the NUnit and Test Framework packages Unity
2021.3 bundles. It checks that a plain compile error, Assert.Multiple and Assert.ThrowsAsync (absent
from Unity's NUnit) and an unresolvable reference each fail the build, which fails check.sh, and that
a test using Assert.Throws, [UnityTest] and LogAssert compiles in the editor and in a player variant.
Before #297 the shadow build never compiled Tests/, so none of these failures surfaced.

The compile-only editor-opt-in variant (#898) must fail on a compile error inside
#if TURBOHTTP_INTEGRATION_TESTS that the editor variant never sees, and compile System.Text.Json code
behind TURBOHTTP_USE_SYSTEM_TEXT_JSON against the DEFINE_PACKAGES package, which a test asmdef with
overrideReferences true sees only when it lists System.Text.Json.dll (#1036), and fail when an assembly
REQUIRED_ASSEMBLIES names is not built. The *-defaults variants (#870)
build without the package's opt-in defines: an always-compiled assembly that references an assembly
constrained by TURBOHTTP_BOUNCYCASTLE must fail as DROPPED there, and so must a compile error that only
appears when TURBOHTTP_BACKGROUND_NETWORKING is not defined (both pass the editor variant, which sets them).

Needs the .NET SDK and the fetched Unity DLLs + packages (Tools~/ci/fetch-unity-dlls.sh). Skips when
they are missing locally; fails under CI, where check.sh --full always has them.
Builds in .build/shadow-tests-selftest.
"""
import json
import os
import shutil
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import shadow_build  # noqa: E402

WORK = os.path.join(shadow_build.ROOT, ".build", "shadow-tests-selftest")

HEADER = """using System;
using System.Collections;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace ShadowBuildSelfTest
{
    public class Fixture
    {
"""
FOOTER = """    }
}
"""

BAD = {
    "CompileError": """        [Test]
        public void Undefined() { Assert.AreEqual(1, notDeclaredAnywhere); }
""",
    "AssertMultiple": """        [Test]
        public void Multiple() { Assert.Multiple(() => { Assert.AreEqual(1, 1); }); }
""",
    "AssertThrowsAsync": """        [Test]
        public void ThrowsAsync() { Assert.ThrowsAsync<InvalidOperationException>(async () => await Task.Yield()); }
""",
}
# Must fail with the rule, in the file named after the case.
EXPECTED = {"CompileError": "CS0103", "AssertMultiple": "CS0117", "AssertThrowsAsync": "CS0117"}

VALID = """        [Test]
        public void Throws()
        {
            Assert.Throws<InvalidOperationException>(() => throw new InvalidOperationException());
            Assert.That(1, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator Logs()
        {
            LogAssert.Expect(LogType.Log, "shadow");
            Debug.Log("shadow");
            yield return null;
            LogAssert.NoUnexpectedReceived();
        }
"""

# Guarded like Tests/Runtime/Transport/Tls/TlsIntegrationTests.cs and Runtime/JSON (#898).
GUARDED_ERROR = """#if TURBOHTTP_INTEGRATION_TESTS
        [Test]
        public void Guarded() { Assert.AreEqual(1, notDeclaredAnywhere); }
#endif
"""
# Compiled only in a project without the opt-in define (#870); the regular variants all set it.
DEFINE_OFF_ERROR = """#if !TURBOHTTP_BACKGROUND_NETWORKING
        [Test]
        public void DefineOff() { Assert.AreEqual(1, notDeclaredAnywhere); }
#endif
"""
SYSTEM_TEXT_JSON = """#if TURBOHTTP_USE_SYSTEM_TEXT_JSON
        [Test]
        public void Serializes()
        {
            var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = false };
            Assert.AreEqual("1", System.Text.Json.JsonSerializer.Serialize(1, options));
        }
#endif
"""


def write_case(src, name, body, references=("UnityEngine.TestRunner", "UnityEditor.TestRunner"),
               constraints=("UNITY_INCLUDE_TESTS",), precompiled=("nunit.framework.dll",)):
    d = os.path.join(src, "Tests", name)
    os.makedirs(d)
    asmdef = {"name": name, "references": list(references), "includePlatforms": [], "excludePlatforms": [],
              "overrideReferences": True, "precompiledReferences": list(precompiled),
              "autoReferenced": False, "defineConstraints": list(constraints)}
    with open(os.path.join(d, name + ".asmdef"), "w") as f:
        json.dump(asmdef, f)
    with open(os.path.join(d, name + ".cs"), "w") as f:
        f.write(HEADER + body + FOOTER)


class ShadowBuildTestsTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        missing = None
        if shutil.which("dotnet") is None:
            missing = "dotnet not on PATH"
        else:
            try:
                cls.dlls = shadow_build.unity_dlls()
            except SystemExit as e:
                missing = str(e)
            else:
                cls.framework, cls.precompiled = shadow_build.test_framework(cls.dlls)
                if cls.framework is None:
                    missing = "Unity test packages not fetched (Tools~/ci/fetch-unity-dlls.sh)"
        if missing:
            if os.environ.get("CI"):
                raise AssertionError("CI must run this test: " + missing)
            raise unittest.SkipTest(missing)

    def build(self, label, cases, variants=("editor",)):
        src = os.path.join(WORK, label, "src")
        shutil.rmtree(src, ignore_errors=True)
        for args in cases:
            write_case(src, *args)
        asmdefs = shadow_build.load_asmdefs(src, ["Tests"])
        self.assertTrue(all(a["_tests"] for a in asmdefs.values()))
        asmdefs.update(self.framework)
        return shadow_build.run_variants(list(variants), asmdefs, self.dlls, out=os.path.join(WORK, label, "out"),
                                         precompiled=self.precompiled, docs=False)

    def test_compile_error_and_missing_nunit_apis_fail(self):
        cases = [(n, b) for n, b in BAD.items()] + [("UnresolvedReference", VALID, ("UnityEngine.TestRunner", "Not.Built"))]
        failed, _, errors = self.build("bad", cases)
        self.assertTrue(failed, "the shadow build (and so check.sh) must fail")
        for name, rule in EXPECTED.items():
            hits = [e for e in errors if os.path.basename(e["file"]) == name + ".cs" and e["rule"] == rule]
            self.assertTrue(hits, f"{name}: expected {rule}, got {errors}")
        self.assertIn({"file": "", "line": "0", "rule": "DROPPED", "msg": "UnresolvedReference"}, errors)

    def test_unity_nunit_and_test_runner_apis_compile(self):
        # ios: the editor-only UnityEditor.TestRunner reference is ignored, as in a Unity player build.
        failed, _, errors = self.build("good", [("ValidTests", VALID)], variants=("editor", "ios"))
        self.assertFalse(failed, errors)
        self.assertEqual([], errors)

    def test_opt_in_define_variant_compiles_guarded_blocks(self):
        # The editor variant never defines TURBOHTTP_INTEGRATION_TESTS, so the error stays hidden there.
        failed, _, errors = self.build("optin-editor", [("GuardedError", GUARDED_ERROR)])
        self.assertFalse(failed, errors)
        self.assertIn("editor-opt-in", shadow_build.ALL_VARIANTS, "--variant all (check.sh --full) must build it")
        failed, _, errors = self.build("optin-bad", [("GuardedError", GUARDED_ERROR)], variants=("editor-opt-in",))
        self.assertTrue(failed, "a compile error behind TURBOHTTP_INTEGRATION_TESTS must fail check.sh --full")
        self.assertTrue([e for e in errors if os.path.basename(e["file"]) == "GuardedError.cs" and e["rule"] == "CS0103"],
                        errors)
        runner = ("UnityEngine.TestRunner", "UnityEditor.TestRunner")
        stj = ("SystemTextJson", SYSTEM_TEXT_JSON, runner, ("UNITY_INCLUDE_TESTS",),
               ("nunit.framework.dll", "System.Text.Json.dll"))
        failed, _, errors = self.build("optin-good", [stj], variants=("editor-opt-in",))
        self.assertFalse(failed, errors)
        self.assertEqual([], errors)
        # Unity gives an asmdef with overrideReferences true only the DLLs it lists (#1036).
        failed, _, errors = self.build("optin-unlisted", [("SystemTextJson", SYSTEM_TEXT_JSON)], variants=("editor-opt-in",))
        self.assertTrue(failed, "System.Text.Json must not reach an asmdef that does not list System.Text.Json.dll")
        self.assertTrue([e for e in errors if os.path.basename(e["file"]) == "SystemTextJson.cs"], errors)

    def test_harness_and_test_defines_reach_only_their_builds(self):
        # #869, #924: which build compiles the harness friend grants and the test trust anchors.
        src = os.path.join(WORK, "seam-defines", "src")
        shutil.rmtree(src, ignore_errors=True)
        write_case(src, "Shipped", VALID, references=(), constraints=())
        asmdefs = shadow_build.load_asmdefs(src, ["Tests"])
        asmdefs["Shipped"]["_tests"] = False  # stands for a Runtime/ assembly

        def defines(variant, **kwargs):
            shadow_build.generate(variant, asmdefs, self.dlls, os.path.join(WORK, "seam-defines", "out"),
                                  docs=False, **kwargs)
            path = os.path.join(WORK, "seam-defines", "out", variant, "Shipped", "Shipped.csproj")
            with open(path) as f:
                line = next(x for x in f if "<DefineConstants>" in x)
            return {d for d in (shadow_build.HARNESS_DEFINE, shadow_build.TEST_DEFINE)
                    if d in line.replace("<", ";").split(";")}

        for v in ("editor-harness", "android-release"):
            self.assertIn(v, shadow_build.ALL_VARIANTS, "--variant all (check.sh --full) must build " + v)
        test, harness = {shadow_build.TEST_DEFINE}, {shadow_build.HARNESS_DEFINE}
        self.assertEqual(test, defines("editor"))
        self.assertEqual(set(), defines("editor", tests=False))
        self.assertEqual(test, defines("editor", tests=False, test_define=True))
        self.assertEqual(harness, defines("editor-harness", tests=False))
        self.assertEqual(set(), defines("android-release"))
        self.assertEqual(set(), defines("android-release", tests=False))

    def test_required_assembly_that_is_not_built_fails(self):
        self.assertIn("TurboHTTP.JSON.SystemTextJson", shadow_build.REQUIRED_ASSEMBLIES["editor-opt-in"])
        self.assertIn("TurboHTTP.Tests.PublicApi", shadow_build.REQUIRED_ASSEMBLIES["editor"])
        self.assertIn("TurboHTTP.Samples.CustomInterceptor", shadow_build.REQUIRED_ASSEMBLIES["editor"])
        src = os.path.join(WORK, "required", "src")
        shutil.rmtree(src, ignore_errors=True)
        write_case(src, "ValidTests", VALID)
        asmdefs = shadow_build.load_asmdefs(src, ["Tests"])
        asmdefs.update(self.framework)
        failed, _, errors = shadow_build.run_variants(
            ["editor"], asmdefs, self.dlls, out=os.path.join(WORK, "required", "out"), precompiled=self.precompiled,
            docs=False, required={"editor": ["ValidTests", "Not.Built"]})
        self.assertTrue(failed)
        self.assertEqual([{"file": "", "line": "0", "rule": "MISSING", "msg": "Not.Built"}], errors)

    def test_defaults_variants_build_without_the_opt_in_defines(self):
        for v in ("editor-defaults", "android-defaults"):
            self.assertIn(v, shadow_build.ALL_VARIANTS, "--variant all (check.sh --full) must build " + v)
            self.assertEqual(set(shadow_build.OPT_IN_DEFINES), set(shadow_build.DEFINE_VARIANTS[v][2]), v)
        runner = ("UnityEngine.TestRunner", "UnityEditor.TestRunner")
        # Shaped like the BouncyCastle assemblies: compiled only with TURBOHTTP_BOUNCYCASTLE.
        opt_in_only = ("OptInOnly", VALID, runner, ("UNITY_INCLUDE_TESTS", "TURBOHTTP_BOUNCYCASTLE"))
        needs_opt_in = ("NeedsOptIn", VALID, runner + ("OptInOnly",))
        failed, _, errors = self.build("defaults-editor", [opt_in_only, needs_opt_in, ("DefineOffError", DEFINE_OFF_ERROR)])
        self.assertFalse(failed, errors)
        for v in ("editor-defaults", "android-defaults"):
            failed, _, errors = self.build(v + "-bad", [opt_in_only, needs_opt_in, ("DefineOffError", DEFINE_OFF_ERROR)],
                                           variants=(v,))
            self.assertTrue(failed, v + ": a project without the opt-in defines must fail check.sh --full")
            self.assertIn({"file": "", "line": "0", "rule": "DROPPED", "msg": "NeedsOptIn"}, errors, v)
            self.assertTrue([e for e in errors if os.path.basename(e["file"]) == "DefineOffError.cs"
                             and e["rule"] == "CS0103"], errors)
            failed, _, errors = self.build(v + "-good", [opt_in_only, ("ValidTests", VALID)], variants=(v,))
            self.assertFalse(failed, errors)


if __name__ == "__main__":
    unittest.main()
