#!/usr/bin/env bash
# HTTP/2 adversarial-server and interop job (#111).
#
#   Tools~/h2-interop/run.sh                        full job: shadow build, harness build, every row
#   Tools~/h2-interop/run.sh --only adversarial     only the scripted adversarial-server scenarios (no docker, no TLS)
#   Tools~/h2-interop/run.sh --only interop         only the interop rows (kestrel, nghttpd, nginx, h2o, go, envoy, nghttpx)
#   Tools~/h2-interop/run.sh --only soak [-- <soak options>]
#                                                   only the bidirectional soak (#1343): in-process Kestrel, small socket
#                                                   buffers, 5 minutes by default; no docker. Never part of the default
#                                                   job (CI runs run.sh without --only). Options: README, "Bidirectional soak"
#   Tools~/h2-interop/run.sh --row <filter>         only rows whose name contains <filter>
#   Tools~/h2-interop/run.sh --no-shadow-build      reuse the existing .build/shadow DLLs
#   Tools~/h2-interop/run.sh --serve <port>         no rows: Kestrel on 127.0.0.1:<port> (0 = ephemeral), h2 and HTTP/1.1
#                                                   over TLS with the per-run root, until Ctrl+C, for the Unity
#                                                   HTTP/2-over-TLS rows (#885); prints TURBOHTTP_H2_ROWS_URL/_ROOT
#
# Adversarial rows: Tests/Runtime/Transport/Http2/Adversarial (the NUnit suite runs the same scenarios in the
# host editor) drive a real Http2Connection in memory with hostile frame sequences. Interop rows: the
# production RawSocketTransport (SslStream, ALPN h2) against Kestrel (in-process), nghttpd, nginx, h2o, Go net/http,
# Envoy and nghttpx (docker, pinned images, Tools~/h2-interop/docker) over TLS on loopback; the per-run root
# (Tools~/tls-interop/TestPki.cs) is trusted only through SSL_CERT_FILE/SSL_CERT_DIR. The bc-* rows repeat this with
# BouncyCastle, directly and through an in-harness CONNECT proxy (#255); BouncyCastle trusts the root through the
# test-anchor hook. Needs dotnet (SDK 8 with the ASP.NET Core runtime), docker for the containerized rows and the
# Unity managed DLLs the shadow build uses (Tools~/ci/fetch-unity-dlls.sh, or UNITY_DLLS / UNITY_PATH). Output lands
# in .build/h2-interop/run (interop.log, docker-<server>.log).
# Exit 0 = every row passed (KNOWN-FAIL rows name a filed defect, N/A rows a server that cannot serve them);
# 1 = a row or a precondition failed (never a skip); 2 = usage; 3 = tool missing; 4 = a container image could not
# be pulled or built from its registry after retries (infrastructure, no interop row ran).
set -euo pipefail
cd "$(dirname "$0")/../.."

row=()
only=all
shadow=1
serve=""
soak_args=()
while [ $# -gt 0 ]; do
  case "$1" in
    --row) row=(--row "$2"); shift 2 ;;
    --only) only="$2"; shift 2 ;;
    --no-shadow-build) shadow=0; shift ;;
    --serve) serve="${2:-}"; shift 2 || { echo "run.sh: --serve takes a port" >&2; exit 2; } ;;
    --) shift; soak_args=("$@"); break ;;
    *) echo "usage: $0 [--only adversarial|interop|soak] [--row <filter>] [--no-shadow-build] [-- <soak options>] | --serve <port>" >&2; exit 2 ;;
  esac
