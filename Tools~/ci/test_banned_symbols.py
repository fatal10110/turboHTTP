#!/usr/bin/env python3
"""Regression test for the banned-API list (Tools~/ci/BannedSymbols.txt): sync-over-async (#181) and the
IL2CPP/AOT-unsafe reflection and UnityWebRequest bans (#876).

Compiles one scratch file under the shadow-build settings (Shadow.props, which wires the banned-API
analyzer to BannedSymbols.txt) and checks that every banned call raises RS0030, that the allowed lines
(awaiting, object.GetType, Array.CreateInstance, new T()) do not, and that shadow_build.py would report each
hit as a new warning (it is not in analyzer-baseline.txt), which fails check.sh. RS0030 matches exact
documentation ids, so each overload has its own line: before #876 only Activator.CreateInstance(Type) was
banned and the other Activator, Type.GetType, Assembly.Load*/GetType/GetTypes, AppDomain.Load and
UnityWebRequest lines compiled without a warning.

Needs the .NET SDK (dotnet on PATH); no Unity DLLs (a stub stands in for UnityWebRequest). Builds in
.build/banned-symbols-selftest.
"""
import collections
import os
import shutil
import sys
import unittest
from xml.sax.saxutils import escape

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import shadow_build  # noqa: E402

WORK = os.path.join(shadow_build.ROOT, ".build", "banned-symbols-selftest")

# Each statement line ends with "// banned" (must raise RS0030) or "// allowed" (must not).
SCRATCH = """using System;
using System.Configuration.Assemblies;
using System.Globalization;
using System.Reflection;
using System.Threading.Tasks;

namespace TurboHTTP.BannedSymbolsSelfTest
{
    internal static class Scratch
    {
        internal static void ValueTaskGetResult() => new ValueTask().GetAwaiter().GetResult(); // banned
        internal static int ValueTaskOfTGetResult() => new ValueTask<int>(1).GetAwaiter().GetResult(); // banned
        internal static void TaskGetResult() => Task.CompletedTask.GetAwaiter().GetResult(); // banned
        internal static int TaskOfTGetResult() => Task.FromResult(1).GetAwaiter().GetResult(); // banned
        internal static int TaskResult() => Task.FromResult(1).Result; // banned
        internal static void TaskWait() => Task.CompletedTask.Wait(); // banned

        internal static async Task<int> Awaited()
        {
            await new ValueTask().ConfigureAwait(false); // allowed
            return await new ValueTask<int>(1).ConfigureAwait(false); // allowed
        }

        // IL2CPP/AOT-unsafe reflection (#876): every overload, since RS0030 matches exact documentation ids.
        internal static void Activators(Type t, Binder b, CultureInfo c, object[] a)
        {
            Activator.CreateInstance(t); // banned
            Activator.CreateInstance(t, true); // banned
            Activator.CreateInstance(t, a); // banned
            Activator.CreateInstance(t, a, a); // banned
            Activator.CreateInstance(t, BindingFlags.Public, b, a, c); // banned
            Activator.CreateInstance(t, BindingFlags.Public, b, a, c, a); // banned
            Activator.CreateInstance<Scratch2>(); // banned
            Array.CreateInstance(t, 1); // allowed
        }

        // A new() constraint lowers to Activator.CreateInstance<T> in IL, but RS0030 sees a type-parameter object
        // creation, not the call, so the generic ban covers explicit calls only.
        internal static T Constrained<T>() where T : new() => new T(); // allowed

        internal static void TypeLookups(Func<AssemblyName, Assembly> r, Func<Assembly, string, bool, Type> f, object o)
        {
            Type.GetType("A"); // banned
            Type.GetType("A", true); // banned
            Type.GetType("A", true, true); // banned
            Type.GetType("A", r, f); // banned
            Type.GetType("A", r, f, true); // banned
            Type.GetType("A", r, f, true, true); // banned
            o.GetType(); // allowed
            typeof(Scratch).Assembly.GetName(); // allowed
        }

        internal static void Assemblies(Assembly asm, AssemblyName n, byte[] raw)
        {
            Assembly.Load("A"); // banned
            Assembly.Load(n); // banned
            Assembly.Load(raw); // banned
            Assembly.Load(raw, raw); // banned
            Assembly.LoadFrom("a.dll"); // banned
            Assembly.LoadFrom("a.dll", raw, AssemblyHashAlgorithm.SHA1); // banned
            Assembly.LoadFile("a.dll"); // banned
#pragma warning disable CS0618 // obsolete; banned all the same
            Assembly.LoadWithPartialName("A"); // banned
            Assembly.ReflectionOnlyLoad("A"); // banned
            Assembly.ReflectionOnlyLoad(raw); // banned
            Assembly.ReflectionOnlyLoadFrom("a.dll"); // banned
#pragma warning restore CS0618
            Assembly.UnsafeLoadFrom("a.dll"); // banned
            asm.LoadModule("m", raw); // banned
            asm.LoadModule("m", raw, raw); // banned
            AppDomain.CurrentDomain.Load("A"); // banned
            AppDomain.CurrentDomain.Load(n); // banned
            AppDomain.CurrentDomain.Load(raw); // banned
            AppDomain.CurrentDomain.Load(raw, raw); // banned
            asm.GetType("A"); // banned
            asm.GetType("A", true); // banned
            asm.GetType("A", true, true); // banned
            asm.GetTypes(); // banned
            asm.GetExportedTypes(); // banned
        }

        // The UnityWebRequest ban (CLAUDE.md section 3) matches by documentation id, so a stub with the real full
        // name stands in for UnityEngine.UnityWebRequestModule.dll (the shadow build flags AudioClipHandler with it).
        internal static void Unity() => new UnityEngine.Networking.UnityWebRequest(); // banned
    }

    internal sealed class Scratch2
    {
    }
}

namespace UnityEngine.Networking
{
    public class UnityWebRequest
    {
    }
}
"""


