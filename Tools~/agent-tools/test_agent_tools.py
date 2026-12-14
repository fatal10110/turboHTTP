"""Tests for the token-saving lane tools: agent_env's stop signalling (through `lw stopcheck`),
look.py (C# lookups) and issue_slice.py. GitHub is replaced by a fake gh script."""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
LOOK = HERE / "look.py"
SLICE = HERE / "issue_slice.py"

FAKE_GH = textwrap.dedent('''\
    #!/usr/bin/env python3
    import json, os, sys
    data = json.load(open(os.environ["FAKE_GH_DATA"]))
    key = " ".join(sys.argv[1:])
    for k, v in data.items():
        if key.startswith(k):
            print(json.dumps(v)); sys.exit(0)
    sys.stderr.write("fake gh: no answer for " + key); sys.exit(1)
''')


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp()).resolve()
        self.state = self.tmp / "wt" / ".lanewright"
        self.state.mkdir(parents=True)
        gh = self.tmp / "gh"
        gh.write_text(FAKE_GH)
        gh.chmod(0o755)
        self.gh_data = self.tmp / "gh.json"
        self.env = dict(os.environ, LW_STATE=str(self.state), AGENT_TOOLS_GH=str(gh), FAKE_GH_DATA=str(self.gh_data))

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def gh(self, data):
        self.gh_data.write_text(json.dumps(data))

    def run_py(self, script, *args, check=True):
        r = subprocess.run([sys.executable, str(script), *map(str, args)], capture_output=True, text=True, env=self.env)
        if check and r.returncode:
            self.fail(f"{script.name} {args}: rc={r.returncode} {r.stderr}")
        return r


FAKE_LW = textwrap.dedent('''\
    import sys
    # lw --state S stopcheck PATH...: the banner and exit 3 for a path inside a stopping worktree.
    paths = sys.argv[4:]
    if any(p == "/stopping" or p.startswith("/stopping/") for p in paths):
        print("### STOP: run r1 is stopping. Update your worklog, push nothing more, and return status stopped.")
        sys.exit(3)
''')


class StopBanner(Base):
    """agent_env.stop_banner asks the lw CLI the resolved profile names; with none it says nothing."""

    def setUp(self):
        super().setUp()
        sys.path.insert(0, str(HERE))
        import agent_env
        self.agent_env = agent_env
        self._state = os.environ.get("LW_STATE")
        os.environ["LW_STATE"] = str(self.state)

    def tearDown(self):
        if self._state is None:
            os.environ.pop("LW_STATE", None)
        else:
            os.environ["LW_STATE"] = self._state
        super().tearDown()

    def test_no_profile_no_banner(self):
        self.assertEqual(self.agent_env.stop_banner(["/stopping"]), "")

    def test_banner_only_for_a_stopping_worktree(self):
        cli = self.tmp / "lw.py"
        cli.write_text(FAKE_LW)
        node = self.tmp / "node"
        node.write_text("#!/bin/sh\nexec %s \"$@\"\n" % sys.executable)
        node.chmod(0o755)
        (self.state / "profile.json").write_text(json.dumps({"cli": str(cli)}))
        old_path = os.environ["PATH"]
        os.environ["PATH"] = f"{self.tmp}{os.pathsep}{old_path}"
        try:
            self.assertTrue(self.agent_env.stop_banner(["/stopping/x"]).startswith("### STOP: run r1"))
            self.assertEqual(self.agent_env.stop_banner(["/elsewhere"]), "")
            self.assertEqual(self.agent_env.stop_banner([]), "")
        finally:
            os.environ["PATH"] = old_path

    def test_cache_root_follows_the_state_dir(self):
        self.assertEqual(self.agent_env.cache_root(), self.state / ".cache")