done
case "$only" in all|adversarial|interop|soak) ;; *) echo "run.sh: --only takes adversarial, interop or soak" >&2; exit 2 ;; esac
if [ ${#soak_args[@]} -gt 0 ] && [ "$only" != soak ]; then echo "run.sh: options after -- are for --only soak" >&2; exit 2; fi
if [ -n "$serve" ]; then
  case "$serve" in *[!0-9]*) echo "run.sh: --serve takes a port" >&2; exit 2 ;; esac
  only=serve
fi

command -v dotnet >/dev/null || { echo "run.sh: dotnet not found" >&2; exit 3; }
if [ "$only" = all ] || [ "$only" = interop ]; then
  command -v docker >/dev/null || { echo "run.sh: docker not found" >&2; exit 3; }
fi

if [ -z "${UNITY_DLLS:-}${UNITY_PATH:-}" ] && [ ! -f ".tools/unity-managed/$(cat Tools~/ci/unity-version)/UnityEngine.dll" ]; then
  "Tools~/ci/fetch-unity-dlls.sh" >/dev/null
fi
if [ "$shadow" = 1 ] || [ ! -f .build/shadow/editor/bin/Debug/netstandard2.1/TurboHTTP.Transport.dll ]; then
  python3 "Tools~/ci/shadow_build.py" --variant editor --no-tests
fi
dotnet build "Tools~/h2-interop/TurboHTTP.H2Interop.csproj" -c Release -nologo -v q

dll="$PWD/.build/h2-interop/bin/Release/net8.0/TurboHTTP.H2Interop.dll"
if [ "$only" = serve ]; then
  # The Unity rows (Tests/Runtime/Integration/Http2TlsBackendRowTests.cs) read both printed variables. A Windows
  # editor driven from WSL needs them in WSLENV, the root path translated: WSLENV=TURBOHTTP_H2_ROWS_URL:TURBOHTTP_H2_ROWS_ROOT/p
  serve_dir="$PWD/.build/h2-interop/serve"
  rm -rf "$serve_dir"
  mkdir -p "$serve_dir"
  dotnet "$dll" generate "$serve_dir"
  exec dotnet "$dll" serve "$serve_dir" "$serve"
fi
out="$PWD/.build/h2-interop/run"
rm -rf "$out"
mkdir -p "$out/empty-cert-dir"
if [ "$only" = soak ]; then
  dotnet "$dll" generate "$out"
  SSL_CERT_FILE="$out/root.pem" SSL_CERT_DIR="$out/empty-cert-dir" \
    dotnet "$dll" soak "$out" "${soak_args[@]}" | tee "$out/soak.log"
  exit "${PIPESTATUS[0]}"
fi
status=0
containers=()
# shellcheck disable=SC2317,SC2329  # invoked by the EXIT trap
cleanup() {
  if [ ${#containers[@]} -gt 0 ]; then docker rm -f "${containers[@]}" >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT

if [ "$only" != interop ]; then
  dotnet "$dll" adversarial "${row[@]}" | tee "$out/adversarial.log" || status=1
fi

if [ "$only" != adversarial ]; then
  dotnet "$dll" generate "$out"
  # Every server listens on 8443 inside its container with the per-run dir mounted read-only on /pki
  # (leaf-valid.pem, leaf.key, www/). Images are pinned by digest, directly or through their Dockerfile's FROM,
  # and pulled through mirror.gcr.io (Google's Docker Hub mirror, same digests), not anonymously from Docker Hub,
  # whose pull rate limit failed CI runs (#1449).
  docker_dir="$PWD/Tools~/h2-interop/docker"
  nginx_image=mirror.gcr.io/library/nginx:1.27.3-alpine@sha256:814a8e88df978ade80e584cc5b333144b9372a8e3c98872d07137dbf3b44d0e4
  envoy_image=mirror.gcr.io/envoyproxy/envoy:v1.32.1@sha256:11c73026f1ba7f92e8a6a093e9902465ad10f6ae7d17dd63a5c075bc09f1c93d
  # A registry failure is infrastructure, not a test result: retry with backoff, then stop with exit 4 and a
  # message that says so (rows report test failures with exit 1).
  with_registry_retry() {
    local what="$1" attempt
    shift
    for attempt in 1 2 3 4; do
      "$@" >/dev/null && return 0
      [ "$attempt" -lt 4 ] && sleep $((attempt * 15))
    done
    local msg="h2-interop infrastructure failure: $what failed 4 times (container registry); the interop rows did not run, this is not a test failure"
    echo "run.sh: $msg" >&2
    if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::error title=h2-interop registry::$msg"; fi
    exit 4
  }
  with_registry_retry "pull $nginx_image" docker pull -q "$nginx_image"
  with_registry_retry "pull $envoy_image" docker pull -q "$envoy_image"
  for image in nghttpd nghttpx h2o go; do
    with_registry_retry "build of $image" docker build -q -t "turbohttp-h2-interop-$image" "$docker_dir/$image"
  done
  servers=()
  start() {
    local name="$1" id
    shift
    id=$(docker run -d -p 127.0.0.1::8443 -v "$out:/pki:ro" "$@")
    containers+=("$id")
    servers+=("$name")
  }
  start nghttpd turbohttp-h2-interop-nghttpd --echo-upload --htdocs=/pki/www 8443 /pki/leaf.key /pki/leaf-valid.pem
  start nginx -v "$docker_dir/nginx/nginx.conf:/etc/nginx/nginx.conf:ro" \
    -v "$docker_dir/nginx/h2-headers.conf:/etc/nginx/h2-headers.conf:ro" "$nginx_image"
  start h2o turbohttp-h2-interop-h2o
  start go turbohttp-h2-interop-go
  start envoy -e ENVOY_UID=0 -v "$docker_dir/envoy/envoy.yaml:/etc/envoy/envoy.yaml:ro" "$envoy_image"
  start nghttpx turbohttp-h2-interop-nghttpx
  port() { docker port "$1" 8443/tcp | head -n1 | sed 's/.*://'; }

  # The run phase trusts only the per-run root: SSL_CERT_FILE replaces the system bundle and
  # SSL_CERT_DIR points at an empty directory (.NET reads both when it loads the root store).
  interop() {
    SSL_CERT_FILE="$out/root.pem" SSL_CERT_DIR="$out/empty-cert-dir" \
      dotnet "$dll" interop "$out" "$1" "$2" "${row[@]}" | tee -a "$out/interop.log" || status=1
  }
  interop kestrel 0
  for i in "${!servers[@]}"; do
    interop "${servers[$i]}" "$(port "${containers[$i]}")"
  done
  for i in "${!servers[@]}"; do docker logs "${containers[$i]}" >"$out/docker-${servers[$i]}.log" 2>&1 || true; done
fi

exit "$status"
