#!/usr/bin/env python3
"""Tests for the Core public type cap of check_repo.py (#77, #1847).

Each test writes a small Runtime/Core tree and its type list into a scratch root and runs check_core_api
on it. Before #1847 the cap counted declaring lines, so every extra partial file of a public type used one
of its places.
"""
import fnmatch
import importlib.util
import os
import re
import shutil
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))


def load_check_repo():
    spec = importlib.util.spec_from_file_location("check_repo", os.path.join(HERE, "check_repo.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def read(path):
    with open(os.path.join(REPO, path), encoding="utf-8-sig") as f:
        return f.read()


class CoreTypeCapTests(unittest.TestCase):
    def setUp(self):
        self.check = load_check_repo()
        self.tmp = tempfile.mkdtemp(prefix="check-repo-coreapi-")
        self.addCleanup(shutil.rmtree, self.tmp, True)
        self.check.ROOT = self.tmp
        self.files = []

    def write(self, path, text):
        full = os.path.join(self.tmp, path)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8") as f:
            f.write(text)
        self.files.append(path)

    def source(self, path, *declarations):
        body = "".join(f"    {d} {{ }}\n" for d in declarations)
        self.write(path, "namespace TurboHTTP.Core\n{\n" + body + "}\n")

    def errors(self, *listed):
        names = sorted(f"TurboHTTP.Core.{n}" for n in listed)
        self.write(self.check.CORE_API_BASELINE, f"# count: {len(names)}\n" + "".join(n + "\n" for n in names))
        return self.check.check_core_api(self.files)

    def client_in_four_files_and(self, others):
        """A partial Client in four files plus `others` one-line types; returns the names to list."""
        for part in ("", ".Plugins", ".Send", ".Dispose"):
            self.source(f"Runtime/Core/Client{part}.cs", "public sealed partial class Client")
        names = [f"T{i}" for i in range(others)]
        self.source("Runtime/Core/Others.cs", *[f"public sealed class {n}" for n in names])
        return ["Client"] + names

    def test_partial_type_counts_once_against_the_cap(self):
        self.assertEqual(60, self.check.CORE_PUBLIC_TYPE_CAP)
        self.assertEqual([], self.errors(*self.client_in_four_files_and(59)))

    def test_one_type_over_the_cap_fails(self):
        errors = self.errors(*self.client_in_four_files_and(60))
        self.assertEqual(["coreapi: Runtime/Core declares 61 public types; the cap is 60 (#77)"], errors)

    def test_generic_arity_is_a_type_of_its_own(self):
        listed = self.client_in_four_files_and(58)
        self.source("Runtime/Core/Generic.cs", "public sealed class Client<T>")
        self.assertEqual([], self.errors(*listed, "Client`1"))
        self.source("Runtime/Core/Generic2.cs", "public sealed class Client<TKey, TValue>")
        self.assertEqual(1, len(self.errors(*listed, "Client`1", "Client`2")))

    def test_unlisted_public_type_fails(self):
        listed = self.client_in_four_files_and(1)
        self.source("Runtime/Core/Stray.cs", "public sealed partial class Stray")
        errors = self.errors(*listed)
        self.assertEqual(1, len(errors), errors)
        self.assertIn("Runtime/Core/Stray.cs: public type TurboHTTP.Core.Stray is not in", errors[0])

    def test_second_type_with_a_listed_name_fails(self):
        # A nested type is listed by its simple name, so without this an unlisted Holder.T0 would pass.
        listed = self.client_in_four_files_and(1)
        self.write("Runtime/Core/Holder.cs", "namespace TurboHTTP.Core\n{\n    public static class Holder\n    {\n"
                                             "        public sealed class T0 { }\n    }\n}\n")
        errors = self.errors(*listed, "Holder")
        self.assertEqual(1, len(errors), errors)
        self.assertIn("TurboHTTP.Core.T0 is declared 2 times", errors[0])
        self.assertIn("Runtime/Core/Holder.cs", errors[0])


class RepositoryTests(unittest.TestCase):
    def test_repository_core_types_pass(self):
        check = load_check_repo()
        self.assertEqual([], check.check_core_api(check.tracked()))

    def test_analyzer_baseline_lines_of_the_client_still_exist(self):
        for entry in read("Tools~/ci/analyzer-baseline.txt").splitlines():
            if entry.startswith("#") or "|Runtime/Core/UHttpClient" not in entry:
                continue
            _, path, line = entry.split("|", 2)
            self.assertTrue(line in [source.strip() for source in read(path).splitlines()], f"stale entry: {entry}")

    def test_hot_group_covers_every_file_of_the_client(self):
        pattern = re.search(r"`uhttpclient` \(([^)]+)\)", read(".lanewright/README.md")).group(1)
        check = load_check_repo()
        parts = [found[1] for found in check.core_public_types(check.tracked()) if found[0] == "TurboHTTP.Core.UHttpClient"]
        self.assertGreater(len(parts), 1)
        for path in parts:
            self.assertTrue(fnmatch.fnmatchcase(path, pattern), f"{path} is not in the hot group {pattern}")


if __name__ == "__main__":
    unittest.main()
