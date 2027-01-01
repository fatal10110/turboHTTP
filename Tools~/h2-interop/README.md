# h2-interop: HTTP/2 adversarial server and interop job (#111)

`run.sh` builds a plain .NET 8 harness against the shadow-built TurboHTTP DLLs and runs two kinds of rows.
The `h2-interop` job in `.github/workflows/ci.yml` runs it on every PR; Unity is not needed.

## Adversarial rows (`--only adversarial`)

Scripted, frame-level HTTP/2 server scenarios from `Tests/Runtime/Transport/Http2/Adversarial/`.
`ScriptedHttp2Server` drives a real `Http2Connection` over an in-memory duplex stream. It decodes
every client header block in order and checks client DATA against the windows it advertised. The
NUnit fixture `Http2AdversarialServerTests` runs the same scenarios in the host-editor Unity run.
The scenarios are deterministic: they use no wall clock and fixed seeds, and the token is only a
watchdog.

| Row | What the client must do |
| --- | --- |
| `hpack-sync/cancelled-stream-header-block` | Decode a split header block on a stream it reset, so the next response resolves the inserted entry (RFC 9113 4.3) |
| `continuation/flood`, `continuation/huge-header-block` | Send GOAWAY(ENHANCE_YOUR_CALM) for more than 128 CONTINUATION frames or a header block over 64 KB |
| `hpack/bomb-indexed-references` | Send GOAWAY(COMPRESSION_ERROR) when 101 bytes reference a 4 KB entry 100 times (RFC 7541 7.3) |
| `hpack/table-size-churn` | Resolve every reference through size updates, eviction, clearing and regrowth |
| `hpack/size-update-after-field`, `hpack/size-update-above-settings` | Send COMPRESSION_ERROR (RFC 7541 4.2, 6.3) |
| `goaway/in-flight-posts-drain` | Under GOAWAY(2^31-1), then the last id, then a raised id: drain streams at or below the last id; fail the others, and new requests, as not processed |
| `goaway/refused-stream-burst` | Fail only the REFUSED_STREAM streams, as not processed (RFC 9113 8.7) |
| `flow/initial-window-decrease-mid-upload` | Send nothing while a lowered INITIAL_WINDOW_SIZE keeps the stream window negative, then exactly the credit (RFC 9113 6.9.2) |
| `flow/reset-stream-data-returns-connection-credit` | Return connection credit for DATA on reset streams |
| `streams/max-concurrent-lowered-random-cancel` | Keep 120 requests within MAX_CONCURRENT_STREAMS 100, then 10, under seeded random cancellation. HPACK stays in sync and stream ids increase |
| `body/content-length-short`, `body/content-length-long` | Fail the request and send RST_STREAM(PROTOCOL_ERROR); the connection stays usable (RFC 9113 8.1.1) |
| `control/ping-and-settings-flood` | Acknowledge 500 PINGs and 500 SETTINGS; the connection stays usable |

## Interop rows (`--only interop`)

The production `RawSocketTransport` (SslStream, ALPN h2) talks to eight servers over TLS on loopback.
Every container listens on 8443 with the per-run directory mounted read-only on `/pki`
(`leaf-valid.pem`, `leaf.key`, `www/`), and every image is pinned by digest, directly in `run.sh` or
through the `FROM` lines of its Dockerfile under `docker/`:

| Server | Image | `/upload` | `/headers` |
| --- | --- | --- | --- |
| Kestrel (ASP.NET Core 8) | in-process, no image | echoes | served |
| nghttpd | Debian bookworm `nghttp2-server` (`docker/nghttpd`) | echoes (`--echo-upload`) | N/A: nghttpd cannot add response fields |
| nginx 1.27.3 | `nginx:1.27.3-alpine` | `uploaded\n` | served (`h2-headers.conf`) |
| h2o 2.2.5 | Debian bookworm `h2o`, built with mruby (`docker/h2o`) | echoes (mruby) | served (mruby) |
| Go net/http | Go 1.23 build, multi-stage onto `alpine:3.20` (`docker/go/main.go`) | echoes | served |
| Envoy 1.32.1 | `envoyproxy/envoy:v1.32.1` | `uploaded\n` (`direct_response`, sent before the body is read) | served (Lua filter) |
| nghttpx | Debian bookworm `nghttp2-proxy` in front of `nghttp2-server` over h2c (`docker/nghttpx`) | echoes (nghttpd behind it) | served (`--add-response-header` on every response) |
| nghttp2-settings | own server on Debian bookworm's libnghttp2 1.52.0 (`docker/nghttp2-settings/main.c`) | not served | not served: it runs only the `settings-raise-*` rows below |

