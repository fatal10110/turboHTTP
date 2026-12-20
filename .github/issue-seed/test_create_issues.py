#!/usr/bin/env python3
"""Tests for the issue seed script (#191): the one-type label rule, seed-key matching, the open-title guard,
and a full (non-dry) run against a mocked gh that must create 0 issues when every key exists.

No network and no gh: `run` and `gh_json` are replaced. Run: python3 .github/issue-seed/test_create_issues.py
"""
import contextlib
import io
import json
import os
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import create_issues  # noqa: E402

MILESTONE = "v1.1: Post-release hardening"


def seed(key, labels, title=None):
    return {"key": key, "title": title or f"[Core] {key} title", "milestone": MILESTONE, "labels": labels,
            "body": "## Summary\nx\n"}


class TypeLabelRuleTest(unittest.TestCase):
    def test_rule(self):
        ok = [["type:bug"], ["type:phase"], ["type:phase", "type:enhancement"], ["type:test", "area:ci"]]
        bad = [[], ["area:ci"], ["type:test", "type:security"], ["type:phase", "type:test", "type:docs"]]
        for labels in ok:
            self.assertIsNone(create_issues.type_label_error(labels), labels)
        for labels in bad:
            self.assertIsNotNone(create_issues.type_label_error(labels), labels)

    def load(self, items):
        with tempfile.TemporaryDirectory() as tmp:
            with open(os.path.join(tmp, "x.json"), "w", encoding="utf-8") as fh:
                json.dump(items, fh)
            return create_issues.load_issues(tmp)

    def test_load_issues_rejects_two_types_and_two_sources(self):
        with self.assertRaises(SystemExit) as raised:
            self.load([seed("A-01", ["type:test", "type:security", "priority:P3"]),
                       seed("A-02", ["type:bug", "priority:P3", "source:roadmap", "source:review-2026-10"]),
                       seed("A-03", ["type:bug", "priority:P3", "source:strip-review"])])
        message = str(raised.exception)
        self.assertIn("A-01: needs exactly one type:* label", message)
        self.assertIn("A-02: more than one source:* label", message)
        self.assertIn("A-03: unknown label 'source:strip-review'", message)

    def test_load_issues_accepts_a_phase_beside_one_type(self):
        items = self.load([seed("A-01", ["type:phase", "type:enhancement", "priority:P3", "source:roadmap"])])
        self.assertEqual([i["key"] for i in items], ["A-01"])

    def test_committed_seed_files_pass(self):
        self.assertGreater(len(create_issues.load_issues()), 0)


def existing(number, key=None, title="t", state="open", body="body"):
    return {"number": number, "url": f"https://github.com/o/r/issues/{number}", "title": title, "state": state,
            "body": (create_issues.marker(key) + "\n" if key else "") + body}


class PlanTest(unittest.TestCase):
    def test_every_key_found_creates_nothing(self):
        issues = [seed("A-01", ["type:bug"]), seed("A-02", ["type:bug"])]
        found, create, refused = create_issues.plan(issues, [existing(1, "A-01", state="closed"), existing(2, "A-02")])
        self.assertEqual((sorted(found), create, refused), (["A-01", "A-02"], [], {}))

    def test_missing_key_is_created(self):
        issues = [seed("A-01", ["type:bug"])]
        _, create, refused = create_issues.plan(issues, [existing(1, "Z-99")])
        self.assertEqual(([i["key"] for i in create], refused), (["A-01"], {}))

    def test_open_issue_with_the_same_title_refuses(self):
        issues = [seed("A-01", ["type:bug"], title="[Core] Same title")]
        _, create, refused = create_issues.plan(issues, [existing(7, title="[Core] Same title ")])
        self.assertEqual((create, refused), ([], {"A-01": 7}))

    def test_closed_issue_with_the_same_title_does_not_refuse(self):
        issues = [seed("A-01", ["type:bug"], title="[Core] Same title")]
        _, create, refused = create_issues.plan(issues, [existing(7, title="[Core] Same title", state="closed")])
        self.assertEqual(([i["key"] for i in create], refused), (["A-01"], {}))


class RerunTest(unittest.TestCase):
    """main() without --dry-run against a mocked gh: a rerun on a fully seeded repository creates 0 issues."""

    def run_main(self, live):
        calls = []

        def fake_run(args, input_text=None, check=True):
            calls.append(args)
            if args[:3] == ["gh", "api", "--paginate"]:
                return "".join(json.dumps(e) + "\n" for e in live)
            return ""

        def fake_gh_json(args):
            calls.append(["gh"] + args)
            return [] if args[0] == "api" else None

        with tempfile.TemporaryDirectory() as tmp, \
                mock.patch.object(create_issues, "run", side_effect=fake_run), \
                mock.patch.object(create_issues, "gh_json", side_effect=fake_gh_json), \
                mock.patch.object(create_issues, "STATE_PATH", os.path.join(tmp, "created.json")), \
                mock.patch.object(create_issues.time, "sleep"), \
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            code = create_issues.main(["--repo", "o/r", "--skip-projects"])
        return code, calls

    def seeded(self):
        issues = create_issues.load_issues()
        issues += create_issues.build_tracking(issues)
        return issues

    def test_rerun_on_the_committed_seed_creates_zero_issues(self):
        issues = self.seeded()
        live = [existing(n + 1, it["key"], it["title"]) for n, it in enumerate(issues)]
        code, calls = self.run_main(live)
        self.assertEqual(code, 0)
        self.assertEqual([c for c in calls if c[:3] == ["gh", "issue", "create"]], [])
        self.assertEqual([c for c in calls if c[:3] == ["gh", "issue", "edit"]], [])

    def test_lost_marker_on_an_open_issue_refuses_instead_of_duplicating(self):
        issues = self.seeded()
        live = [existing(n + 1, it["key"], it["title"]) for n, it in enumerate(issues)]
        live[0] = existing(1, None, issues[0]["title"])  # the body lost its seed-key
        code, calls = self.run_main(live)
        self.assertEqual(code, 1)
        self.assertEqual([c for c in calls if c[:3] == ["gh", "issue", "create"]], [])


if __name__ == "__main__":
    unittest.main()
