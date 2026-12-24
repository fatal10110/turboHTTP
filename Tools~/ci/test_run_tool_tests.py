#!/usr/bin/env python3
"""Tests of run_tool_tests.py: a failing, broken or empty test file must fail the run."""
import contextlib
import io
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import run_tool_tests  # noqa: E402

CASE = "import unittest\nclass T(unittest.TestCase):\n    def test_it(self):\n        self.assertTrue({})\n"


class RunToolTestsTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)

    def write(self, name, text, directory="a"):
        os.makedirs(os.path.join(self.tmp.name, directory), exist_ok=True)
        with open(os.path.join(self.tmp.name, directory, name), "w", encoding="utf-8") as f:
            f.write(text)

    def failed(self):
        with contextlib.redirect_stdout(io.StringIO()):
            names = run_tool_tests.run_all(run_tool_tests.find_tests(self.tmp.name, ["a"]), 2)
        return sorted(os.path.basename(n) for n in names)

    def test_only_the_files_that_do_not_pass_are_reported(self):
        self.write("test_good.py", CASE.format(True))
        self.write("test_bad.py", CASE.format(False))
        self.write("test_broken.py", "import no_such_module\n")
        self.write("test_empty.py", "")
        self.assertEqual(["test_bad.py", "test_broken.py", "test_empty.py"], self.failed())

    def test_a_directory_without_tests_stops_the_run(self):
        self.write("test_good.py", CASE.format(True))
        os.makedirs(os.path.join(self.tmp.name, "b"))
        with self.assertRaises(SystemExit):
            run_tool_tests.find_tests(self.tmp.name, ["a", "b"])

    def test_the_real_directories_hold_every_test_file_once(self):
        tests = run_tool_tests.find_tests()
        self.assertEqual(len(tests), len(set(tests)))
        for name in run_tool_tests.SLOW:
            self.assertIn(name, [os.path.basename(t) for t in tests])


if __name__ == "__main__":
    unittest.main()
