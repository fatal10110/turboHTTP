# Issue seed schema

Each `issues/*.json` file is a JSON array of objects:

```json
{
  "key": "H2-01",                       // unique stable id, prefix per file
  "title": "[HTTP/2] Short imperative/defect title",
  "milestone": "<one of the milestone titles below, exact>",
  "labels": ["type:bug", "area:http2", "priority:P0", "source:review-2026-10"],
  "projects": []                        // optional; normally empty, script derives projects
}
```
plus `"body"`: GitHub markdown string.

## Milestones (exact titles)
- `v1.0-alpha: Release blockers`
- `v1.0-beta: Protocol & correctness hardening`
- `v1.0 GA: Docs, validation & release`
- `v1.1: Post-release hardening`
- `v1.2: Features & performance`
- `v2.0: Advanced protocols`

## Labels (use only these)
- type (exactly one): `type:bug` `type:security` `type:enhancement` `type:docs` `type:chore` `type:test` `type:plan` `type:architecture`
- phase marker: `type:phase` marks a roadmap phase or sub-phase issue. It is not a kind of work and counts
  separately from the one-type rule: a phase issue carries `type:phase` alone or beside exactly one of the
  types above (e.g. `type:phase, type:enhancement`). Every other issue carries exactly one type label.
  `create_issues.py` rejects any other combination (also with `--dry-run`).
- tracking: the milestone tracking issues that `create_issues.py` generates itself (`build_tracking`, not a seed
  file) carry `tracking` and `priority:P1` and no `type:*` label; the one-type rule applies to seed-file issues.
  Issues created by hand on GitHub are outside the script; their labels are normalised by hand.
- area: `area:tls` `area:http1` `area:http2` `area:transport` `area:proxy` `area:websocket` `area:core` `area:cache` `area:auth` `area:retry` `area:files` `area:middleware` `area:observability` `area:unity` `area:mobile` `area:json` `area:ratelimit` `area:testing` `area:editor` `area:packaging` `area:docs` `area:ci`
- priority: `priority:P0` (release blocker / critical) `priority:P1` (high) `priority:P2` (medium) `priority:P3` (low)
- source (at most one): `source:review-2026-10` (finding from the 2026-10 review) `source:review-2026-11` (finding from the 2026-11 review, `Development~/docs/review-2026-11/`) `source:roadmap` (existing plan phase).
  No other source label is allowed in a seed file. `source:strip-review` and `source:review` exist on GitHub
  only on issues created by hand (#140-#143 from the BouncyCastle strip review, and a few later ones); they are
  not seed labels and the script never creates them.
- optional: `platform:il2cpp` `needs-device-validation` `confidence:plausible`

## Body template (findings)
```
## Summary
One or two sentences.

## Location
- `path/File.cs:line` — what is there

## Problem
What goes wrong, concrete failure scenario.

## Spec reference
RFC section(s), if applicable.

## Suggested fix
Concrete steps.

## Acceptance criteria
- [ ] behavior change
- [ ] regression test that fails before the fix

## Context
Source: 2026-10 full review (`Development~/docs/review-2026-10-full-library-review.md`). Confidence: Confirmed | Plausible (needs device/runtime confirmation).
```

## Project derivation (done by script)
- milestone v1.0-* -> "TurboHTTP v1.0 Release"
- milestone v1.1/v1.2/v2.0 -> "TurboHTTP Post-1.0 Roadmap"
- `type:security`, or `type:bug` with area in {tls, http1, http2, transport, proxy, websocket} -> also "TurboHTTP Protocol & Security"

## Idempotency (done by script)
- Every created issue body starts with `<!-- seed-key: KEY -->`; a rerun skips every key it finds in any
  issue of the repository, open or closed (paginated REST, no issue-count limit).
- A key with no matching issue is not created when an open issue has the same title: the script prints
  the refusal and exits 1. Add the marker to that issue's body (or retitle one of them) and rerun.
- `create_issues.py --plan` is read-only: it prints how many seed issues it found and what a run would
  create or refuse. On a fully seeded repository it reports 0 to create.
