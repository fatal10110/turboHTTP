#!/usr/bin/env bash
# Unity-free NUnit harness (#879): every Tests/Runtime file that mentions none of UnityEngine, UnityEditor or
# UnityTest, compiled into a plain .NET 8 test assembly against the shadow-built DLLs and run with dotnet test.
#
#   Tools~/unit-tests/run.sh                         shadow build, harness build, every selected test
#   Tools~/unit-tests/run.sh --filter <expr>         only tests matching a dotnet test filter, e.g. 'FullyQualifiedName~CookieJar'
#   Tools~/unit-tests/run.sh --no-shadow-build       reuse the existing .build/shadow DLLs
#   Tools~/unit-tests/run.sh --shard http2|rest      one half of the run, as the CI jobs split it
#   Tools~/unit-tests/run.sh --mobile-cleartext      only the socket tests, with the mobile default of AllowCleartext
#
# Shards: http2 is the HTTP/2 transport namespace (about half of the test time); rest is its exact complement plus
# the shipped-build project, so a new test always runs in one of the two.
#
# --mobile-cleartext (#1917): iOS and Android players refuse http:// and ws:// unless the caller opts in. This run links
# the editor-mobile-cleartext shadow variant, which has that default, so a test that forgets the opt-in fails here
# instead of on a device. It compiles and runs the tests socket_tests.py selects, minus excluded-mobile-cleartext.txt.
#
# Two projects run. TurboHTTP.UnitTests.csproj: the selected tests, against the package as a test build compiles it
# (UNITY_INCLUDE_TESTS). Shipped/TurboHTTP.ShippedBuildTests.csproj: the few tests that hold only for the package as
# a release player compiles it (no test or harness define, #869, #924), against the android-release shadow variant.
#
# Selection: TurboHTTP.UnitTests.csproj (files: automatic, plus the commented UnitExclude/UnitHelper lists) and
# excluded-tests.txt (single tests, applied here as filter clauses). ExternalNetwork tests never run here. A green run proves logic on .NET 8 only;
# the Unity host-editor runs stay the authority (Development~/docs/agents/testing.md). Needs dotnet (SDK 8) and
# the Unity managed DLLs the shadow build uses (Tools~/ci/fetch-unity-dlls.sh, or UNITY_DLLS / UNITY_PATH).
# Results (TRX) land in .build/unit/results.
# Exit 0 = every selected test passed; 1 = a test or a build failed; 2 = usage; 3 = tool missing.
set -euo pipefail
cd "$(dirname "$0")/../.."

filter="TestCategory!=ExternalNetwork"
shadow=1
shard=""
mobile=0
while [ $# -gt 0 ]; do
  case "$1" in
    --filter) filter="($2)&$filter"; shift 2 || { echo "run.sh: --filter takes an expression" >&2; exit 2; } ;;
    --no-shadow-build) shadow=0; shift ;;
    --shard) shard="${2:-}"; shift 2 || { echo "run.sh: --shard takes http2 or rest" >&2; exit 2; } ;;
    --mobile-cleartext) mobile=1; shift ;;
    *) echo "usage: $0 [--filter <expr>] [--no-shadow-build] [--shard http2|rest | --mobile-cleartext]" >&2; exit 2 ;;
  esac
done
http2_tests="TurboHTTP.Tests.Transport.Http2."
projects=("Tools~/unit-tests/TurboHTTP.UnitTests.csproj")
shipped=1
case "$shard" in
  "") ;;
  http2) filter="$filter&FullyQualifiedName~$http2_tests"; shipped=0 ;;
  rest) filter="$filter&FullyQualifiedName!~$http2_tests" ;;
  *) echo "run.sh: --shard takes http2 or rest" >&2; exit 2 ;;
