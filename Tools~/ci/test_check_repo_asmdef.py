#!/usr/bin/env python3
"""Tests for the asmdef settings, native plugin gate, namespace and blocking-wait invariants of check_repo.py
(#877, #866, #809, #896).

PR CI has no Unity license, so Tests/Editor/ModuleAutoReferenceTests.cs and
BackgroundPluginPackagingTests.cs never run there; check_repo.py mirrors them. Each test copies the
repository's asmdefs, plugins, the plugin gate and the managed native callers into a scratch root,
breaks one setting and expects check_asmdef / check_native to report it. Before #877, dropping the
BouncyCastle defineConstraints, flipping autoReferenced or listing a plugin outside the gate passed.
"""
import importlib.util
import json
import os
import re
import shutil
import tempfile
import unittest
import warnings

HERE = os.path.dirname(os.path.abspath(__file__))
BOUNCY = "Runtime/Transport/BouncyCastle/TurboHTTP.Transport.BouncyCastle.asmdef"
SECURE_PROTOCOL = "Runtime/Transport/BouncyCastle/Lib/TurboHTTP.SecureProtocol.asmdef"
COMPLETE = "Runtime/TurboHTTP.Complete.asmdef"
TESTS_RUNTIME = "Tests/Runtime/TurboHTTP.Tests.Runtime.asmdef"
UNITASK = "Runtime/UniTask/TurboHTTP.UniTask.asmdef"
SYSTEM_TEXT_JSON = "Runtime/JSON.SystemTextJson/TurboHTTP.JSON.SystemTextJson.asmdef"
JSON_ASMDEF = "Runtime/JSON/TurboHTTP.JSON.asmdef"
TESTING = "Runtime/Testing/TurboHTTP.Testing.asmdef"
ANDROIDLIB = "Plugins/Android/TurboHttpBackground.androidlib"
IOS_BRIDGE = "Plugins/iOS/TurboHttpBackgroundTaskBridge.mm"
IOS_TRUST = "Plugins/iOS/TurboHttpSecTrustVerifier.mm"
MAC_TRUST = "Runtime/Transport/Tls/MacSecTrustVerifier.cs"
APPLE_TRUST = "Runtime/Transport/Tls/AppleTrustVerifier.cs"
GATE = "Editor/TurboHttpBackgroundPluginGate.cs"


def read(path, encoding="utf-8"):
    with open(path, encoding=encoding, errors="replace") as f:
        return f.read()


