# Project status

Remaining work is tracked as GitHub issues by milestone (v1.0-alpha → v1.0-beta → v1.0 GA → v1.1 →
v1.2 → v2.0) and in three projects (v1.0 Release, Protocol & Security, Post-1.0 Roadmap). This file
only maps phases to their plans and (historical) journal entries; issue state on GitHub wins over it.

Plans: `Development~/docs/phases/`. Journal: `Development~/docs/implementation-journal/` (find a
phase's entries with `ls Development~/docs/implementation-journal | grep phase<N>`).

| Phase | Status | Open work |
| --- | --- | --- |
| 1 Foundation, 2 Core types | done | — |
| 3 Client API + HTTP/1.1 (3.1–3.5) | done | detailed plans in `phases/phase3/`; `phase-03-client-api.md` is historical only. Registration moved to the `TurboHttpBootstrap` (#216); player/device checks #100, #99. HTTP/1.1 parser and reuse hardening merged (#200, #215) |
| 3B HTTP/2 | done, hardened | v1.0-beta hardening merged in waves runs w1030 (#198, #210, #224, #234, #241, #244) and w1101 (send-stall #252, idle-stream/first-frame conformance #254) |
| 3C BouncyCastle TLS fallback | re-vendored (strip v2, #223); Auto fails closed (#195); opt-in via `TURBOHTTP_BOUNCYCASTLE` (#259) | chain validation + RFC 6125 matching (#240); native iOS/Android verifiers merged (#253), device rows #239/#33 in #99; **desktop verifier fails on Unity Mono (ECDSA, no root store): owner decision #248**; strip roots drift #249; TLS interop job + negative suite (#274) |
| 4 Pipeline, 5 Content handlers | done | later rewritten as interceptors (22.x); pre-22 phase docs still use old names (#108); old `docs/architecture.md` removed (#107, #189) |
| 6 Performance & hardening, 7 Testing infra | done | soak test (#114) |
| 8 Docs & samples | rewritten against the interceptor API (#269); snippets and samples compile in CI | sample import-and-run recorded in the Editor host run (#268, `2026-11-samples-host-run.md`); README JSON quick start done (#271); #98 closed |
| 9 Platform compatibility | partial (detection/config only) | device matrix #99 |
| 10 Advanced middleware (cache, redirect, cookies) | done | module findings in v1.0-beta/v1.1 |
| 11 Unity integration | done | — |
| 12 Editor tools (HTTP Monitor) | done | capture redaction/memory #92 |
| 14 Post-v1.0 features (Happy Eyeballs, proxy, background, adaptive, OAuth, interceptors, mock server, plugins) | done | background networking experimental and opt-in, Android `.androidlib` (#265); device validation #99 |
| 15 Unity runtime hardening | implemented | certification matrix #105 |
| 16 Rate limiting, WebGL, security/privacy, GraphQL, parallel helpers | planned | #118, #130, #117, #131, #119 |
| 17 CI/CD & release | CI done (lint, CodeQL, TLS interop job #274, manual Autobahn workflow #272); PR CI does not run Unity tests (no license, #188); release process done (tag-triggered GitHub Release, Git URL + OpenUPM, `release-checklist.md`, #101), no tag cut yet | full suites run in the periodic host-editor run (`testing.md`); host player builds `Tools~/unity/build-player.sh` (#273); CI player builds #100; #101 |
| 18 WebSocket client, 18a advanced WebSocket | 18 done; 18a implemented, ships as experimental (owner decision 2026-12-16), Editor (Mono) verified | beta fixes merged (#201, #218, #237, #257); Autobahn 517 cases, 0 failed (#272); WebSocket PlayMode 182/182 (Editor, Mono); Mono compresses through the managed `SyncFlushDeflater` (#295); 18a features (extensions and opt-in permessage-deflate `WithCompression`, `ReceiveAllAsync`, metrics, CONNECT proxy, typed serializers, health) are marked experimental in their XML docs; the 18a gates close later from host-editor runs; left: IL2CPP/device rows of #270 and #104 (#99) |
| 19, 19a (zero-alloc), 19b (unified pipeline) | done | 19c planned (#120) |
| 22 Interceptor rewrite (22.1–22.4) | done | — |
| 22a End-to-end streaming | 22a.1–22a.5 done | 22a.6 validation #102 |
| 22b Expect 100-continue, proxy streaming, trailers | done | plan/semantics fixes #109 |
| 22c HTTP/2 through CONNECT | Editor-validated, device validation pending | h2 inside CONNECT tunnels is default-off (`Http2Options.EnableHttp2ThroughConnectTunnels`, #103); device validation pending (#103/#99) |
| 22d HTTP/2 proxy leg + proxy-aware H2 pooling | planned (clean-break proxy refactor allowed) | plan fixes #125, then #126–#129 (v2.0) |
| 23 API config, 24 content handlers, 25 gRPC | planned | #121, #122–#124, #132 |
| 26 Native TLS backend (AWS-LC), replacing BouncyCastle | proposed: design in `phases/phase-26-native-tls-backend.md`, revision 3 after two rounds of independent review; owner decisions D0–D12 open | #429; only the 26.0 spike (#428 numbers, binary sizes) is proposed for approval now; implementation issues are filed after the design is approved |

Phase 13 has no plan document.

Waves run w1030 (2026-10-30 to 2026-11-01) merged 29 PRs (#194–#244) for v1.0-alpha/beta: 77 of its
92 planned issues closed; partials left open: #1, #7, #8, #30, #33, #35, #82, #110, #142, #162, #167,
#168, #169, #181, #186. The first host-editor Unity run after it found #245 (hangs the PlayMode suite).

Waves run w1101 (2026-11-01 to 2026-11-02) merged 17 PRs (#250–#274) for v1.0-alpha/beta/GA: 29 of its 40
planned issues closed; partials left open for device rows (#99), CI player builds (#100), the CI
license (#188) or later lanes: #1, #8, #98, #110, #115, #151, #186, #196, #221, #226, #239 (also
touched: #33, #181). The full host-editor run after
it completes (2159 PlayMode tests): failures are #248 (desktop verifier), #46 (SslStream SNI for IP
literals on UnityTls), #275 and #276.

Memory targets: < 500 B GC per request on the buffered fast path (Phase 6 goal), enforced by the
allocation gates in `Tests/Runtime/Performance/`.
