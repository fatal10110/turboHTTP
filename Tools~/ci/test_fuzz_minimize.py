#!/usr/bin/env python3
"""Tools~/fuzz/minimize.sh must never replace a work corpus with an empty or partial merge (#1773).

A stub stands in for libFuzzer: `-merge=1 <out> <in>` behaves as libFuzzer's merge was seen to,
including exit 0 after it skipped a crashing input."""
import os
import subprocess
import tempfile
import unittest

SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "fuzz", "minimize.sh")
STUB = """#!/usr/bin/env bash
out="${@: -2:1}"
case "$MODE" in
  clean) echo 1 >"$out/a"; echo "MERGE-OUTER: successful in 1 attempt(s)" ;;
  skipped-crash) echo 1 >"$out/a"; echo "MERGE-OUTER: successful in 2 attempt(s)" ;;
  killed) echo 1 >"$out/a"; exit 137 ;;
  unfinished) echo 1 >"$out/a" ;;
  nothing) echo "MERGE-OUTER: successful in 1 attempt(s)" ;;
esac
"""


class MinimizeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.work = os.path.join(self.temp.name, "work")
        os.mkdir(self.work)
        self.stub = os.path.join(self.temp.name, "stub")
        with open(self.stub, "w") as f:
            f.write(STUB)
        os.chmod(self.stub, 0o755)

    def fill(self):
        for name in ("x", "y", "z"):
            with open(os.path.join(self.work, name), "w") as f:
                f.write(name)

    def minimize(self, mode):
        return subprocess.run(
            ["bash", SCRIPT, self.work, os.path.join(self.temp.name, "merge.log"), self.stub],
            env=dict(os.environ, MODE=mode), capture_output=True, text=True)

    def test_clean_merge_replaces_the_corpus(self):
        self.fill()
        result = self.minimize("clean")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(["a"], os.listdir(self.work))
        self.assertIn("3 -> 1 inputs", result.stdout)

    def test_failed_or_partial_merge_keeps_the_corpus(self):
        self.fill()
        for mode in ("skipped-crash", "killed", "unfinished", "nothing"):
            with self.subTest(mode=mode):
                result = self.minimize(mode)
                self.assertEqual(1, result.returncode, result.stdout)
                self.assertEqual(["x", "y", "z"], sorted(os.listdir(self.work)))
                self.assertFalse(os.path.exists(self.work + ".min"))

    def test_empty_corpus_leaves_nothing_to_save(self):
        result = self.minimize("clean")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(os.path.exists(self.work))


if __name__ == "__main__":
    unittest.main()