class LookTool(Base):
    def test_batches_ranges_cs_and_rg(self):
        src = self.tmp / "src"
        (src / "Sub").mkdir(parents=True)
        (src / "Sub" / "Conn.cs").write_text(textwrap.dedent("""\
            namespace X
            {
                /// <summary>A connection.</summary>
                internal sealed partial class Conn : IDisposable
                {
                    private int _next = 1;

                    /// <summary>Allocates an id.</summary>
                    [MethodImpl(MethodImplOptions.AggressiveInlining)]
                    public int Allocate(int step)
                    {
                        if (step > 0) { return _next += step; }
                        return _next;
                    }

                    public bool IsAlive => _next > 0;

                    public int Count { get; private set; }

                    public Conn(int n) { _next = n; }

                    public void Other() { Allocate(1); }
                }
            }
            """))
        (src / "Other.cs").write_text("class Other { void Allocate() { } }\n")
        out = self.run_py(LOOK, "--root", src, "Sub/Conn.cs:1-2", "cs:.:Conn.Allocate,IsAlive,Count", "cs:Sub:Conn",
                          "rg:.:Other", "rgl:.:return").stdout
        self.assertIn("1\tnamespace X", out)
        self.assertIn("8\t        /// <summary>Allocates an id.</summary>", out)
        self.assertIn("14\t        }", out)
        self.assertNotIn("Other.cs:1-1 (Conn.Allocate)", out, "Type.Member stays inside the type")
        self.assertIn("16\t        public bool IsAlive => _next > 0;", out)
        self.assertIn("18\t        public int Count { get; private set; }", out)
        self.assertRegex(out, r"Conn\.cs:3-23 \(Conn\)")
        self.assertIn("Other.cs:1:class Other", out)
        self.assertNotIn("### STOP", out)

    def test_call_sites_are_not_declarations(self):
        f = self.tmp / "C.cs"
        f.write_text("class C {\n  void A() { return; }\n  void B() {\n    A();\n    var x = A();\n  }\n}\n")
        out = self.run_py(LOOK, f"cs:{f}:A").stdout
        self.assertEqual(out.count("== "), 1, out)

    def test_caps_long_output(self):
        f = self.tmp / "big.txt"
        f.write_text("\n".join(f"line {i}" for i in range(1, 400)))
        out = self.run_py(LOOK, f"{f}:1-399", "--max", "20").stdout
        self.assertIn("20\tline 20", out)
        self.assertNotIn("21\tline 21", out)
        self.assertIn("more lines cut", out)


BODY = textwrap.dedent('''\
    <!-- seed-key: H2-01 -->
    ## Summary
    HPACK desync.

    ## Location
    - `Runtime/Transport/Http2/Http2Connection.ReadLoop.cs:220` — drop

    ## Acceptance criteria
    - [ ] decode every block

    ## Context
    See #13 and #12; plan in `Development/docs/phases/phase-03b-http2.md`, journal `Development~/docs/implementation-journal/2026-11-x.md`.
''')


class IssueSlice(Base):
    def setUp(self):
        super().setUp()
        self.gh({"issue view 11": {"number": 11, "title": "[HTTP/2] HPACK", "state": "OPEN", "milestone": {"title": "v1.0-beta"},
                 "labels": [{"name": "area:http2"}], "body": BODY,
                 "comments": [{"createdAt": "2026-10-19T00:00:00Z", "body": "still open on main"}]},
                 "issue view 12": {"number": 12, "title": "[HTTP/2] trailers", "state": "OPEN"},
                 "issue view 13": {"number": 13, "title": "[HTTP/2] stream ids", "state": "CLOSED"}})

    def test_slice_prints_body_refs_and_paths(self):
        out = self.run_py(SLICE, "11").stdout
        self.assertIn("#11 [OPEN] [HTTP/2] HPACK  (v1.0-beta)  labels: area:http2", out)
        self.assertNotIn("seed-key", out)
        self.assertIn("- [ ] decode every block", out)
        self.assertIn("still open on main", out)
        # Bodies written before #6 name `Development/...`; newer ones name `Development~/...`.
        self.assertIn("Development/docs/phases/phase-03b-http2.md", out)
        self.assertIn("Development~/docs/implementation-journal/2026-11-x.md", out)
        self.assertIn("#12 [OPEN] [HTTP/2] trailers", out)
        self.assertIn("#13 [CLOSED] [HTTP/2] stream ids", out)

    def test_section_and_cache(self):
        self.assertIn("decode every block", self.run_py(SLICE, "11", "--section", "acceptance").stdout)
        self.gh({})  # GitHub gone: the cache still answers
        self.assertIn("HPACK desync.", self.run_py(SLICE, "11", "--no-refs").stdout)


if __name__ == "__main__":
    unittest.main()