esac
variant=editor
flavor=()
if [ "$mobile" = 1 ]; then
  if [ -n "$shard" ]; then echo "run.sh: --mobile-cleartext and --shard exclude each other" >&2; exit 2; fi
  shipped=0
  variant=editor-mobile-cleartext
  flavor=(-p:MobileCleartext=true)
  # The selection is made by the build: it compiles the files listed here (the csproj reads this path). A filter with
  # a clause per socket fixture cost the adapter a minute before the first test (#1981). The names left out are the
  # test files compiled only for a helper type in them.
  mkdir -p .build/unit-mobile-cleartext
  skipped="$(python3 "Tools~/unit-tests/socket_tests.py" --build .build/unit-mobile-cleartext/socket-tests.txt)"
  while IFS= read -r line; do
    line="${line%$'\r'}"  # python prints CRLF on Windows
    if [ -n "$line" ]; then filter="$filter&FullyQualifiedName!~$line"; fi
  done <<< "$skipped"
  while IFS= read -r line; do
    case "$line" in ''|'#'*) continue ;; esac
    filter="$filter&FullyQualifiedName!~$line"
  done < "Tools~/unit-tests/excluded-mobile-cleartext.txt"
fi
if [ "$shipped" = 1 ]; then projects+=("Tools~/unit-tests/Shipped/TurboHTTP.ShippedBuildTests.csproj"); fi

while IFS= read -r line; do
  case "$line" in ''|'#'*) continue ;; esac
  filter="$filter&FullyQualifiedName!=$line"
done < "Tools~/unit-tests/excluded-tests.txt"

command -v dotnet >/dev/null || { echo "run.sh: dotnet not found" >&2; exit 3; }

if [ -z "${UNITY_DLLS:-}${UNITY_PATH:-}" ] && [ ! -f ".tools/unity-managed/$(cat Tools~/ci/unity-version)/UnityEngine.dll" ]; then
  "Tools~/ci/fetch-unity-dlls.sh" >/dev/null
fi
if [ "$shadow" = 1 ] || [ ! -f ".build/shadow/$variant/bin/Debug/netstandard2.1/TurboHTTP.Transport.dll" ]; then
  python3 "Tools~/ci/shadow_build.py" --variant "$variant" --no-tests --test-define
fi
if [ "$shipped" = 1 ] && { [ "$shadow" = 1 ] || [ ! -f .build/shadow/android-release/bin/Debug/netstandard2.1/TurboHTTP.Transport.dll ]; }; then
  python3 "Tools~/ci/shadow_build.py" --variant android-release --no-tests
fi

results="$PWD/.build/unit/results"
rm -rf "$results"
# The harness finds UnityEngine.dll where the shadow build does (#1425): UNITY_DLLS, else the Managed folder next to
# UNITY_PATH (shadow_build.unity_dlls). Without either, the csproj default (.tools/unity-managed/<version>/) applies.
unity_managed=()
if [ -n "${UNITY_DLLS:-}${UNITY_PATH:-}" ]; then
  dlls="$(python3 -c 'import sys; sys.path.insert(0, "Tools~/ci"); import shadow_build; print(shadow_build.unity_dlls())')"
  unity_managed=("-p:UnityManaged=${dlls%/}/")
fi
# ${a[@]+...}: an empty array under set -u is an error in bash 3.2 (macOS).
status=0
for csproj in "${projects[@]}"; do
  dotnet build "$csproj" -c Release -nologo -v m -clp:NoSummary ${flavor[@]+"${flavor[@]}"} ${unity_managed[@]+"${unity_managed[@]}"}
  trx=unit.trx
  if [ "$mobile" = 1 ]; then trx=unit-mobile-cleartext.trx; fi
  case "$csproj" in */Shipped/*) trx=unit-shipped.trx ;; esac
  # --blame-hang-timeout turns a hung test into a failure with a dump instead of a job timeout.
  dotnet test "$csproj" -c Release --no-build -nologo ${flavor[@]+"${flavor[@]}"} --filter "$filter" \
    --blame-hang-timeout 5m --logger "trx;LogFileName=$trx" --logger "console;verbosity=minimal" \
    --results-directory "$results" || status=1
done
exit "$status"
