#!/usr/bin/env bash
# Parser fuzz harness (#112). Documented in README.md.
#
#   Tools~/fuzz/run.sh                                   replay the committed corpus for every target
#   Tools~/fuzz/run.sh --driver mutate --execs 1000000   seeded mutation loop (NOT coverage guided)
#   Tools~/fuzz/run.sh --driver libfuzzer --runs 1000000 coverage guided: SharpFuzz + libfuzzer-dotnet
#
# Options: --target <name> (repeatable, default: all), --runs N / --time S (libfuzzer budget per
# target), --execs N (mutate budget), --seed N, --max-len N, --no-shadow-build, --minimize (libfuzzer:
# after a target's run succeeds, shrink its work corpus with -merge=1, minimize.sh).
# The libfuzzer driver needs `sharpfuzz` (dotnet tool SharpFuzz.CommandLine) and `libfuzzer-dotnet`
# on PATH, or LIBFUZZER_DOTNET=<path>; .github/workflows/fuzz.yml installs both. Exit 3: a tool is
# missing. Exit 1: a finding (crash, hang or memory blow-up); inputs land in .build/fuzz/artifacts.
set -euo pipefail
cd "$(dirname "$0")/../.."

driver=replay
targets=()
runs=""
time_budget=""
execs=1000000
seed=1
max_len=4096
shadow=1
minimize=0
while [ $# -gt 0 ]; do
  case "$1" in
    --driver) driver="$2"; shift 2 ;;
    --target) targets+=("$2"); shift 2 ;;
    --runs) runs="$2"; shift 2 ;;
    --time) time_budget="$2"; shift 2 ;;
    --execs) execs="$2"; shift 2 ;;
    --seed) seed="$2"; shift 2 ;;
    --max-len) max_len="$2"; shift 2 ;;
    --no-shadow-build) shadow=0; shift ;;
    --minimize) minimize=1; shift ;;
    *) echo "usage: $0 [--driver replay|mutate|libfuzzer] [--target <name>]... [--runs N] [--time S] [--execs N] [--seed N] [--max-len N] [--no-shadow-build] [--minimize]" >&2; exit 2 ;;
  esac
done
case "$driver" in replay|mutate|libfuzzer) ;; *) echo "run.sh: unknown driver '$driver'" >&2; exit 2 ;; esac

command -v dotnet >/dev/null || { echo "run.sh: dotnet not found" >&2; exit 3; }
libfuzzer_dotnet=""
if [ "$driver" = libfuzzer ]; then
  command -v sharpfuzz >/dev/null || { echo "run.sh: sharpfuzz not found (dotnet tool install --global SharpFuzz.CommandLine)" >&2; exit 3; }
  libfuzzer_dotnet="${LIBFUZZER_DOTNET:-$(command -v libfuzzer-dotnet || true)}"
  [ -x "$libfuzzer_dotnet" ] || { echo "run.sh: libfuzzer-dotnet not found (set LIBFUZZER_DOTNET)" >&2; exit 3; }
fi

if [ -z "${UNITY_DLLS:-}${UNITY_PATH:-}" ] && [ ! -f ".tools/unity-managed/$(cat Tools~/ci/unity-version)/UnityEngine.dll" ]; then
  "Tools~/ci/fetch-unity-dlls.sh" >/dev/null
fi
if [ "$shadow" = 1 ] || [ ! -f .build/shadow/editor-harness/bin/Debug/netstandard2.1/TurboHTTP.Transport.dll ]; then
  python3 "Tools~/ci/shadow_build.py" --variant editor-harness --no-tests
fi

out=".build/fuzz"
bin="$out/bin/Release/net8.0"
build=(dotnet build "Tools~/fuzz/TurboHTTP.Fuzz.csproj" -c Release -nologo -v q)
[ "$driver" = libfuzzer ] && build+=(-p:FuzzDriver=libfuzzer)
# SharpFuzz instruments the DLL copies in the build output, so start from a clean output every time
# (an instrumented DLL cannot be instrumented again; .build/shadow is never touched).
rm -rf "${out:?}/bin" "${out:?}/obj"
"${build[@]}"
if [ "$driver" = libfuzzer ]; then
  for dll in TurboHTTP.Core TurboHTTP.Transport TurboHTTP.WebSocket TurboHTTP.JSON TurboHTTP.Middleware TurboHTTP.Cache TurboHTTP.Unity; do
    sharpfuzz "$bin/$dll.dll"
  done
fi

harness=(dotnet "$bin/TurboHTTP.Fuzz.dll")
if [ ${#targets[@]} -eq 0 ]; then
  # A read loop, not mapfile: macOS ships bash 3.2, which has no mapfile (#1278).
  while IFS= read -r t; do
    [ -z "$t" ] || targets+=("$t")
  done < <("${harness[@]}" list)
  # bash 3.2 under set -u also reads "${targets[@]}" of an empty array as unbound.
  [ ${#targets[@]} -gt 0 ] || { echo "run.sh: the harness listed no targets" >&2; exit 1; }
fi

status=0
for target in "${targets[@]}"; do
  corpus="Tools~/fuzz/corpus/$target"
  artifacts="$out/artifacts/$target"
  mkdir -p "$artifacts"
  case "$driver" in
    replay) echo "== $target (replay)" ;;
    *) echo "== $target ($driver, seed $seed)" ;;
  esac
  # Instrumented DLLs write coverage into the shared memory libfuzzer-dotnet maps; run outside it they
  # crash with AccessViolationException. libFuzzer executes every seed corpus file first anyway.
  if [ "$driver" != libfuzzer ]; then
    "${harness[@]}" replay "$target" "$corpus" || status=1
  fi

  case "$driver" in
    mutate)
      "${harness[@]}" mutate "$target" --corpus "$corpus" --execs "$execs" --seed "$seed" \
        --max-len "$max_len" --artifacts "$artifacts" || status=1
      ;;
    libfuzzer)
      # New inputs go to the work corpus (first directory); the committed corpus stays read-only. The
      # weekly workflow restores and saves the work corpus with actions/cache, so it carries across runs (#902).
      work="$out/work/$target"
      mkdir -p "$work"
      echo "work corpus $work: $(find "$work" -type f | wc -l | tr -d ' ') inputs"
      fuzzer=("$libfuzzer_dotnet" --target_path=dotnet --target_arg="$bin/TurboHTTP.Fuzz.dll"
        -timeout=30 -rss_limit_mb=2560 -max_len="$max_len" -artifact_prefix="$artifacts/")
      flags=(-seed="$seed" -print_final_stats=1)
      [ -n "$runs" ] && flags+=(-runs="$runs")
      [ -n "$time_budget" ] && flags+=(-max_total_time="$time_budget")
      if TURBOHTTP_FUZZ_TARGET="$target" "${fuzzer[@]}" "${flags[@]}" "$work" "$corpus" 2>&1 |
        tee "$out/$target.libfuzzer.log"; then
        if [ "$minimize" = 1 ]; then
          TURBOHTTP_FUZZ_TARGET="$target" "Tools~/fuzz/minimize.sh" "$work" "$out/$target.merge.libfuzzer.log" \
            "${fuzzer[@]}" || status=1
        fi
      else
        status=1
      fi
      ;;
  esac
done
exit "$status"
