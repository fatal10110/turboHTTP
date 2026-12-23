#!/usr/bin/env bash
# Local quality gate. CI runs the same steps (.github/workflows/ci.yml).
#
#   Tools~/ci/check.sh            fast: repo invariants, format, shadow build incl. Tests/ (editor variant),
#                                 the member-level public API baseline of every shipping assembly (#620)
#   Tools~/ci/check.sh --full     also iOS/Android shadow builds, the compile-only define variants (with the
#                                 opt-in test defines, #898; without the package's opt-in defines, #870),
#                                 the fuzz corpus replay (#880), workflow/shell/python linters
#   Tools~/ci/check.sh --fix      apply whitespace formatting instead of verifying it
#   Tools~/ci/check.sh --no-unitask  offline: skip the pinned UniTask fetch (the UniTask adapters are not built)
#
# Needs: python3, dotnet 8 SDK, and Unity managed DLLs (Tools~/ci/fetch-unity-dlls.sh, once).
# Optional (--full): actionlint, shellcheck. See Development~/docs/agents/tooling.md.
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 2

full=0; fix=0; shadow_args=(); api_args=()
for a in "$@"; do
  case "$a" in
    --full) full=1 ;;
    --fix) fix=1 ;;
    --no-unitask) shadow_args+=(--no-unitask); api_args+=(--no-unitask) ;;
    *) echo "usage: $0 [--full] [--fix] [--no-unitask]" >&2; exit 2 ;;
  esac
done

status=0
step() { echo "== $*"; }
fail() { echo "FAIL: $*"; status=1; }

step "repo invariants"
python3 "Tools~/ci/check_repo.py" || fail "repo invariants"
python3 "Tools~/ci/check_unity_modules.py" || fail "package.json built-in module dependencies (#878)"

step "format (dotnet format whitespace)"
fmt=(dotnet format whitespace --folder --exclude Runtime/Transport/BouncyCastle/Lib --exclude .build --exclude .tools -v q)
if [ "$fix" = 1 ]; then "${fmt[@]}" || fail "format"
else "${fmt[@]}" --verify-no-changes || fail "format (run: Tools~/ci/check.sh --fix)"; fi

step "shadow build + analyzers"
if [ "$full" = 1 ]; then variant=all; else variant=editor; fi
# The fetch script returns at once when the DLLs and the test packages (#297) are already there.
if [ -z "${UNITY_DLLS:-}${UNITY_PATH:-}" ]; then
  "Tools~/ci/fetch-unity-dlls.sh" >/dev/null || fail "fetch Unity DLLs"
fi
shadow_ok=1
python3 "Tools~/ci/shadow_build.py" --variant "$variant" ${shadow_args[@]+"${shadow_args[@]}"} || { shadow_ok=0; fail "shadow build"; }

step "public API baseline (#620)"
# --full built the compile-only variants: also check the assemblies only they compile (#1036).
if [ "$full" = 1 ]; then api_args+=(--opt-in); fi
if [ "$shadow_ok" = 1 ]; then
  python3 "Tools~/ci/api_baseline.py" ${api_args[@]+"${api_args[@]}"} \
    || fail "public API baseline (intended change: python3 Tools~/ci/api_baseline.py --update, commit, name it in the PR)"
else echo "skip: the shadow build failed"; fi

if [ "$full" = 1 ]; then
  # The required parser gate (#880): every committed seed of every target replays against the editor DLLs
  # just built. fuzz.yml's coverage-guided run is path-filtered, so it cannot be a required check; it stays advisory.
  step "fuzz corpus replay (all targets)"
  if [ "$shadow_ok" = 1 ]; then
    "Tools~/fuzz/run.sh" --no-shadow-build || fail "fuzz corpus replay (a seed crashes or hangs a target; Tools~/fuzz/README.md)"
  else echo "skip: the shadow build failed"; fi
  step "workflow lint (actionlint)"
  if command -v actionlint >/dev/null; then actionlint || fail "actionlint"; else echo "skip: actionlint not installed"; fi
  step "shell lint (shellcheck)"
  if command -v shellcheck >/dev/null; then
    git ls-files -z '*.sh' '.githooks/*' | xargs -0 shellcheck || fail "shellcheck"
  else echo "skip: shellcheck not installed"; fi
  step "python tool tests"
  if [ -d "Tools~/agent-tools" ]; then
    python3 -m unittest discover -s "Tools~/agent-tools" -p 'test_*.py' -q || fail "agent-tools tests"
  fi
  python3 "Tools~/ci/test_doc_snippets.py" -q || fail "doc snippet harness tests"
  python3 "Tools~/ci/test_banned_symbols.py" -q || fail "banned-symbol (sync-over-async) gate test"
  python3 "Tools~/ci/test_fuzz_minimize.py" -q || fail "fuzz corpus minimization test"
  python3 "Tools~/ci/test_shadow_build_tests.py" -q || fail "shadow build of Tests/ (Unity NUnit) and define variant gate test"
  python3 "Tools~/ci/test_no_bootstrap.py" -q || fail "TURBOHTTP_NO_BOOTSTRAP opt-out test"
  python3 "Tools~/ci/test_check_repo_asmdef.py" -q || fail "asmdef and native plugin invariant test"
  python3 "Tools~/ci/test_il2cpp_filter_check.py" -q || fail "il2cppfilter invariant test"
  python3 "Tools~/ci/test_test_determinism_checks.py" -q || fail "swallowedassert and delayassert invariant test"
  python3 "Tools~/ci/test_unity_modules.py" -q || fail "package.json built-in module check test"
  python3 "Tools~/ci/test_unitask_pin.py" -q || fail "UniTask pin gate test"
  python3 "Tools~/ci/test_api_baseline.py" -q || fail "public API baseline gate test"
  python3 "Tools~/autobahn/test_check_report.py" -q || fail "Autobahn report gate test"
  python3 "Tools~/unity/test_platform_matrix.py" -q || fail "Unity platform matrix tool test"
  python3 "Tools~/unity/test_summarize_heartbeats.py" -q || fail "device heartbeat stall summarizer test"
  python3 .github/issue-seed/test_create_issues.py -q || fail "issue seed script test"
  python3 .github/issue-seed/create_issues.py --dry-run >/dev/null || fail "issue seed validation"
fi

if [ "$status" = 0 ]; then echo "check.sh: OK"; else echo "check.sh: FAILED"; fi
exit "$status"
