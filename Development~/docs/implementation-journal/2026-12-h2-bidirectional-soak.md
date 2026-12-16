# 2026-12: HTTP/2 bidirectional soak against Kestrel with small socket buffers (#1343, #686)

2026-12-16. Fixed build: main 413c484f with the soak harness of 1ac85a09 (branch `wf/h2-soak`). It contains
#1344 (913b92ca, read-loop control frames queued instead of awaiting the write lock) and a4a44da5 (#1398).
Pre-fix build: 4d28d135 (the parent of 913b92ca), with the same harness files copied into a scratch worktree.
Each build links its own tree's shadow DLLs (`Tools~/ci/shadow_build.py --variant editor`).

## Environment

Linux 6.18 x86-64 VM, 4 vCPUs, .NET SDK 8.0.134, ASP.NET Core 8.0.34 (Kestrel, in-process), loopback only. Other
build and test jobs shared the machine, so the throughput figures are not a benchmark. Unity was not involved:
the harness is the plain .NET 8 `Tools~/h2-interop` project.

## Setup

`'Tools~/h2-interop/run.sh' --only soak [-- options]`. The mode is described in `Tools~/h2-interop/README.md`,
"Bidirectional soak".

- **Socket buffers**: 4096 bytes requested for `SO_SNDBUF` and `SO_RCVBUF` on both sides. Server: on Kestrel's
  listening socket before listen (`SocketTransportOptions.CreateBoundListenSocket`) and again on every accepted
  socket (connection middleware, `IConnectionSocketFeature`). Client: on the harness-opened socket before
  connect. The kernel kept 8192/8192 on both sides in every run (read back per socket). The OS `tcp_rmem` and
  `tcp_wmem` settings were not changed.
- **Client**: `Http2Connection` with the default `Http2Options` and `StreamingOptions`, which include the 60 s
  `Http2StallTimeoutSeconds`. It runs over `SslStream` (ALPN h2, platform verification of the per-run root via
  `SSL_CERT_FILE`) on the harness socket, and requests go through `Http2Connection.DispatchAsync`.
  `RawSocketTransport` cannot set socket buffers, so it is not on this path. The code under test (write lock,
  control-frame queue, flow control, both stall timers) is the same.
- **Server**: Kestrel, HTTP/2 only, `MaxStreamsPerConnection` 100, default flow-control windows, minimum data
  rates off. `POST /echo` streams each 16 KB of the request body back, flushed, while the upload is still
  arriving.
- **Load**: each stream POSTs 4 MiB and verifies the 4 MiB echo, in a loop until the deadline.

## Results

| Run | Build and selection | Result |
| --- | --- | --- |
| A | fixed; defaults: 300 s, 2 connections x 16 streams | PASS. 2801 requests in 302 s, 11204 MiB each way (37.1 MiB/s); latency p50 2.72 s, p99 7.89 s, max 8.27 s; 2 connections opened, none failed. Send stall 0, response-body stall 0, ENHANCE_YOUR_CALM 0, mismatch 0, hung 0, other 0; no `NO PROGRESS` interval |
| B | pre-fix 4d28d135; same as A | PASS. 2563 requests in 302 s, 10252 MiB each way (33.9 MiB/s); latency p50 3.54 s, p99 11.75 s, max 12.50 s; 2 connections, none failed; every counter 0; no `NO PROGRESS` interval |
| C | fixed; `--duration 180 --connections 1 --streams 100` | PASS. 997 requests in 196 s, 3988 MiB each way (20.3 MiB/s); latency p50 19.91 s, p99 24.56 s, max 24.80 s; 1 connection, never failed; every counter 0 |
| D | pre-fix 4d28d135; `--duration 60 --connections 2 --streams 32` (exploratory) | PASS. 640 requests in 64 s, 2560 MiB each way; max latency 7.37 s; every counter 0 |

Run A meets #1343's criterion: no stream failed on the send-stall or body-stall timer, and no connection failed
with ENHANCE_YOUR_CALM. Run C is the same with 100 concurrent streams on one connection, Kestrel's limit. With
100 streams sending DATA, the control-frame queue (256 frames) did not overflow.

**The pre-fix build did not stall either (runs B and D), so this scenario did not reproduce #686 against
Kestrel.** The deadlock #686 describes needs a peer that stops reading its socket while the client's read loop
waits for the write lock. In these runs Kestrel kept reading while it was sending: no 30 s interval passed
without completed requests, and every client write blocked on a full 8 KB socket drained, with or without the
queue. Why Kestrel does this (its internals) was not investigated. The pre-fix build's higher p99 and max
latency in B are noise on a shared machine, not evidence of a stall. The deadlock itself is covered by the
deterministic tests merged with #1344 (`Tests/Runtime/Transport/Http2/Http2ConnectionTests.ControlFrameQueue.cs`):
`ControlFrameQueue_DataWriteHeld_PingIsReadAndLaterFramesProcessed` and
`ControlFrameQueue_PingFloodWhileDataWriteHeld_FailsConnectionWithEnhanceYourCalm`.