No official h2o image is pullable anonymously, so h2o comes from Debian's package on the same pinned
base as nghttpd. Envoy has no static-file serving: each path is a `direct_response` read from `/pki/www`
at startup.

The rows are `get-small`, `get-large` (2 MiB), `concurrent-100`, `post-upload` (1 MiB; echoed, or
exactly `uploaded\n`, per the table), `request-headers-large` and `response-headers-many`. Every row
checks that the request ran on an HTTP/2 connection. The per-run root
(`Tools~/tls-interop/TestPki.cs`) is trusted only through `SSL_CERT_FILE`/`SSL_CERT_DIR`. The
capabilities live in `InteropRows.Servers`.

Every row prints one visible result line:

- `PASS`: the row passed.
- `FAIL`: the row failed and the run exits 1.
- `N/A`: the server cannot serve the row (the table above); printed, never silently dropped.
- `KNOWN-FAIL <row> (#N)`: the row fails on the filed client defect #N, listed in
  `InteropRows.KnownFailures`. It does not fail the run, but a listed row that passes does, so the entry
  is removed once the defect is fixed. The list is empty today.

The `bc-*` rows (#255) run the same client with `TlsBackend.BouncyCastle` against each server:

| Row | What it proves |
| --- | --- |
| `bc-get-small` | BouncyCastle offers ALPN h2 and serves one HTTP/2 request directly (no proxy). |
| `bc-connect-get-small` | Through a real CONNECT tunnel (`ConnectProxy.cs`, RFC 9110 9.3.6), with `Http2Options.EnableHttp2ThroughConnectTunnels` on (default off, #103), BouncyCastle negotiates h2 inside the tunnel. One GET runs, then 20 concurrent GETs multiplex on that connection. The HTTP/2 connection is keyed by origin and proxy, no direct connection exists, and the proxy sees exactly one `CONNECT 127.0.0.1:<port>`. |
| `bc-connect-get-large` | 2 MiB through the tunnel: HTTP/2 flow control over BouncyCastle records over the relayed stream. |

A missing BouncyCastle provider fails the whole interop run as a precondition and never skips it (#140).
BouncyCastle has no platform verifier on Linux (#248), so the harness trusts the per-run root through
`ServerCertificateVerifier.AddTestTrustAnchor`, as `Tools~/tls-interop` does. SslStream ignores that
hook. These rows are the Editor-independent proof for #255: the Unity Editor's Mono `SslStream` has no
ALPN, and the vendored BouncyCastle strip has no TLS server, so no loopback origin inside the Editor can
select h2. Device validation of h2 through CONNECT stays with #103.

The `settings-raise-*` rows (#704) run only against `nghttp2-settings`. nghttpd cannot change its SETTINGS while a
connection is open, so this server is a small program on libnghttp2:

| Row | What the server raises and lowers during the upload | libnghttp2's answer to a raised value used before the ACK |
| --- | --- | --- |
| `settings-raise-max-frame-size` | MAX_FRAME_SIZE 16384 / 32768 | GOAWAY(FRAME_SIZE_ERROR) |
| `settings-raise-initial-window-size` | INITIAL_WINDOW_SIZE 20000 / 262144 | RST_STREAM(FLOW_CONTROL_ERROR) |
| `settings-raise-header-table-size` | HEADER_TABLE_SIZE 0 / 4096 | GOAWAY(COMPRESSION_ERROR) |
| `settings-raise-all` | all three in one SETTINGS frame | any of these |

libnghttp2 applies its own SETTINGS when the client's ACK arrives and enforces the old values until then (RFC 9113
6.5.3). The client runs four 8 MiB uploads and four loops of small requests on one connection, so DATA and HEADERS wait
for the write lock when a raise arrives. A row passes when every request succeeded and the server counted at least 300
raises whose value the client used after the ACK, and as many DATA frames (for the table size also HEADERS frames)
between a raise and its ACK. The row prints the counters. A client that uses a raised value too early hits a race, so
one raise does not prove much: hundreds do. When a row fails, `docker-nghttp2-settings.log` names the error the server
sent.

h2spec tests servers, not clients, so it is not used. The adversarial rows are the client-side
counterpart: they check how the client reacts to hostile server frames.

## Serve mode: the Unity HTTP/2-over-TLS rows (#885)

`run.sh --serve <port>` runs no rows. It generates the per-run PKI and files into `.build/h2-interop/serve`, starts
Kestrel on `127.0.0.1:<port>` (0 picks a free port) with h2 and HTTP/1.1 over TLS, prints two variables and serves
until Ctrl+C:

```text
TURBOHTTP_H2_ROWS_URL=https://127.0.0.1:<port>
TURBOHTTP_H2_ROWS_ROOT=<repo>/.build/h2-interop/serve/root.pem
```

It also logs every connection, so a client whose TLS handshake timed out shows how far it got here (#1914):

```text
h2-server: <UTC time> connection <n> accepted from <address>
h2-server: <UTC time> connection <n> ClientHello received
h2-server: <UTC time> connection <n> TLS handshake completed
h2-server: <UTC time> connection <n> closed [before the TLS handshake completed]
h2-server: <UTC time> connection <n> closed before a ClientHello arrived (<bytes> bytes received)
```

No `accepted` line means the connection never reached the server (a port forwarder took it). `build-player.sh` prints
these lines when an HTTP/2 row of the player smoke fails; the kestrel interop row `serve-connection-log` covers them.

`Tests/Runtime/Integration/Http2TlsBackendRowTests.cs` (`[Category("ExternalNetwork")]`, compiled with
`TURBOHTTP_INTEGRATION_TESTS`) reads them and runs the interop cases on a Unity runtime per TLS backend: 2 MiB
download, 1 MiB echoed upload, 100 concurrent streams and a streaming read cancelled mid-body followed by a second
2 MiB download. BouncyCastle trusts the root through the test-anchor hook and must run on HTTP/2. The server also
serves HTTP/1.1, so a fallback is answered and only the row's assertion (`AlpnAssert.RequireHttp2`) fails it.
SslStream ignores the hook, so its rows are skipped while `TURBOHTTP_H2_ROWS_ROOT` is set; with only the URL set,
pointing at a publicly trusted server that serves the same files, they assert h2 where the runtime has ALPN and the
HTTP/1.1 fallback on Unity's Mono. Without the URL every row is skipped. A Windows editor driven from WSL needs the
variables in `WSLENV`, with the root path translated:

```bash
'Tools~/h2-interop/run.sh' --serve 0                      # terminal 1
export TURBOHTTP_H2_ROWS_URL=... TURBOHTTP_H2_ROWS_ROOT=...  # terminal 2, the printed values
export WSLENV="TURBOHTTP_H2_ROWS_URL:TURBOHTTP_H2_ROWS_ROOT/p"
'Tools~/unity/run-tests.sh' --platform PlayMode --integration --filter 'Http2TlsBackendRow'
```

An in-process server that needs no extra process is #1209; the player-smoke rows are #1210.

## Renegotiation row: a TLS 1.2 server that renegotiates (#1474)

RFC 9113 section 9.2.1: an HTTP/2 client treats a TLS renegotiation as a connection error.
`run.sh --serve-renegotiation <port>` starts `RenegotiationServer.cs`, a TLS 1.2, ALPN h2 server on `SslStream` that
answers the first request of a connection and asks for a renegotiation on the second (Kestrel refuses to do that under
HTTP/2). `--bind <address>` listens on an address a device can reach. It needs Linux or Windows: .NET cannot ask for a
renegotiation on macOS. It prints the variable the Unity test reads and one line per connection step:

```text
TURBOHTTP_H2_RENEGOTIATION_URL=https://127.0.0.1:<port>
renegotiation-server: <UTC time> connection <n> handshake completed: Tls12, ALPN h2 | none (the client offered no ALPN)
renegotiation-server: <UTC time> connection <n> asks for a renegotiation (HelloRequest)
renegotiation-server: <UTC time> connection <n> the client did NOT renegotiate: <reason> | the client RENEGOTIATED
```

`Tests/Runtime/Integration/SslStreamRenegotiationTests.cs` (compiled with `TURBOHTTP_INTEGRATION_TESTS`) connects with
the options `SslStreamTlsProvider` builds and prints one `renegotiation-row: outcome=...` line. It reads the TLS record
types on the socket, so the outcome does not depend on a runtime's exception text. Only `Refused` passes: the server
asked, the client sent no handshake record and failed the connection before the server ended it. `Http2NotNegotiated`
skips the test with `[env] h2 not negotiated` where the runtime has no ALPN (Unity's Mono, mono#12880) and fails it
elsewhere. Every other outcome fails. When the TLS handshake, the TLS version or the first request fails, there is no
such line: the test fails with that exception. Without the variable the test is skipped.

```bash
'Tools~/h2-interop/run.sh' --serve-renegotiation 18474           # terminal 1
export TURBOHTTP_H2_RENEGOTIATION_URL=https://127.0.0.1:18474    # terminal 2
export WSLENV="${WSLENV:+$WSLENV:}TURBOHTTP_H2_RENEGOTIATION_URL"  # a Windows editor driven from WSL
'Tools~/unity/run-tests.sh' --platform PlayMode --integration --filter 'SslStreamRenegotiation'
```

The interop row `interop/kestrel/tls12-renegotiation` runs the same client on .NET 8 in every job, and once more with
`AllowRenegotiation` on as the control: there the server must complete the renegotiation.

## Bidirectional soak (`--only soak`, #1343)

A host-side soak, minutes long, run by hand: CI runs `run.sh` without `--only`, so it never runs there. No docker.
It checks that a client sending DATA on a socket TCP has blocked still answers the server with WINDOW_UPDATE (the
HTTP/2 control-frame queue, #686 / #1344).

- **Server**: in-process Kestrel, HTTP/2 over TLS. `SO_SNDBUF` and `SO_RCVBUF` are set on the listening socket
  before listen (so the SYN-ACK window fits the small buffer) and again on every accepted socket. The values the
  kernel kept are read back and printed (Linux doubles the request: 4096 becomes 8192). Kestrel's minimum
  request and response data rates are off, so the client's timers catch a stall first, not the server.
  `POST /echo` is a full-duplex echo: it reads 16 KB, writes the chunk back and flushes it before the next read,
  so the server reads the upload only as fast as the client reads the download.
- **Client**: TurboHTTP has no socket-buffer setting and no connect hook. The harness opens each socket itself,
  with the same buffers set before connect and `NoDelay` as `HappyEyeballsConnector` sets it. TLS is `SslStream`
  with ALPN h2 and the platform verifier, which trusts the per-run root through `SSL_CERT_FILE` only (no
  validation callback). The harness gives the TLS stream to `Http2Connection` as `Http2ConnectionManager` does,
  then sends every request through `DispatchAsync` with the default `Http2Options` and `StreamingOptions` (60 s
  `Http2StallTimeoutSeconds`).
- **Load**: per connection, N workers each POST a 4 MiB body (a seeded pattern) to `/echo`, check that the echo is
  identical, and repeat until the deadline. After a failure the connection is closed and its slot reconnects, so
  one stall does not hide the next one. Requests still running two stall periods plus 30 s after the deadline are
  cancelled and counted as hung.
- **Result**: progress every 30 s (`NO PROGRESS` marks an interval with no completed request). At the end: the
  effective buffers, completed requests, MiB each way, throughput, p50/p99/max request latency, and one counter for
  each failure kind. The kinds are send stall (`HTTP/2 connection send stalled`, #197), response-body stall
  (`HTTP/2 response body stalled`), ENHANCE_YOUR_CALM (an `Http2ProtocolException` with that code anywhere in the
  exception chain, such as the client's control-frame queue or CONTINUATION bounds, or a server GOAWAY naming it),
  body mismatch, hung, and other. The ten most frequent messages are listed. `PASS` needs at least one completed
  request and zero failures.

| Option (after `--`) | Default |
| --- | --- |
| `--duration <s>` | 300 |
| `--connections <n>` | 2 |
| `--streams <n>` (concurrent streams per connection, 1 to 100, Kestrel's `MaxStreamsPerConnection`) | 16 |
| `--body-bytes <n>` | 4194304 |
| `--socket-buffer <bytes>` (0 = the OS default, autotuned) | 4096 |

To compare with another commit (for example the one before a fix), check it out in a scratch worktree, copy
`Tools~/h2-interop/` over, and run the same command there: the harness builds against that tree's shadow DLLs.
For a commit without the `editor-harness` shadow variant, copy `Tools~/ci/shadow_build.py` as well.
Recorded runs: `Development~/docs/implementation-journal/2026-12-h2-bidirectional-soak.md`.

## Usage

```bash
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="$HOME/.dotnet"
'Tools~/h2-interop/run.sh'                                  # everything
'Tools~/h2-interop/run.sh' --only adversarial --row hpack/  # one group, no docker
'Tools~/h2-interop/run.sh' --only interop --no-shadow-build
'Tools~/h2-interop/run.sh' --only interop --row /envoy/   # rows of one server (the others print "no row matches" and fail)
'Tools~/h2-interop/run.sh' --serve 0                       # Kestrel for the Unity rows, until Ctrl+C (above)
'Tools~/h2-interop/run.sh' --serve-renegotiation 0         # the renegotiating server for its Unity row (above)
'Tools~/h2-interop/run.sh' --only soak                     # the bidirectional soak, 5 min (above)
'Tools~/h2-interop/run.sh' --only soak -- --duration 180 --connections 1 --streams 100
```

Exit codes:

- 0: every row passed (or is N/A or KNOWN-FAIL, as above).
- 1: a row or a precondition failed. Nothing is ever skipped.
- 2: usage error.
- 3: dotnet or docker is missing (`--only adversarial` and `--only soak` need no docker).

Logs are written to `.build/h2-interop/run` (`interop.log`, `docker-<server>.log`, `soak.log`).