def load_check_repo():
    spec = importlib.util.spec_from_file_location("check_repo", os.path.join(HERE, "check_repo.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class Fixture(unittest.TestCase):
    def setUp(self):
        # check_repo.py reads with bare open() calls, as a one-shot script may; keep the test output readable.
        warnings.simplefilter("ignore", ResourceWarning)
        self.check = load_check_repo()
        real_root = self.check.ROOT
        wanted = []
        for f in self.check.tracked():
            if f.endswith(".asmdef") or f.startswith("Plugins/") or f == GATE:
                wanted.append(f)
            elif f.startswith("Runtime/") and f.endswith(".cs") and not f.startswith("Runtime/Transport/BouncyCastle/Lib/"):
                text = read(os.path.join(real_root, f))
                if ('"__Internal"' in text or f in self.check.SECTRUST_FILES
                        or any(f == pair[2] for pair in self.check.RESULT_CODE_PAIRS)):
                    wanted.append(f)
        self.tmp = tempfile.mkdtemp(prefix="check-repo-asmdef-")
        self.addCleanup(shutil.rmtree, self.tmp, True)
        for f in wanted:
            os.makedirs(os.path.dirname(os.path.join(self.tmp, f)), exist_ok=True)
            shutil.copyfile(os.path.join(real_root, f), os.path.join(self.tmp, f))
        self.files = wanted
        self.check.ROOT = self.tmp

    def edit_asmdef(self, path, **changes):
        full = os.path.join(self.tmp, path)
        data = json.loads(read(full, "utf-8-sig"))
        for k, v in changes.items():
            if v is None:
                data.pop(k, None)
            else:
                data[k] = v
        with open(full, "w", encoding="utf-8") as f:
            json.dump(data, f)

    def edit_text(self, path, old, new):
        full = os.path.join(self.tmp, path)
        text = read(full)
        self.assertIn(old, text, path)
        with open(full, "w", encoding="utf-8") as f:
            f.write(text.replace(old, new, 1))

    def asmdef_errors(self):
        return self.check.check_asmdef(self.files)

    def native_errors(self):
        return self.check.check_native(self.files)

    def assertReported(self, errors, *needles):
        self.assertTrue([e for e in errors if all(n in e for n in needles)], f"expected {needles} in {errors}")


class AsmdefSettingsTests(Fixture):
    def test_repository_asmdefs_pass(self):
        self.assertEqual([], self.asmdef_errors())

    def test_bouncycastle_losing_its_define_constraint_fails(self):
        # Without TURBOHTTP_BOUNCYCASTLE the glue and the vendored library would compile into every project (#196).
        self.edit_asmdef(BOUNCY, defineConstraints=[])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.Transport.BouncyCastle", "defineConstraints")

    def test_vendored_library_losing_its_define_constraint_fails(self):
        # Unconstrained, TurboHTTP.SecureProtocol compiles in every project and a Mono player at Managed
        # Stripping Level Disabled copies it to Managed/ although nothing can call it (#870).
        self.edit_asmdef(SECURE_PROTOCOL, defineConstraints=[])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.SecureProtocol", "defineConstraints")

    def test_auto_referenced_flips_fail(self):
        self.edit_asmdef(JSON_ASMDEF, autoReferenced=False)
        self.edit_asmdef(TESTING, autoReferenced=None)  # Unity's default is true
        errors = self.asmdef_errors()
        self.assertReported(errors, "TurboHTTP.JSON", "autoReferenced: true")
        self.assertReported(errors, "TurboHTTP.Testing", "autoReferenced: false")

    def test_feature_modules_losing_no_engine_references_fail(self):
        # With the flag true, Unity and the shadow build compile these modules without UnityEngine, so an
        # engine call fails the build; check_asmdef keeps the flag from being turned back off (#866).
        for module in ("Auth", "Cache", "Files", "Middleware", "RateLimit", "Retry", "Testing"):
            with self.subTest(module=module):
                path = f"Runtime/{module}/TurboHTTP.{module}.asmdef"
                self.assertTrue(json.loads(read(os.path.join(self.tmp, path), "utf-8-sig"))["noEngineReferences"], path)
                self.edit_asmdef(path, noEngineReferences=False)
                self.assertReported(self.asmdef_errors(), f"TurboHTTP.{module} must keep noEngineReferences: true")
                self.edit_asmdef(path, noEngineReferences=None)  # Unity's default is false
                self.assertReported(self.asmdef_errors(), f"TurboHTTP.{module} must keep noEngineReferences: true")
                self.edit_asmdef(path, noEngineReferences=True)
        self.assertEqual([], self.asmdef_errors())

    def test_platform_excludes_are_pinned(self):
        self.edit_asmdef("Runtime/Transport/TurboHTTP.Transport.asmdef", excludePlatforms=[])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.Transport ", "excludePlatforms ['WebGL']")

    def test_reference_to_an_excluded_platform_assembly_fails(self):
        # TurboHTTP.Complete references Transport (no WebGL); both keep the exclusion. A new assembly that
        # references Transport without excluding WebGL is reported even before it gets a table entry.
        self.check.ASMDEF_EXPECTED["TurboHTTP.Complete"] = (True, [], [], [])
        self.edit_asmdef(COMPLETE, excludePlatforms=[])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.Complete references TurboHTTP.Transport", "WebGL")

    def test_complete_references_are_exact(self):
        refs = json.loads(read(os.path.join(self.tmp, COMPLETE), "utf-8-sig"))["references"]
        self.edit_asmdef(COMPLETE, references=refs + ["TurboHTTP.Transport.BouncyCastle"])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.Complete must reference exactly",
                            "extra ['TurboHTTP.Transport.BouncyCastle']")
        self.edit_asmdef(COMPLETE, references=[r for r in refs if r != "TurboHTTP.Testing"])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.Complete must reference exactly", "missing ['TurboHTTP.Testing']")

    def test_every_tests_asmdef_needs_unity_include_tests(self):
        self.edit_asmdef(TESTS_RUNTIME, defineConstraints=[])
        self.assertReported(self.asmdef_errors(), TESTS_RUNTIME, "UNITY_INCLUDE_TESTS")
        # Also for a test assembly the table does not know yet.
        os.makedirs(os.path.join(self.tmp, "Tests", "Extra"))
        with open(os.path.join(self.tmp, "Tests", "Extra", "TurboHTTP.Tests.Extra.asmdef"), "w") as f:
            json.dump({"name": "TurboHTTP.Tests.Extra", "references": ["TurboHTTP.Core"]}, f)
        self.files.append("Tests/Extra/TurboHTTP.Tests.Extra.asmdef")
        errors = self.asmdef_errors()
        self.assertReported(errors, "Tests/Extra/TurboHTTP.Tests.Extra.asmdef", "UNITY_INCLUDE_TESTS")
        self.assertReported(errors, "TurboHTTP.Tests.Extra", "no ASMDEF_EXPECTED entry")

    def test_unitask_constraint_needs_its_version_define(self):
        self.edit_asmdef(UNITASK, versionDefines=[])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.UniTask ", "versionDefines", "com.cysharp.unitask")

    def test_system_text_json_constraint_needs_its_version_define(self):
        self.edit_asmdef(SYSTEM_TEXT_JSON, versionDefines=[])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.JSON.SystemTextJson ", "versionDefines",
                            "org.nuget.system.text.json")

    def test_system_text_json_adapter_stays_opt_in_and_off_other_modules(self):
        # Without its define constraint the adapter would compile in every project, which has no System.Text.Json.
        self.edit_asmdef(SYSTEM_TEXT_JSON, defineConstraints=[])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.JSON.SystemTextJson", "defineConstraints")
        self.edit_asmdef(SYSTEM_TEXT_JSON, defineConstraints=["TURBOHTTP_USE_SYSTEM_TEXT_JSON"],
                         references=["TurboHTTP.JSON", "TurboHTTP.Transport"])
        self.assertReported(self.asmdef_errors(), "TurboHTTP.JSON.SystemTextJson", "TurboHTTP.Transport")


