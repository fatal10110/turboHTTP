#!/usr/bin/env python3
"""Tests for the member-level public API baseline gate (#620): api_baseline.py and the ApiLister tool.

Builds a small netstandard2.1 library twice (one copy without a public member) with the local .NET SDK, no
network, and checks that the gate passes on an unchanged build and fails, naming the member, when it is gone.
Run: python3 Tools~/ci/test_api_baseline.py
"""
import json
import os
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import api_baseline  # noqa: E402

LIBRARY = """
using System;
namespace Sample.Api
{
    public class Widget
    {
        public const int Answer = 42;
        public Widget(string name, int size = 3) { Name = name; }
        public string Name { get; protected set; }
        public event EventHandler Changed;
        public T Echo<T>(T value) where T : class => value;
#if !REMOVED
        public void Gone(ref int counter, out bool done) { done = true; }
#endif
        internal void Hidden() { Changed?.Invoke(this, EventArgs.Empty); }
        protected virtual void OnChanged() { }
        public sealed class Part { public int Id; }
        private sealed class Secret { public int Id; }
    }
    public static class WidgetExtensions { public static Widget Named(this Widget w, params string[] names) => w; }
    public enum Mode : byte { Off = 0, On = 1 }
    internal sealed class Internal { public void Visible() { } }
}
"""

PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.1</TargetFramework>
    <AssemblyName>Sample.Api</AssemblyName>
    <DefineConstants>{defines}</DefineConstants>
    <OutputPath>{out}</OutputPath>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
  </PropertyGroup>
