#!/usr/bin/env bash
# Minimizes a libFuzzer work corpus in place (run.sh --minimize).
#
#   Tools~/fuzz/minimize.sh <work-dir> <log> <libFuzzer command and flags...>
#
# Replaces <work-dir> with the inputs `-merge=1` keeps. libFuzzer's merge skips an input that crashes,
# hangs or runs out of memory and still exits 0, so <work-dir> changes only when the merge exits 0, ran
# every input in its first attempt and kept at least one. Anything else exits 1 and leaves it as it was.
set -euo pipefail
[ $# -ge 3 ] || { echo "usage: $0 <work-dir> <log> <libFuzzer command...>" >&2; exit 2; }
work="$1"
log="$2"
shift 2
count() { find "$1" -type f | wc -l | tr -d ' '; }

before=$(count "$work")
if [ "$before" = 0 ]; then
  # Leave no directory behind: the workflow must not save an empty corpus.
  rm -rf "${work:?}"
  echo "work corpus $work is empty: nothing to minimize"
  exit 0
fi

min="$work.min"
rm -rf "${min:?}"
mkdir -p "$min"
rc=0
"$@" -merge=1 "$min" "$work" >"$log" 2>&1 || rc=$?
kept=$(count "$min")
grep '^MERGE-OUTER:' "$log" || true
if [ "$rc" != 0 ] || [ "$kept" = 0 ] || ! grep -q '^MERGE-OUTER: successful in 1 attempt' "$log"; then
  tail -n 40 "$log"
  rm -rf "${min:?}"
  echo "minimize.sh: merge failed (exit $rc, kept $kept of $before inputs); $work is unchanged" >&2
  exit 1
fi
rm -rf "${work:?}"
mv "$min" "$work"
echo "minimized work corpus $work: $before -> $kept inputs"
