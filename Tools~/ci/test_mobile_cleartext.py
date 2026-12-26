#!/usr/bin/env python3
"""Tests for the mobile-cleartext run of the Unity-free tests (Tools~/unit-tests/run.sh --mobile-cleartext, #1917).

The run turns the default of AllowCleartext off with a define in CleartextTrafficPolicy. These tests prove from the
compile-time condition that the define changes no release build and never allows cleartext, that only its own shadow
variant sets it, and that socket_tests.py selects a new test that opens a socket. No DLLs and no dotnet.
"""
import itertools
import os
import re
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(ROOT, "Tools~", "unit-tests"))
import shadow_build  # noqa: E402
import socket_tests  # noqa: E402

DEFINE = shadow_build.MOBILE_CLEARTEXT_DEFINE
VARIANT = "editor-mobile-cleartext"
POLICY = "Runtime/Core/CleartextTrafficPolicy.cs"
CONSTANT = re.compile(r"^#if (.+)\n\s*private const bool DefaultAllow = false;\n#else\n"
                      r"\s*private const bool DefaultAllow = true;\n#endif$", re.M)


def default_allow(condition, defines):
    """The value of DefaultAllow for a set of defines."""
    expression = re.sub(r"\w+", lambda m: str(m.group() in defines), condition)
    expression = expression.replace("&&", " and ").replace("||", " or ").replace("!", " not ")
    return not eval(expression, {"__builtins__": {}})  # only True/False, and/or/not and parentheses are left


def mobile_player(defines):
    return bool({"UNITY_IOS", "UNITY_ANDROID"} & defines) and "UNITY_EDITOR" not in defines


class MobileCleartextDefineTest(unittest.TestCase):
    def setUp(self):
        with open(os.path.join(ROOT, POLICY), encoding="utf-8-sig") as f:
            found = CONSTANT.findall(f.read().replace("\r\n", "\n"))
        self.assertEqual(1, len(found), "DefaultAllow must have one #if with both values")
        self.condition = found[0]
        symbols = sorted(set(re.findall(r"\w+", self.condition)))
        self.assertEqual(sorted(["UNITY_IOS", "UNITY_ANDROID", "UNITY_EDITOR", shadow_build.TEST_DEFINE, DEFINE]), symbols)
        self.builds = [{s for s, on in zip(symbols, bits) if on}
                       for bits in itertools.product((False, True), repeat=len(symbols))]

    def test_a_release_build_ignores_the_define(self):
        for defines in self.builds:
            if shadow_build.TEST_DEFINE not in defines:
                self.assertEqual(not mobile_player(defines), default_allow(self.condition, defines), defines)

    def test_a_build_without_the_define_keeps_the_platform_default(self):
        for defines in self.builds:
            if DEFINE not in defines:
                self.assertEqual(not mobile_player(defines), default_allow(self.condition, defines), defines)

    def test_the_define_never_allows_cleartext(self):
        for defines in self.builds:
            if default_allow(self.condition, defines | {DEFINE}):
                self.assertTrue(default_allow(self.condition, defines - {DEFINE}), defines)
        self.assertFalse(default_allow(self.condition, {"UNITY_EDITOR", shadow_build.TEST_DEFINE, DEFINE}))

    def test_only_the_shadow_variant_sets_the_define(self):
        self.assertEqual([VARIANT], [v for v, (_, added, _) in shadow_build.DEFINE_VARIANTS.items() if DEFINE in added])
        self.assertNotIn(DEFINE, shadow_build.COMMON_DEFINES + shadow_build.OPT_IN_DEFINES)
        self.assertFalse([v for v, (_, extra, _) in shadow_build.VARIANTS.items() if DEFINE in extra])
        # Nothing the package ships, and no player build script, mentions it: only the condition itself.
        tracked = subprocess.run(["git", "grep", "-l", DEFINE, "--", "Runtime", "Editor", "Tests", "Samples~", "Plugins",
                                  "Tools~/unity", "Tools~/bench", "package.json"],
                                 cwd=ROOT, capture_output=True, text=True)
        self.assertEqual([POLICY], tracked.stdout.split(), tracked.stderr)


SERVER = """namespace N
{
    internal sealed class LoopServer { private readonly TcpListener _listener; }
}
"""
FIXTURE = """namespace N
{
    // A comment that names TcpListener and LoopServer selects nothing.
    [TestFixture]
    public class %s
    {
        [Test]
        public void Sends() { %s }
    }
}
"""


class SocketTestSelectionTest(unittest.TestCase):
    def fixtures(self, **files):
        with tempfile.TemporaryDirectory() as tmp:
            for name, text in files.items():
                with open(os.path.join(tmp, name + ".cs"), "w", encoding="utf-8") as f:
                    f.write(text)
            loaded = socket_tests.load([tmp])
            clauses = socket_tests.test_filter(loaded, socket_tests.select(loaded))
        return [c.replace("FullyQualifiedName~N.", "") for c in clauses.split("|") if c]

    def test_a_test_that_opens_a_socket_is_selected(self):
        for body in ("new TcpListener(a, 0);", "new Socket(a, b, c);", "new RawSocketTransport();",
                     'Get("http://127.0.0.1:" + port);', 'new Uri("ws://example.test/chat");'):
            self.assertEqual(["Own"], self.fixtures(Own=FIXTURE % ("Own", body)), body)

    def test_a_test_that_uses_a_shared_server_is_selected(self):
        wrapper = SERVER.replace("LoopServer", "Wrapper").replace("TcpListener", "LoopServer")
        self.assertEqual(["Direct", "Wrapped"], self.fixtures(
            Server=SERVER, Wrapper=wrapper, Direct=FIXTURE % ("Direct", "new LoopServer();"),
            Wrapped=FIXTURE % ("Wrapped", "new Wrapper();"), Other=FIXTURE % ("Other", "Assert.Pass();")))

    def test_a_fixture_passes_it_on_to_derived_fixtures_only(self):
        self.assertEqual(["Base", "Derived"], self.fixtures(
            Base=FIXTURE % ("Base", "new TcpListener(a, 0);"),
            Derived=FIXTURE % ("Derived : Base", ""),
            Reader=FIXTURE % ("Reader", "Check(Base.Cases);")))

    def test_the_repository_selection_holds_the_transport_tests_and_not_the_in_memory_ones(self):
        files = socket_tests.load(socket_tests.ROOTS)
        clauses = socket_tests.test_filter(files, socket_tests.select(files)).split("|")
        prefix = "FullyQualifiedName~TurboHTTP.Tests."
        for name in ("Transport.Http1.RawSocketTransportTests", "MobileCleartext.MobileCleartextDefaultTests",
                     "Samples.AttemptRetryInterceptorTests"):
            self.assertIn(prefix + name, clauses)
        # In memory, and the slowest third of the whole suite.
        self.assertNotIn(prefix + "Transport.Http2.Http2ConnectionTests", clauses)

    def test_every_excluded_fixture_exists(self):
        files = socket_tests.load(socket_tests.ROOTS)
        known = {space + "." + t for _, space, types in files.values() for t in types}
        with open(os.path.join(ROOT, "Tools~", "unit-tests", "excluded-mobile-cleartext.txt")) as f:
            excluded = [x.strip() for x in f if x.strip() and not x.startswith("#")]
        self.assertTrue(excluded)
        self.assertEqual([], [x for x in excluded if x not in known])


if __name__ == "__main__":
    unittest.main()
