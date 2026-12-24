#!/usr/bin/env python3
"""Tests for TURBOHTTP_NO_BOOTSTRAP, the opt-out that leaves TurboHTTP.Complete out (#874, #1094).

A default project builds TurboHTTP.Complete; one that sets the define builds every other shipped assembly
and TurboHTTP.Tests.NoBootstrap, which makes the registrations itself. The editor-no-bootstrap variant of
check.sh --full compiles that configuration; these tests pin what it contains, on the repository's own
asmdefs. Unity-free: no DLLs and no dotnet.
"""
import json
import os
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import check_repo  # noqa: E402
import shadow_build  # noqa: E402

VARIANT = "editor-no-bootstrap"


class NoBootstrapTest(unittest.TestCase):
    def setUp(self):
        self.asmdefs = shadow_build.load_asmdefs()
        # Stand-ins for the Test Framework source assemblies, which test_framework() would extract.
        for name in shadow_build.TEST_RUNNER_ASMDEFS:
            self.asmdefs[name] = {"name": name, "_dir": os.path.join(HERE, "none"), "_external": True}

    def generate(self, variant):
        with tempfile.TemporaryDirectory() as tmp:
            dlls = os.path.join(tmp, "dlls")
            os.makedirs(dlls)
            _, projects, _, dropped = shadow_build.generate(variant, self.asmdefs, dlls, out=os.path.join(tmp, "out"),
                                                            docs=False)
        return set(projects), dropped

    def test_the_define_leaves_out_only_complete_and_the_tests_that_use_it(self):
        self.assertIn(VARIANT, shadow_build.ALL_VARIANTS, "--variant all (check.sh --full) must build it")
        default, dropped = self.generate("editor")
        self.assertEqual([], dropped)
        self.assertIn("TurboHTTP.Complete", default, "default installs keep the startup registrations")
        opted_out, dropped = self.generate(VARIANT)
        self.assertEqual([], dropped)
        self.assertEqual({"TurboHTTP.Complete", "TurboHTTP.Tests.Runtime", "TurboHTTP.Tests.PublicApi"},
                         default - opted_out)
        self.assertEqual(set(), opted_out - default)
        self.assertIn("TurboHTTP.Tests.NoBootstrap", opted_out)

    def test_an_unconstrained_reference_to_complete_fails_the_variant(self):
        self.asmdefs["TurboHTTP.Tests.Runtime"]["defineConstraints"] = ["UNITY_INCLUDE_TESTS"]
        _, dropped = self.generate(VARIANT)
        self.assertIn(("TurboHTTP.Tests.Runtime", ["TurboHTTP.Complete"]), dropped)

    def test_check_repo_pins_the_constraint(self):
        path = "Runtime/TurboHTTP.Complete.asmdef"
        with open(os.path.join(check_repo.ROOT, path), encoding="utf-8-sig") as f:
            asmdef = json.load(f)
        self.assertEqual([], check_repo.check_asmdef_settings(path, asmdef))
        asmdef["defineConstraints"] = []
        errors = check_repo.check_asmdef_settings(path, asmdef)
        self.assertTrue([e for e in errors if "TurboHTTP.Complete" in e and "TURBOHTTP_NO_BOOTSTRAP" in e], errors)


if __name__ == "__main__":
    unittest.main()
