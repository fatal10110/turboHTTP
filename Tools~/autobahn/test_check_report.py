#!/usr/bin/env python3
"""Tests for the Autobahn report gate (#900): check_report.py against synthetic reports and harness files.

No docker, no network. Run: python3 Tools~/autobahn/test_check_report.py
"""
import contextlib
import io
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check_report  # noqa: E402

OK = {"behavior": "OK", "behaviorClose": "OK"}


class CheckReportTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.expectations = {"6.4.1": {"behavior": "NON-STRICT", "behaviorClose": "OK", "reason": "late UTF-8"}}

    def write(self, name, data):
        path = os.path.join(self.tmp.name, name)
        with open(path, "w", encoding="utf-8") as fh:
            json.dump(data, fh)
        return path

    def gate(self, results, harness, partial=False):
        """Exit code and output of check_report for these report results and harness file."""
        args = [self.write("index.json", {"TurboHTTP": results}),
                "--harness", self.write("harness.json", harness),
                "--expectations", self.write("expectations.json", {"cases": self.expectations})]
        if partial:
            args.append("--partial")
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = check_report.main(args)
        return code, out.getvalue()

    @staticmethod
    def harness(*cases, count=None):
        rows = [{"case": n + 1, "id": case_id, "outcome": outcome, "detail": outcome}
                for n, (case_id, outcome) in enumerate(cases)]
        return {"agent": "TurboHTTP", "caseCount": len(rows) if count is None else count, "cases": rows}

    def full_report(self):
        return {"1.1.1": OK, "6.4.1": {"behavior": "NON-STRICT", "behaviorClose": "OK"}}

    def test_clean_run_passes(self):
        code, out = self.gate(self.full_report(), self.harness(("1.1.1", "completed"), ("6.4.1", "completed")))
        self.assertEqual(code, 0, out)
        self.assertIn("2 case(s) of 2 served", out)

    def test_case_missing_from_report_fails(self):
        # The server served 3 cases; the report holds 2. --partial must not hide it.
        harness = self.harness(("1.1.1", "completed"), ("1.1.2", "completed"), ("6.4.1", "completed"))
        for partial in (False, True):
            code, out = self.gate(self.full_report(), harness, partial)
            self.assertEqual(code, 1, out)
            self.assertIn("served 3 case(s) but the report holds 2", out)
            self.assertIn("1.1.2: completed in the harness but missing from the report", out)

    def test_harness_that_did_not_finish_fails(self):
        code, out = self.gate(self.full_report(), self.harness(("1.1.1", "completed"), count=2))
        self.assertEqual(code, 1, out)
        self.assertIn("1 of 2 case(s) recorded", out)
        code, out = self.gate(self.full_report(), {"agent": "TurboHTTP"})
        self.assertEqual(code, 1, out)
        self.assertIn("no caseCount", out)

    def test_timed_out_case_fails_even_when_the_report_says_ok(self):
        harness = self.harness(("1.1.1", "timeout"), ("6.4.1", "completed"))
        for partial in (False, True):
            code, out = self.gate(self.full_report(), harness, partial)
            self.assertEqual(code, 1, out)
            self.assertIn("1.1.1: harness outcome timeout", out)

    def test_failed_handshake_fails(self):
        code, out = self.gate(self.full_report(), self.harness(("1.1.1", "completed"), ("6.4.1", "handshake-failed")))
        self.assertEqual(code, 1, out)
        self.assertIn("6.4.1: harness outcome handshake-failed", out)

    def test_documented_harness_outcome_passes(self):
        self.expectations["1.1.1"] = {"behavior": "OK", "behaviorClose": "OK", "harness": ["completed", "timeout"],
                                      "reason": "documented"}
        code, out = self.gate(self.full_report(), self.harness(("1.1.1", "timeout"), ("6.4.1", "completed")))
        self.assertEqual(code, 0, out)

    def test_case_without_id_fails(self):
        code, out = self.gate(self.full_report(), self.harness((None, "completed"), ("6.4.1", "completed")))
        self.assertEqual(code, 1, out)
        self.assertIn("case 1: no case id", out)

    def test_report_results_still_checked(self):
        report = self.full_report()
        report["1.1.1"] = {"behavior": "FAILED", "behaviorClose": "OK"}
        code, out = self.gate(report, self.harness(("1.1.1", "completed"), ("6.4.1", "completed")))
        self.assertEqual(code, 1, out)
        self.assertIn("1.1.1: FAILED/OK (not documented", out)

    def test_partial_skips_only_documented_cases_that_did_not_run(self):
        report = {"1.1.1": OK}
        harness = self.harness(("1.1.1", "completed"))
        self.assertEqual(self.gate(report, harness)[0], 1)  # 6.4.1 is documented but did not run
        self.assertEqual(self.gate(report, harness, partial=True)[0], 0)

    def test_committed_expectations_harness_values_are_valid(self):
        with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "expectations.json"), encoding="utf-8") as fh:
            cases = json.load(fh)["cases"]
        for case_id, exp in cases.items():
            for outcome in check_report.allowed(exp.get("harness", "completed")):
                self.assertIn(outcome, ("completed", "timeout", "handshake-failed"), case_id)


if __name__ == "__main__":
    unittest.main()