class PluginGateTests(Fixture):
    def test_repository_plugins_pass(self):
        self.assertEqual([], self.native_errors())

    def test_gate_list_is_parsed_from_the_editor_gate(self):
        define, gated = self.check.plugin_gate(self.files)
        self.assertEqual("TURBOHTTP_BACKGROUND_NETWORKING", define)
        self.assertEqual([ANDROIDLIB, IOS_BRIDGE], gated)

    def test_constrained_androidlib_outside_the_gate_fails(self):
        # The .androidlib folder is a plugin: its importer constraint alone did not keep it out of a build.
        self.edit_text(GATE, f'"{ANDROIDLIB}",', "")
        self.assertReported(self.native_errors(), ANDROIDLIB, "add it to GatedPluginPaths")

    def test_constrained_ios_plugin_outside_the_gate_fails(self):
        self.edit_text(IOS_TRUST + ".meta", "defineConstraints: []", "defineConstraints:\n  - TURBOHTTP_BACKGROUND_NETWORKING")
        self.assertReported(self.native_errors(), IOS_TRUST, "add it to GatedPluginPaths")

    def test_gated_path_must_be_a_plugin_with_the_gate_define(self):
        self.edit_text(GATE, f'"{IOS_BRIDGE}",', f'"{IOS_BRIDGE}",\n            "Plugins/iOS/Missing.mm",')
        self.edit_text(ANDROIDLIB + ".meta", "  - TURBOHTTP_BACKGROUND_NETWORKING", "  - SOMETHING_ELSE")
        errors = self.native_errors()
        self.assertReported(errors, "Plugins/iOS/Missing.mm", "not a native plugin")
        self.assertReported(errors, ANDROIDLIB, "must be exactly [TURBOHTTP_BACKGROUND_NETWORKING]")

    def test_androidlib_without_a_namespace_fails(self):
        # AGP 8 (Unity 6) no longer takes the namespace from the manifest's package attribute (#865).
        gradle = ANDROIDLIB + "/build.gradle"
        self.edit_text(gradle, "namespace 'com.turbohttp.background'", "// namespace 'com.turbohttp.background'")
        self.assertReported(self.native_errors(), gradle, "declares no namespace")

    def test_androidlib_namespace_must_match_the_manifest_package(self):
        gradle = ANDROIDLIB + "/build.gradle"
        self.edit_text(gradle, "namespace 'com.turbohttp.background'", 'namespace = "com.turbohttp.other"')
        self.assertReported(self.native_errors(), gradle, "differs from the package")

    def test_androidlib_with_a_namespace_and_lint_block_passes(self):
        gradle = ANDROIDLIB + "/build.gradle"
        self.assertIn("namespace 'com.turbohttp.background'", read(os.path.join(self.tmp, gradle)))
        self.assertEqual([], [e for e in self.native_errors() if ANDROIDLIB in e])

    def test_androidlib_with_only_lint_options_fails(self):
        gradle = ANDROIDLIB + "/build.gradle"
        self.edit_text(gradle, "        lint {", "        lintOld {")
        self.assertReported(self.native_errors(), gradle, "lintOptions {} without a lint {} block")

    def test_unparsable_gate_fails(self):
        self.edit_text(GATE, "GatedPluginPaths", "PluginPaths")
        self.assertReported(self.native_errors(), "cannot parse")


