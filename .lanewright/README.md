# lanewright profile for TurboHTTP

Multi-PR runs use the [lanewright](https://github.com/fatal10110/lanewright) plugin (this
profile targets lanewright 0.6.10; it replaced the in-repo `turbohttp-waves` runner). The
profile is `profile.json`; its prompt texts are in `prompts/`. `plan.example.json` is a
waves-and-tracks plan in lanewright's format (its issue numbers are historical).

```text
/plugin marketplace add fatal10110/lanewright
/plugin install lanewright@lanewright
```

Needs Node.js 22.13+ (the `lw` CLI) and an authenticated `gh`. Ask Claude to "plan" an epic or
to "run the lanes"; the `lanewright:plan` and `lanewright:run` skills do the rest. Resolve the
profile with `node <plugin>/cli/lw.mjs profile --write --file .lanewright/profile.json`. Run
state is `<repo-parent>/turboHTTP-worktrees/.lanewright/<run>/`, lane worktrees are
`turboHTTP-worktrees/wf-<slug>` on `wf/<slug>`. Single issues still go through `turbohttp-issue`,
PR reviews through `turbohttp-pr-review`.

Before launching: `'./Tools~/ci/check.sh'` is green on a clean `origin/main` worktree (fetch the
Unity DLLs once with `'./Tools~/ci/fetch-unity-dlls.sh'`), main's CI is green (`gh run list -R
fatal10110/turboHTTP -b main -L 3`; the ruleset requires the `ci` check), and the project's
settings allow the merge call (committed in `.claude/settings.json`: `Bash(gh api -X PUT repos/fatal10110/turboHTTP/pulls/*/merge *)`).

## Planning rules

- **Lane** = one PR. Combine issues that touch the same function or file for the same reason
  (the HPACK encoder/decoder issues, the Http2Connection write-path issues). One reviewable
  change per lane.
- **hot** groups: lanes that share a hot file never run together. Use `http2-conn`
  (Runtime/Transport/Http2/Http2Connection*.cs), `raw-socket-transport`
  (Runtime/Transport/RawSocketTransport.cs), `http1-parser`, `tls`, `websocket`, `cache`,
  `uhttpclient` (Runtime/Core/UHttpClient*.cs), `asmdef` (any asmdef change) and `claude-md`
  (lanes whose note lets them edit CLAUDE.md or the guides in Development~/docs/agents/).
- Leave out (list under `exclusions`): issues that need an owner decision (license, package
  metadata, distribution format, roadmap re-baseline), need device validation the agents cannot
  do, belong to another session's uncommitted work, or are `[Tracking]` issues.
- An audit-only lane (close already-fixed issues, file follow-ups) says so in `note`; it ends
  `no_change`.
- Labels that `laneModels` reads: `docs`, `metadata`, `test-tagging` put a lane on the cheaper
  `sonnet` implementation model. Never label transport, TLS, HTTP/2, WebSocket or pooling lanes
  with them.
- `tests` (the lane changes only `Tests/` and `Runtime/Testing/`) and `tooling` (only `Tools~/`
  and `.github/`) also put a lane on `sonnet`, with `escalate`: a retried `failed` or `stalled`
  lane runs on the session model. Leave them off a lane whose tests exercise a protocol stack
  (an HTTP/2, WebSocket, TLS or transport harness), since such lanes find product defects
  (v11-p6 h2-test-harness found #1565). Compare these lanes' rounds per PR in `lw metrics`
  with the Opus lanes before widening the rule.
- Concurrency: the Workflow tool caps concurrent agents per workflow at `min(16, CPUs - 2)`; a
  lane needs two, and lanewright's `slots` run arg defaults to 2 (one lane per worker). On the
  8-CPU dev box pass `slots: 6` (three lanes per workflow); the local gate's shadow build is
  CPU-heavy, so with more than about 4 lanes building at once pass `slots: 4`. `slots` is a run
  arg of the `lanewright:run` launch, not a profile field.

## Options left at their defaults

- `updateBranch` stays `always`: the ruleset of `main` requires branches to be up to date, so
  `required` would change nothing.
- `earlyGates` and `localGateSlots` act on `local` gates only, and the profile has none
  (`ci` and `threads`): agents run `check.sh` themselves.

## Costs

`pricing` in `profile.json` holds the API list prices in USD per million tokens, so `lw metrics`
reports cost as well as tokens. They were read from the
[pricing page](https://platform.claude.com/docs/en/about-claude/pricing) on 2026-12-24. The Haiku
entry is the price for prompts up to 100,000 tokens; larger ones cost more, and one entry cannot
express that. Update the entries when a price changes or a run uses a new model: `lw metrics` lists
a model without an entry under `unpriced_models`.

`metricsCommands` makes `lw metrics` count the calls and minutes of `check.sh`, the unit-test harness
and direct shadow builds. A line that runs two of them counts for both. In a copy of a run's state,
keep the file times (`cp -p`): the end of a job is the time of its exit-code file.

## After a run

- Each "Closes" issue is closed, the milestone's `[Tracking]` issue checkboxes of merged lanes
  are ticked, and no `wf-<slug>` worktree remains for a merged lane.
- If phase status changed, update `Development~/docs/agents/project-status.md` in one follow-up
  PR (lanes never edit it).
- Run the full Unity suites in the host editor on the new `origin/main` (`testing.md`, "Periodic
  host-editor runs"): PR CI skips Unity tests, so this is the first time a run's Unity tests run.
  File or fix every failure before reporting the run done.