def marked_lines(marker):
    return {i for i, line in enumerate(SCRATCH.splitlines(), 1) if line.rstrip().endswith("// " + marker)}


@unittest.skipUnless(shutil.which("dotnet"), "dotnet SDK not on PATH")
class SyncOverAsyncBanTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        # A fresh directory every run: an up-to-date incremental build would not re-report warnings.
        shutil.rmtree(WORK, ignore_errors=True)
        os.makedirs(WORK)
        cls.scratch = os.path.join(WORK, "Scratch.cs")
        with open(cls.scratch, "w", encoding="utf-8") as f:
            f.write(SCRATCH)
        project = os.path.join(WORK, "BannedSymbolsSelfTest.csproj")
        with open(project, "w", encoding="utf-8") as f:
            f.write("\n".join([
                '<Project Sdk="Microsoft.NET.Sdk">',
                f'  <Import Project="{escape(os.path.join(shadow_build.CI, "Shadow.props"))}" />',
                "  <PropertyGroup><AssemblyName>TurboHTTP.BannedSymbolsSelfTest</AssemblyName></PropertyGroup>",
                f'  <ItemGroup><Compile Include="{escape(cls.scratch)}" /></ItemGroup>',
                "</Project>", ""]))
        # The same build invocation and diagnostic parser as the shadow build.
        cls.code, cls.diags, cls.output = shadow_build.build(project)

    def rs0030(self):
        # MSBuild may print a diagnostic more than once (CI's SDK does); dedupe exact repeats the way
        # shadow_build.main does before counting.
        seen, hits = set(), []
        for d in self.diags:
            ident = (d["file"], d["line"], d["rule"], d["msg"])
            if d["rule"] == "RS0030" and os.path.basename(d["file"]) == "Scratch.cs" and ident not in seen:
                seen.add(ident)
                hits.append(d)
        return hits

    def test_scratch_project_builds(self):
        errors = [d for d in self.diags if d["kind"] == "error"]
        self.assertEqual(self.code, 0, self.output[-3000:])
        self.assertEqual(errors, [])

    def test_every_blocking_wait_raises_rs0030(self):
        hit = {int(d["line"]) for d in self.rs0030() if d["kind"] == "warning"}
        missing = sorted(marked_lines("banned") - hit)
        self.assertEqual(missing, [], "no RS0030 on scratch lines %s:\n%s" % (
            missing, "\n".join(SCRATCH.splitlines()[i - 1].strip() for i in missing)))

    def test_awaiting_is_not_flagged(self):
        flagged = sorted(marked_lines("allowed") & {int(d["line"]) for d in self.rs0030()})
        self.assertEqual(flagged, [])

    def test_shadow_build_reports_the_hits_as_new_warnings(self):
        found = collections.Counter(shadow_build.baseline_key(d) for d in self.rs0030())
        with open(shadow_build.BASELINE, encoding="utf-8") as f:
            base = collections.Counter(l.rstrip("\n") for l in f if l.strip() and not l.startswith("#"))
        new = found - base
        self.assertEqual(sum(new.values()), len(marked_lines("banned")))
        lines = SCRATCH.splitlines()
        self.assertEqual({k.split("|", 2)[2] for k in new}, {lines[i - 1].strip() for i in marked_lines("banned")})


if __name__ == "__main__":
    unittest.main()
