#!/usr/bin/env python3
"""Tests for the Asset Store package (#101): store_package.py and its step in release.yml.

No network: the builds read temporary git repositories, and one reads this repository's HEAD.
Run: python3 Tools~/release/test_store_package.py
"""
import contextlib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import store_package  # noqa: E402

REPO = "https://github.com/fatal10110/turboHTTP"
P = "Assets/TurboHTTP/"


def git(cwd, *args):
    env = dict(store_package.unitask_pin.clean_git_env(), GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@t",
               GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t@t")
    return subprocess.run(["git", "-c", "init.defaultBranch=main", "-c", "commit.gpgsign=false", "-c",
                           "tag.gpgsign=false", "-c", "core.autocrlf=false"] + list(args), cwd=cwd, env=env,
                          check=True, capture_output=True, text=True).stdout.strip()


def meta(guid):
    return f"fileFormatVersion: 2\nguid: {guid * 32}\n"


README = """[logo](Documentation~/Guide.md) [badge]: not a definition
[![b](https://img.shields.io/x.svg)](Documentation~/Guide.md#part)
[samples](Samples~/) [license](LICENSE.md) [notices](Third-Party%20Notices.md) [top](#top)
[dev](Development~/docs/README.md#a) [how](CONTRIBUTING.md) [tests](Tests/ "the tests")
<a href="AGENTS.md">agents</a>
[ref]: Tools~/run.sh

`handlers[0](Documentation~/Guide.md)`

```csharp
handlers[0](context); // [x](Documentation~/Guide.md)
```
"""

# A package in the repository's shape: one of each kind of thing the store copy keeps or leaves out.
FIXTURE = {
    "package.json": '{"name": "p", "samples": [{"path": "Samples~/01-Basic"}]}\n',
    "package.json.meta": meta("1"),
    "README.md": README,
    "README.md.meta": meta("2"),
    "LICENSE.md": "MIT\n",
    "LICENSE.md.meta": meta("3"),
    "Third-Party Notices.md": "notices\n",
    "Third-Party Notices.md.meta": meta("4"),
    "Runtime.meta": meta("5"),
    "Runtime/A.cs": "class A {}\r\n",
    "Runtime/A.cs.meta": meta("6"),
    "Runtime/AGENTS.md": "internal\n",
    "Runtime/AGENTS.md.meta": meta("7"),
    "Runtime/.hidden": "x\n",
    "Samples~/01-Basic/Basic.cs": "class Basic {}\n",
    "Samples~/01-Basic/Basic.asmdef": '{"name": "Basic"}\n',
    "Documentation~/Guide.md": "[back](../README.md) [s](../Samples~/01-Basic/Basic.cs) [t](../Tests/T.cs)\n",
    "Documentation~/Modules/Core.md": "[guide](../Guide.md#part)\n",
    "Tests.meta": meta("8"),
    "Tests/T.cs": "class T {}\n",
    "Tests/T.cs.meta": meta("9"),
    "AGENTS.md": "agents\n",
    "AGENTS.md.meta": meta("a"),
    "CLAUDE.md": "claude\n",
    "CONTRIBUTING.md": "contributing\n",
    "CONTRIBUTING.md.meta": meta("b"),
    "Development~/docs/README.md": "dev\n",
    "Tools~/run.sh": "true\n",
    ".github/workflows/ci.yml": "x\n",
    ".npmignore": "x\n",
}

EXPECTED = sorted(P + n for n in (
    "Documentation/Guide.md", "Documentation/Guide.md.meta", "Documentation/Modules.meta",
    "Documentation/Modules/Core.md", "Documentation/Modules/Core.md.meta", "Documentation.meta",
    "LICENSE.md", "LICENSE.md.meta", "README.md", "README.md.meta", "Runtime.meta", "Runtime/A.cs",
    "Runtime/A.cs.meta", "Samples.meta", "Samples/01-Basic.meta", "Samples/01-Basic/Basic.asmdef",
    "Samples/01-Basic/Basic.asmdef.meta", "Samples/01-Basic/Basic.cs", "Samples/01-Basic/Basic.cs.meta",
    "Third-Party Notices.md", "Third-Party Notices.md.meta", "package.json", "package.json.meta",
)) + ["Assets/TurboHTTP.meta"]


class Repo(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.root = os.path.join(self.dir, "repo")
        os.mkdir(self.root)
        git(self.root, "init", "-q")
        self.commit(FIXTURE)
        git(self.root, "tag", "-a", "v1.2.3", "-m", "x")

    def tearDown(self):
        shutil.rmtree(self.dir)

    def commit(self, files):
        for name, text in files.items():
            path = os.path.join(self.root, name)
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "w", newline="") as f:
                f.write(text)
        git(self.root, "add", "-A")
        git(self.root, "commit", "-q", "-m", "x")
        return git(self.root, "rev-parse", "HEAD")

    def cli(self, ref, out, root=None, env=None):
        """Runs the script in its own process; returns (exit code, zip path, stderr)."""
        proc = subprocess.run([sys.executable, os.path.join(HERE, "store_package.py"), ref, "--out",
                               os.path.join(self.dir, out), "--root", root or self.root],
                              capture_output=True, text=True, env=dict(os.environ, **(env or {})))
        return proc.returncode, proc.stdout.strip(), proc.stderr

    def zip_of(self, ref, out="out", **kw):
        code, path, err = self.cli(ref, out, **kw)
        self.assertEqual(code, 0, err)
        with open(path, "rb") as f:
            return f.read()

    def entries(self, ref="v1.2.3"):
        with zipfile.ZipFile(io.BytesIO(self.zip_of(ref))) as z:
            return {name: z.read(name) for name in z.namelist()}


class Reproducible(Repo):
    def test_two_builds_of_one_commit_are_byte_identical(self):
        first = self.zip_of("v1.2.3", "one", env={"PYTHONHASHSEED": "1", "TZ": "UTC"})
        # A second clone, with other file times, a dirty working tree, and a later commit checked out.
        clone = os.path.join(self.dir, "clone")
        git(self.dir, "clone", "-q", self.root, clone)
        with open(os.path.join(clone, "Runtime", "A.cs"), "w") as f:
            f.write("changed\n")
        git(clone, "commit", "-q", "-a", "-m", "later")
        with open(os.path.join(clone, "Runtime", "Untracked.cs"), "w") as f:
            f.write("untracked\n")
        os.utime(os.path.join(clone, "README.md"), (0, 0))
        second = self.zip_of("v1.2.3", "two", root=clone, env={"PYTHONHASHSEED": "2", "TZ": "Asia/Tokyo"})
        self.assertEqual(first, second)

    def test_order_times_and_modes_are_fixed(self):
        with zipfile.ZipFile(io.BytesIO(self.zip_of("v1.2.3"))) as z:
            infos = z.infolist()
        self.assertEqual([i.filename for i in infos], sorted(i.filename for i in infos))
        self.assertEqual({(i.date_time, i.compress_type, i.external_attr >> 16, i.create_system) for i in infos},
                         {((1980, 1, 1, 0, 0, 0), zipfile.ZIP_STORED, 0o100644, 3)})


class Layout(Repo):
    def test_keeps_the_package_and_leaves_out_tests_and_internal_files(self):
        entries = self.entries()
        self.assertEqual(sorted(entries), sorted(EXPECTED))
        self.assertEqual(entries[P + "Runtime/A.cs"], b"class A {}\r\n")
        self.assertEqual(entries[P + "Runtime/A.cs.meta"], meta("6").encode())
        self.assertEqual(json.loads(entries[P + "package.json"])["samples"][0]["path"], "Samples/01-Basic")

    def test_generated_metas_have_guids_from_the_path_alone(self):
        before = self.entries()
        self.commit({"Samples~/01-Basic/Basic.cs": "class Basic { int x; }\n"})
        after = self.entries("HEAD")
        generated = [n for n in before if n.startswith((P + "Samples", P + "Documentation"))
                     and n.endswith(".meta")] + ["Assets/TurboHTTP.meta"]
        self.assertEqual({n: before[n] for n in generated}, {n: after[n] for n in generated})
        guids = [re.search(rb"guid: ([0-9a-f]{32})", before[n]).group(1) for n in generated]
        self.assertEqual(len(set(guids)), len(generated))
        # A changed GUID breaks the references in a customer's project: pinned.
        self.assertIn(b"guid: aaac5580aff95bdb8634f46b809a77ca\n", before[P + "Samples.meta"])
        for name, importer in (("Samples.meta", b"folderAsset: yes\nDefaultImporter:"),
                               ("Samples/01-Basic/Basic.cs.meta", b"MonoImporter:"),
                               ("Samples/01-Basic/Basic.asmdef.meta", b"AssemblyDefinitionImporter:"),
                               ("Documentation/Guide.md.meta", b"TextScriptImporter:")):
            self.assertIn(importer, before[P + name], name)


class Links(Repo):
    def test_left_out_targets_point_at_github_at_the_tag(self):
        entries = self.entries("refs/tags/v1.2.3")
        readme = entries[P + "README.md"].decode()
        blob = f"{REPO}/blob/v1.2.3/"
        for expected in ("[logo](Documentation/Guide.md)", "(Documentation/Guide.md#part)", "[samples](Samples/)",
                         "[license](LICENSE.md)", "(Third-Party%20Notices.md)", "[top](#top)",
                         f"[dev]({blob}Development~/docs/README.md#a)", f"[how]({blob}CONTRIBUTING.md)",
                         f'[tests]({REPO}/tree/v1.2.3/Tests "the tests")', f'href="{blob}AGENTS.md"',
                         f"[ref]: {blob}Tools~/run.sh",
                         "`handlers[0](Documentation~/Guide.md)`", "// [x](Documentation~/Guide.md)"):
            self.assertIn(expected, readme)
        self.assertEqual(entries[P + "Documentation/Guide.md"].decode(),
                         f"[back](../README.md) [s](../Samples/01-Basic/Basic.cs) [t]({blob}Tests/T.cs)\n")

    def test_a_commit_links_to_its_full_id(self):
        commit = git(self.root, "rev-parse", "HEAD")
        # A commit written relative to a tag is a commit: GitHub has no `v1.2.3^0`.
        for number, ref in enumerate(("HEAD", "v1.2.3^0", "v1.2.3^{}", "refs/tags/v1.2.3~0")):
            with self.subTest(ref=ref):
                code, path, err = self.cli(ref, f"out{number}")
                self.assertEqual(code, 0, err)
                self.assertEqual(os.path.basename(path), f"TurboHTTP-{commit[:12]}-asset-store.zip")
                with zipfile.ZipFile(path) as z:
                    self.assertIn(f"{REPO}/blob/{commit}/CONTRIBUTING.md", z.read(P + "README.md").decode())


class Refused(Repo):
    def assertRefused(self, message, ref="HEAD"):
        code, _, err = self.cli(ref, "refused")
        self.assertEqual(code, 1, err)
        self.assertIn(message, err)
        self.assertFalse(os.path.exists(os.path.join(self.dir, "refused")) and
                         os.listdir(os.path.join(self.dir, "refused")))

    def test_dangling_link(self):
        self.commit({"Documentation~/Guide.md": "[gone](Missing.md)\n"})
        self.assertRefused("Documentation~/Guide.md: dangling link 'Missing.md'")

    def test_path_over_the_store_limit(self):
        name = "Runtime/" + "a" * (151 - len(P + "Runtime/.cs.meta")) + ".cs"
        self.commit({name: "x\n", name + ".meta": meta("c")})
        self.assertRefused("path of 151 characters")

    def test_asset_without_meta(self):
        self.commit({"Runtime/B.cs": "class B {}\n"})
        self.assertRefused(f"missing {P}Runtime/B.cs.meta")

    def test_unknown_top_level_entry(self):
        self.commit({"Extras/readme.txt": "x\n"})
        self.assertRefused("'Extras' is neither kept nor left out")

    def test_file_type_without_a_meta_template(self):
        self.commit({"Samples~/01-Basic/Scene.unity": "x\n"})
        self.assertRefused("no .meta template")

    def test_symlink(self):
        # A mode 120000 entry written straight into the index: needs no symlink support from the host.
        target = git(self.root, "hash-object", "-w", "Runtime/A.cs")
        git(self.root, "update-index", "--add", "--cacheinfo", f"120000,{target},Runtime/link.cs")
        git(self.root, "commit", "-q", "-m", "link")
        self.assertRefused("a symlink or submodule")

    def test_unknown_ref(self):
        self.assertRefused("is not a tag or commit", "v9.9.9")


class SelfCheck(unittest.TestCase):
    def entries(self):
        entries = {P + n: b"x\n" for n in ("README.md", "LICENSE.md", "Third-Party Notices.md", "Runtime/A.cs")}
        entries[P + "package.json"] = b"{}"
        names = list(entries) + [P + "Runtime", "Assets/TurboHTTP"]
        entries.update({n + ".meta": f"guid: {i:032x}\n".encode() for i, n in enumerate(names)})
        return entries

    def test_a_clean_copy_passes(self):
        self.assertEqual(store_package.check(self.entries()), [])

    def test_each_problem_is_reported(self):
        for name, data, message in (
                (P + "Runtime/AGENTS.md", b"x", "internal file"),
                (P + "Tests/T.cs", b"x", "internal file"),
                (P + "Samples~/S.cs", b"x", "internal file"),
                (P + "Runtime/.hidden", b"x", "internal file"),
                (P + "Runtime/Gone.cs.meta", b"guid: " + b"f" * 32 + b"\n", "orphan"),
                (P + "Runtime/A.cs.meta", b"guid: " + b"0" * 32 + b"\n", "duplicate guid"),
                (P + "Runtime/A.cs.meta", b"fileFormatVersion: 2\n", "no guid"),
                (P + "README.md", b"[x](Nope.md)", "dangling link"),
                (P + "package.json", b'{"samples": [{"path": "Samples~/01"}]}', "sample path")):
            errors = store_package.check(dict(self.entries(), **{name: data}))
            self.assertTrue(any(message in e for e in errors), f"{name}: {message}: {errors}")
        entries = self.entries()
        del entries[P + "package.json"], entries[P + "package.json.meta"]
        self.assertIn(f"missing {P}package.json", store_package.check(entries))


class ThisRepository(unittest.TestCase):
    def test_head_builds_and_passes_its_own_check(self):
        # Fails on the pull request, not at release time, when a new file cannot go into the store copy.
        with tempfile.TemporaryDirectory() as out, contextlib.redirect_stderr(io.StringIO()):
            path, entries = store_package.build("HEAD", out)
            self.assertTrue(os.path.isfile(path))
        self.assertIn(P + "package.json", entries)
        self.assertIn(P + "Samples/01-BasicUsage.meta", entries)
        self.assertFalse([n for n in entries if "/Tests/" in n or "~/" in n])


class ReleaseWorkflow(unittest.TestCase):
    def setUp(self):
        with open(os.path.join(store_package.ROOT, ".github", "workflows", "release.yml")) as f:
            self.text = f.read()

    def test_the_zip_is_attached_by_the_last_step(self):
        steps = re.split(r"(?m)^      - ", self.text)
        self.assertIn("gh release create", steps[-2])
        self.assertIn("'Tools~/release/store_package.py' \"$TAG\"", steps[-1])
        self.assertIn('gh release upload "$TAG" "$zip"', steps[-1])

    def test_no_new_permission_and_no_secret(self):
        permissions = re.findall(r"(?m)^ *permissions:\n((?: +[a-z-]+: \w+\n)+)", self.text)
        self.assertEqual([p.split() for p in permissions], [["contents:", "read"], ["contents:", "write"]])
        self.assertNotIn("secrets.", self.text)


if __name__ == "__main__":
    unittest.main()