</Project>
"""


def build_library(root, name, defines):
    src = os.path.join(root, name)
    os.makedirs(src)
    out = os.path.join(root, name + "-bin")
    with open(os.path.join(src, "Sample.Api.csproj"), "w") as fh:
        fh.write(PROJECT.format(defines=defines, out=out + os.sep))
    with open(os.path.join(src, "Library.cs"), "w") as fh:
        fh.write(LIBRARY)
    subprocess.run(["dotnet", "build", src, "-nologo", "-v:q", "-clp:NoSummary"], check=True, capture_output=True,
                   text=True)
    return out


class ApiBaselineTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.full = build_library(cls.tmp.name, "full", "")
        cls.removed = build_library(cls.tmp.name, "removed", "REMOVED")
        cls.lister = api_baseline.build_lister(os.path.join(cls.tmp.name, "lister"))

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def setUp(self):
        self.baseline = tempfile.mkdtemp(dir=self.tmp.name)

    def run_gate(self, bin_dir, update=False):
        return api_baseline.run(["Sample.Api"], bin_dir, self.baseline, update, lister=self.lister)

    def test_unchanged_build_passes(self):
        self.assertEqual(self.run_gate(self.full, update=True), [])
        self.assertEqual(self.run_gate(self.full), [])

    def test_removed_member_fails_with_its_signature(self):
        self.run_gate(self.full, update=True)
        problems = self.run_gate(self.removed)
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("1 line(s) removed or changed, 0 added", problems[0])
        self.assertIn("-  public void Gone(ref int counter, out bool done)", problems[0])

    def test_added_member_fails(self):
        self.run_gate(self.removed, update=True)
        problems = self.run_gate(self.full)
        self.assertEqual(len(problems), 1, problems)
        self.assertIn("+  public void Gone(ref int counter, out bool done)", problems[0])

    def test_listing_covers_members_and_hides_internals(self):
        self.run_gate(self.full, update=True)
        with open(os.path.join(self.baseline, "Sample.Api" + api_baseline.SUFFIX), encoding="utf-8") as fh:
            text = fh.read()
        self.assertTrue(text.startswith("# Public API of Sample.Api"))
        lines = api_baseline.read_baseline(os.path.join(self.baseline, "Sample.Api" + api_baseline.SUFFIX))
        for expected in [
            "public class Sample.Api.Widget",
            "  public const int Answer = 42",
            "  public .ctor(string name, int size = 3)",
            "  public string Name { get; protected set; }",
            "  public event System.EventHandler Changed",
            "  public T Echo<T>(T value) where T : class",
            "  protected virtual void OnChanged()",
            "public sealed class Sample.Api.Widget.Part",
            "  public int Id",
            "public static class Sample.Api.WidgetExtensions",
            "  public static Sample.Api.Widget Named(this Sample.Api.Widget w, params string[] names)",
            "public enum Sample.Api.Mode : byte",
            "  On = 1",
        ]:
            self.assertIn(expected, lines)
        for hidden in ("Hidden", "Secret", "Internal", "value__"):
            self.assertFalse([l for l in lines if hidden in l], hidden)

    def test_missing_and_stale_baseline_files_fail(self):
        problems = self.run_gate(self.full)
        self.assertEqual(len(problems), 1)
        self.assertIn("Sample.Api.api.txt is missing", problems[0])
        self.run_gate(self.full, update=True)
        open(os.path.join(self.baseline, "Old.Module" + api_baseline.SUFFIX), "w").close()
        problems = self.run_gate(self.full)
        self.assertEqual(len(problems), 1)
        self.assertIn("Old.Module is not a shipping assembly", problems[0])

    def test_missing_dll_fails(self):
        problems = api_baseline.run(["Not.Built"], self.full, self.baseline, lister=self.lister)
        self.assertEqual(len(problems), 1)
        self.assertIn("no Not.Built.dll", problems[0])

    def test_shipping_assemblies(self):
        root = tempfile.mkdtemp(dir=self.tmp.name)
        for path, data in [("Runtime/Core/A.asmdef", {"name": "TurboHTTP.Core"}),
                           ("Runtime/UniTask/U.asmdef", {"name": "TurboHTTP.UniTask", "defineConstraints": ["TURBOHTTP_UNITASK"]}),
                           ("Runtime/Transport/BouncyCastle/Lib/S.asmdef", {"name": "TurboHTTP.SecureProtocol"}),
                           ("Editor/E.asmdef", {"name": "TurboHTTP.Editor"}),
                           ("Tests/Runtime/T.asmdef", {"name": "TurboHTTP.Tests.Runtime"}),
                           ("Samples~/S/S.asmdef", {"name": "TurboHTTP.Samples.S"})]:
            os.makedirs(os.path.dirname(os.path.join(root, path)), exist_ok=True)
            with open(os.path.join(root, path), "w") as fh:
                json.dump(data, fh)
        self.assertEqual(api_baseline.shipping_assemblies(root),
                         ["TurboHTTP.Core", "TurboHTTP.Editor", "TurboHTTP.UniTask"])
        self.assertEqual(api_baseline.shipping_assemblies(root, no_unitask=True), ["TurboHTTP.Core", "TurboHTTP.Editor"])

    def test_opt_in_assemblies_read_from_their_variant(self):
        root = tempfile.mkdtemp(dir=self.tmp.name)
        for path, data in [("Runtime/Core/A.asmdef", {"name": "TurboHTTP.Core"}),
                           ("Runtime/JSON.SystemTextJson/J.asmdef",
                            {"name": "TurboHTTP.JSON.SystemTextJson", "defineConstraints": ["TURBOHTTP_USE_SYSTEM_TEXT_JSON"]}),
                           ("Tests/Runtime/JSON/SystemTextJson/T.asmdef",
                            {"name": "TurboHTTP.Tests.JSON.SystemTextJson",
                             "defineConstraints": ["UNITY_INCLUDE_TESTS", "TURBOHTTP_USE_SYSTEM_TEXT_JSON"]})]:
            os.makedirs(os.path.dirname(os.path.join(root, path)), exist_ok=True)
            with open(os.path.join(root, path), "w") as fh:
                json.dump(data, fh)
        self.assertEqual(api_baseline.opt_in_assemblies(root),
                         {"TurboHTTP.JSON.SystemTextJson": api_baseline.OPT_IN_BINS["TURBOHTTP_USE_SYSTEM_TEXT_JSON"]})
        self.assertIn("editor-opt-in", api_baseline.OPT_IN_BINS["TURBOHTTP_USE_SYSTEM_TEXT_JSON"])
        self.assertIn("TurboHTTP.JSON.SystemTextJson", api_baseline.opt_in_assemblies())

    def test_committed_baseline_covers_every_shipping_assembly(self):
        names = api_baseline.shipping_assemblies()
        files = {f[:-len(api_baseline.SUFFIX)] for f in os.listdir(api_baseline.BASELINE_DIR)
                 if f.endswith(api_baseline.SUFFIX)}
        self.assertEqual(sorted(files), names)


if __name__ == "__main__":
    unittest.main()