class SamplesListedTests(Fixture):
    def test_sample_asmdef_missing_from_package_json_fails(self):
        shutil.copyfile(os.path.join(HERE, "..", "..", "package.json"), os.path.join(self.tmp, "package.json"))
        os.makedirs(os.path.join(self.tmp, "Samples~", "99-Unlisted"))
        path = "Samples~/99-Unlisted/TurboHTTP.Samples.Unlisted.asmdef"
        with open(os.path.join(self.tmp, path), "w") as f:
            json.dump({"name": "TurboHTTP.Samples.Unlisted", "references": ["TurboHTTP.Core"]}, f)
        self.files.append(path)
        # check_docs also scans README/Documentation~ through doc_snippets, which keeps the real ROOT.
        errors = [e for e in self.check.check_docs([f for f in self.files if f.startswith("Samples~/")])
                  if re.search(r"Samples~/99-Unlisted", e)]
        self.assertReported(errors, "Samples~/99-Unlisted", "package.json does not list it")


class NamespaceTests(unittest.TestCase):
    """check_namespaces over a scratch copy of every asmdef and the Runtime/ and Editor/ C# files (#809)."""

    HAPPY_EYEBALLS = "Runtime/Core/HappyEyeballsOptions.cs"

    def setUp(self):
        warnings.simplefilter("ignore", ResourceWarning)
        self.check = load_check_repo()
        real_root = self.check.ROOT
        self.files = [f for f in self.check.tracked()
                      if f.endswith(".asmdef") or (f.startswith(("Runtime/", "Editor/")) and f.endswith(".cs")
                                                   and not f.startswith("Runtime/Transport/BouncyCastle/Lib/"))]
        self.tmp = tempfile.mkdtemp(prefix="check-repo-namespace-")
        self.addCleanup(shutil.rmtree, self.tmp, True)
        for f in self.files:
            os.makedirs(os.path.dirname(os.path.join(self.tmp, f)), exist_ok=True)
            shutil.copyfile(os.path.join(real_root, f), os.path.join(self.tmp, f))
        self.check.ROOT = self.tmp

    def write(self, path, text):
        full = os.path.join(self.tmp, path)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8") as f:
            f.write(text)
        if path not in self.files:
            self.files.append(path)

    def errors(self):
        return self.check.check_namespaces(self.files)

    def test_repository_passes_with_the_allow_listed_happy_eyeballs_options(self):
        self.assertIn("namespace TurboHTTP.Transport.Connection", read(os.path.join(self.tmp, self.HAPPY_EYEBALLS)))
        self.assertEqual([], self.errors())

    def test_namespace_of_another_module_fails(self):
        self.write("Runtime/Cache/Stray.cs", "namespace TurboHTTP.Retry\n{\n    internal sealed class Stray { }\n}\n")
        errors = self.errors()
        self.assertEqual(1, len(errors), errors)
        self.assertIn("Runtime/Cache/Stray.cs:1: namespace TurboHTTP.Retry is not TurboHTTP.Cache", errors[0])

    def test_prefix_without_a_dot_is_not_a_child(self):
        self.write("Runtime/Core/Stray.cs", "namespace TurboHTTP.CoreExtras\n{\n}\n")
        self.assertTrue([e for e in self.errors() if "namespace TurboHTTP.CoreExtras is not TurboHTTP.Core" in e])

    def test_child_namespace_passes(self):
        self.write("Runtime/Transport/Http2/Extra.cs", "namespace TurboHTTP.Transport.Http2.Extra\n{\n}\n")
        self.assertEqual([], self.errors())

    def test_allow_list_entry_covers_only_its_file(self):
        # The same Transport namespace in another Core file is still rejected.
        self.write("Runtime/Core/Stray.cs", "namespace TurboHTTP.Transport.Connection\n{\n}\n")
        errors = self.errors()
        self.assertEqual(1, len(errors), errors)
        self.assertIn("Runtime/Core/Stray.cs:1", errors[0])

    def test_stale_allow_list_entry_fails(self):
        # Once HappyEyeballsOptions moves to TurboHTTP.Core (#1607), its entry must go too.
        text = read(os.path.join(self.tmp, self.HAPPY_EYEBALLS))
        self.write(self.HAPPY_EYEBALLS, text.replace("namespace TurboHTTP.Transport.Connection", "namespace TurboHTTP.Core", 1))
        errors = self.errors()
        self.assertEqual(1, len(errors), errors)
        self.assertIn(f"NAMESPACE_EXCEPTIONS lists {self.HAPPY_EYEBALLS}", errors[0])

    def test_type_in_the_global_namespace_fails(self):
        self.write("Runtime/Cache/Stray.cs", "using System;\n\ninternal static class Stray { }\n")
        errors = self.errors()
        self.assertEqual(1, len(errors), errors)
        self.assertIn("Runtime/Cache/Stray.cs:3: type declared outside any namespace", errors[0])

    def test_global_type_before_a_namespace_block_fails(self):
        self.write("Runtime/Cache/Stray.cs",
                   "[Serializable]\npublic sealed partial class Stray { }\n\nnamespace TurboHTTP.Cache\n{\n}\n")
        errors = self.errors()
        self.assertEqual(1, len(errors), errors)
        self.assertIn("Runtime/Cache/Stray.cs:2: type declared outside any namespace", errors[0])

    def test_attribute_only_assembly_info_passes(self):
        self.write("Runtime/Cache/AssemblyInfo2.cs", "using System.Runtime.CompilerServices;\n\n"
                   "[assembly: InternalsVisibleTo(\"TurboHTTP.Tests.Runtime\")]\n// class mentioned in a comment\n")
        self.assertEqual([], self.errors())

    def test_file_outside_every_assembly_fails(self):
        # Runtime/TurboHTTP.Complete.asmdef owns every Runtime/ folder without an asmdef of its own.
        self.write("Runtime/Loose.cs", "namespace TurboHTTP.Loose\n{\n}\n")
        self.assertTrue([e for e in self.errors() if "Runtime/Loose.cs:1: namespace TurboHTTP.Loose is not TurboHTTP.Complete" in e])
        self.files.remove(COMPLETE)
        self.assertTrue([e for e in self.errors() if "Runtime/Loose.cs is in no assembly" in e])


