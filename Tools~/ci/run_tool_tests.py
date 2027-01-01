#!/usr/bin/env python3
"""Runs the Python tests of the repo tooling, several files at a time (check.sh --full).

  Tools~/ci/run_tool_tests.py            every test_*.py under TEST_DIRS
  Tools~/ci/run_tool_tests.py --jobs 1   one file at a time

Each file runs in its own process and works in its own temporary or .build/ directory, so files do not
share state. A new test_*.py in one of TEST_DIRS is picked up without editing anything. The output of a
file is printed when it ends. Exit 1 when a file fails or a directory holds no test.
"""
import argparse
import concurrent.futures
import glob
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
TEST_DIRS = ("Tools~/agent-tools", "Tools~/ci", "Tools~/autobahn", "Tools~/release", "Tools~/unity",
             ".github/issue-seed")
# The longest files start first, so that none of them is left running alone at the end.
SLOW = ("test_shadow_build_tests.py", "test_android_suspend.py", "test_android_device.py", "test_android_bounds.py",
        "test_unitask_player.py")


def find_tests(root=ROOT, dirs=TEST_DIRS):
    tests = []
    for d in dirs:
        found = sorted(glob.glob(os.path.join(glob.escape(os.path.join(root, d)), "test_*.py")))
        if not found:
            sys.exit(f"run_tool_tests: no test_*.py in {d}")
        tests += found
    names = [os.path.basename(t) for t in tests]
    order = {name: i for i, name in enumerate(SLOW)}
    return [t for _, t in sorted(zip(names, tests), key=lambda p: order.get(p[0], len(SLOW)))]


def run(test):
    start = time.monotonic()
    proc = subprocess.run([sys.executable, "-m", "unittest", "discover", "-s", os.path.dirname(test),
                           "-p", os.path.basename(test), "-q"],
                          cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    return test, proc.returncode, proc.stdout, time.monotonic() - start


def run_all(tests, jobs):
    """Runs the files, prints each output, returns the names of the failed ones."""
    failed = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
        for done in concurrent.futures.as_completed([pool.submit(run, t) for t in tests]):
            test, code, output, seconds = done.result()
            name = os.path.relpath(test, ROOT)
            print(f"-- {name} ({seconds:.1f} s)\n{output.strip()}", flush=True)
            if code != 0 or "Ran 0 tests" in output:
                failed.append(name)
    return failed


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--jobs", type=int, default=os.cpu_count() or 1)
    args = ap.parse_args()
    tests = find_tests()
    failed = run_all(tests, args.jobs)
    for name in sorted(failed):
        print(f"run_tool_tests: FAILED {name}")
    print(f"run_tool_tests: {len(tests) - len(failed)} of {len(tests)} files passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