class SecTrustDriftTests(Fixture):
    """The iOS bridge and the macOS verifier are two copies of one evaluation (#920)."""

    def test_repository_implementations_pass(self):
        self.assertEqual([], self.native_errors())

    def test_case_missing_from_the_bridge_mapping_fails(self):
        self.edit_text(IOS_TRUST, "            case errSecNotTrusted:\n", "")
        self.assertReported(self.native_errors(), "errSec mappings differ", "errSecNotTrusted")

    def test_case_mapped_to_another_result_in_csharp_fails(self):
        self.edit_text(APPLE_TRUST, "return ResultNotTimeValid;", "return ResultInvalid;")
        self.assertReported(self.native_errors(), "errSec mappings differ")

    def test_changed_default_result_fails(self):
        self.edit_text(APPLE_TRUST, "default:\n                    return ResultInvalid;",
                       "default:\n                    return ResultUntrustedRoot;")
        self.assertReported(self.native_errors(), "errSec mappings differ")

    def test_wrong_csharp_errsec_value_fails(self):
        self.edit_text(APPLE_TRUST, "ErrSecCreateChainFailed = -25318", "ErrSecCreateChainFailed = -25300")
        self.assertReported(self.native_errors(), APPLE_TRUST, "errSecCreateChainFailed must be -25318")

    def test_code_mapped_outside_the_switch_fails(self):
        self.edit_text(APPLE_TRUST, "switch (errorCode)",
                       "if (errorCode == -67901) return ResultUntrustedRoot;\n            switch (errorCode)")
        self.assertReported(self.native_errors(), APPLE_TRUST, "must be one switch")

    def test_macos_verifier_with_its_own_mapping_fails(self):
        self.edit_text(MAC_TRUST, "AppleTrustVerifier.MapEvaluationError(errorCode)", "OwnMapping(errorCode)")
        self.assertReported(self.native_errors(), MAC_TRUST, "AppleTrustVerifier.MapEvaluationError")

    def test_bridge_not_using_its_mapping_fails(self):
        self.edit_text(IOS_TRUST, "return MapEvaluationError(errorRef, outStatus);", "return kTurboTrustInvalid;")
        self.assertReported(self.native_errors(), IOS_TRUST, "with MapEvaluationError")

    def test_option_changed_on_macos_only_fails(self):
        self.edit_text(MAC_TRUST, "SecTrustSetNetworkFetchAllowed(trust, 0);",
                       "SecTrustSetNetworkFetchAllowed(trust, 1);")
        self.assertReported(self.native_errors(), "options differ", "SecTrustSetNetworkFetchAllowed(trust, 1)")

    def test_host_name_dropped_from_the_bridge_policy_fails(self):
        self.edit_text(IOS_TRUST, "SecPolicyCreateSSL(true, (CFStringRef)hostName.ref)",
                       "SecPolicyCreateSSL(true, NULL)")
        self.assertReported(self.native_errors(), "options differ", "SecPolicyCreateSSL(1, NULL)")

    def test_hardening_option_on_one_side_only_fails(self):
        self.edit_text(IOS_TRUST, "        CFHolder date(",
                       "        SecTrustSetOptions((SecTrustRef)trust.ref, kSecTrustOptionRequireRevPerCert);\n"
                       "        CFHolder date(")
        self.assertReported(self.native_errors(), "options differ",
                            "SecTrustSetOptions(trust, kSecTrustOptionRequireRevPerCert)")

    def test_hardening_option_on_both_sides_passes(self):
        self.edit_text(IOS_TRUST, "        CFHolder date(",
                       "        SecTrustSetNetworkFetchAllowed((SecTrustRef)trust.ref, false);\n        CFHolder date(")
        self.edit_text(MAC_TRUST, "            double unixSeconds",
                       "            SecTrustSetNetworkFetchAllowed(trust, 0);\n            double unixSeconds")
        self.assertEqual([], self.native_errors())

    def test_anchor_call_outside_the_test_anchor_block_fails(self):
        call = "osStatus = SecTrustSetAnchorCertificatesOnly(trust, 1);"
        self.edit_text(MAC_TRUST, call, "")
        self.edit_text(MAC_TRUST, "double unixSeconds", call + "\n            double unixSeconds")
        self.assertReported(self.native_errors(), "options differ", "SecTrustSetAnchorCertificatesOnly(trust, 1)")

    def test_certificate_size_cap_changed_on_one_side_fails(self):
        self.edit_text(MAC_TRUST, "MaxCertificateBytes = 64 * 1024", "MaxCertificateBytes = 128 * 1024")
        self.assertReported(self.native_errors(), "certificate size cap differs")


class BlockingWaitTests(unittest.TestCase):
    """The unitynunit rule against unbounded .GetAwaiter().GetResult() waits in Tests/ (#896)."""

    def setUp(self):
        warnings.simplefilter("ignore", ResourceWarning)
        self.check = load_check_repo()

    def errors(self, path, text):
        self.check.ROOT = tempfile.mkdtemp(prefix="check-repo-blocking-")
        self.addCleanup(shutil.rmtree, self.check.ROOT, True)
        full = os.path.join(self.check.ROOT, path)
        os.makedirs(os.path.dirname(full))
        with open(full, "w", encoding="utf-8") as f:
            f.write(text)
        return self.check.check_unity_nunit([path])

    def test_repository_passes(self):
        self.assertEqual([], self.check.check_unity_nunit(self.check.tracked()))

    def test_unbounded_wait_fails(self):
        errors = self.errors("Tests/Runtime/Transport/XTests.cs",
                             "Task.Run(async () =>\n{\n    await x;\n}).GetAwaiter().GetResult();\n")
        self.assertEqual(1, len(errors), errors)
        self.assertIn("Tests/Runtime/Transport/XTests.cs:4: .GetAwaiter().GetResult() waits without a bound", errors[0])

    def test_wait_split_over_lines_fails(self):
        self.assertEqual([1], self.check.blocking_waits("x.GetAwaiter()\n    .GetResult();\n"))
        self.assertEqual([1], self.check.blocking_waits("x.GetAwaiter() // why\n    .GetResult();\n"))

    def test_only_the_helper_file_is_exempt(self):
        wait = "task.GetAwaiter().GetResult();\n"
        self.assertEqual([], self.errors("Tests/Runtime/AssertAsync.cs", wait))
        self.assertEqual(1, len(self.errors("Tests/Editor/AssertAsync.cs", wait)))

    def test_marker_with_a_reason_passes(self):
        waits = self.check.blocking_waits
        self.assertEqual([], waits("x.GetAwaiter().GetResult(); // blocking-ok: a synchronous Read\n"))
        self.assertEqual([], waits("// blocking-ok: a synchronous Read\nx.GetAwaiter().GetResult();\n"))
        self.assertEqual([1], waits("x.GetAwaiter().GetResult(); // blocking-ok:\n"))
        self.assertEqual([3], waits("// blocking-ok: a synchronous Read\n\nx.GetAwaiter().GetResult();\n"))

    def test_strings_and_comments_are_ignored(self):
        self.assertEqual([], self.check.blocking_waits(
            'Contains("x.GetAwaiter().GetResult()"); // x.GetAwaiter().GetResult()\n'))


if __name__ == "__main__":
    unittest.main()
