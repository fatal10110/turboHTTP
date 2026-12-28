# Parser fuzzing (#112)

Fuzz targets for the parsers that read peer-controlled bytes. The harness is a plain .NET 8 console
app (`TurboHTTP.Fuzz`) that links the shadow-built netstandard2.1 DLLs, like `Tools~/autobahn`. Unity
does not import this folder.

| Target | Code under test | Input | Accepted failures |
| --- | --- | --- | --- |
| `h1-response` | `Http11ResponseParser.ParseHeadAsync`, then `Http11ResponseBodySource`: status line, fields, obs-fold, 1xx, framing, body and trailers (RFC 9112) | `[method][read size][raw response]`, the first byte picks GET, POST, PUT, DELETE, PATCH, HEAD or OPTIONS | `IOException`, `FormatException`, `NotSupportedException`, alone or wrapped in `UHttpException` |
| `h1-chunked-body` | `Http11ResponseBodySource`: the streaming chunked decoder and trailers | `[read size][chunked body]` | same as above |
| `hpack` | `HpackDecoder` + Huffman + integer codec + dynamic table (RFC 7541) | `[u16 len][block]...` on one decoder | `HpackDecodingException` |
| `h2-frames` | `Http2FrameCodec.ReadFrameLeaseAsync`, `Http2Settings.ParsePayload`/`Apply` (RFC 9113 4.1, 4.2, 6.5) | `[read size][server frame stream]` | `IOException` (EOF), `Http2ProtocolException` |
| `h2-connection` | the whole `Http2Connection` read loop with a GET open on stream 1: HEADERS/CONTINUATION padding and priority, DATA padding, flow control, SETTINGS, PING, GOAWAY, RST_STREAM, PUSH_PROMISE | `[read size][server frames after the preface]` (the preface reads are capped too) | a dispatch or body failure whose root cause is `Http2ProtocolException`, `HpackDecodingException`, `IOException`, `UHttpException` or `OperationCanceledException` (the read loop closed the connection under a sender waiting for its window, `Http2Connection.Send.cs` `ThrowIfConnectionClosedForSend`); no completion within 10 s after EOF is a hang |
| `ws-frames` | `WebSocketFrameReader` + `MessageAssembler` + permessage-deflate for RSV1 messages (RFC 6455 5.2-5.5, RFC 7692) | `[read size][server frame stream]` | `WebSocketException`, `WebSocketProtocolException`, `IOException` |
| `ws-inflate` | `PerMessageDeflateExtension.TransformInbound` (RFC 7692 7.2.2, bounded output); every input runs twice, with `server_no_context_takeover` (`DeflateStream`) and with a kept window (`ContextTakeoverInflater`) | `[u16 len][compressed message]...` | `WebSocketException`; with a kept window, one that wraps anything but `InvalidDataException` is a finding |
| `json` | `JsonReader` (RFC 8259, depth cap 64) | UTF-8 text | `JsonParseException` |
| `set-cookie` | `CookieJar.StoreFromSetCookieHeaders` and `GetCookieHeader`: attributes, Domain and Path rules, Expires, Max-Age, prefixes, SameSite (RFC 6265 5.2-5.4) | `[origin selector][Set-Cookie values, LF separated]` | none; a Cookie header with CR, LF or NUL, or a cookie sent to `other.test`, is a finding |
| `cache-headers` | `CacheInterceptor.ParseCacheControl`, `ParseAgeSeconds`, `TryParseHttpDate`, `ResolveExpiry`, `TryResolveVary`, `BuildVaryKey` and the variant signature (RFC 9111 4.1, 4.2, 5.1-5.3) | header lines `name: value`, LF separated | none; a delta-seconds value outside 0..2^31, a Vary list that is not distinct and sorted, a signature that does not round-trip or a vary-key part other than `~` or a hash is a finding |
| `auth-challenge` | `AuthChallengeParser.OffersScheme` (RFC 9110 11.1, 11.6.1, 11.7.1) | `[scheme][field values]`, LF separated | none; a case-dependent answer or a match on values without the scheme is a finding |
| `connect-reply` | `ConnectReplyReader.ReadAsync` and the reply's framing and reuse answers (RFC 9110 9.3.6) | raw CONNECT reply | `UHttpException`; an interim status as the final reply, or bytes served after the reply that are not the rest of the input, is a finding |
| `ws-handshake` | `WebSocketHandshakeValidator.ValidateAsync` for the RFC 6455 4.2.2 example key, sub-protocols `chat`, `superchat` (RFC 6455 4.1, 4.2.2) | raw handshake response | none (failures are results); a non-101 success, an unoffered sub-protocol or an error body past 1 KiB is a finding |
| `inflate-layer` | `InflateLayerStream`: gzip members and header flags, CRC32/ISIZE, zlib and Adler-32, raw DEFLATE (RFC 9110 8.4.1, RFC 1950-1952) | `[mode][body]`: bit 0 gzip, bit 1 wire layer, bit 2 async reads, bits 3-6 log2 read size | `InvalidDataException`, `IOException` |
| `wav` | `WavPcmDecoder.DecodeAsync`: RIFF chunk walk, fmt and data chunks, PCM 8/16/24/32 and IEEE float 32 (RIFF WAVE; `TurboHTTP.Unity`, never touches `AudioClip`) | the raw file | `InvalidOperationException` wrapping the decoder's own `InvalidOperationException`; an inner index, overflow or argument fault, a channel count or sample rate below 1, partial frames or more samples than input bytes is a finding |
| `aiff` | `AiffPcmDecoder.DecodeAsync`: FORM chunk walk, COMM (80-bit extended sample rate) and SSND, AIFF-C `NONE` and `sowt` (Apple AIFF 1.3) | the raw file | same as `wav` |

`[read size]` is one byte: every read the target makes returns at most `(byte % 64) + 1` bytes, so frame
headers, length fields and status lines arrive split at every offset, as TCP may segment them (#890).

The `wav` and `aiff` targets add no range check on the samples: IEEE float WAV returns the stored values, NaN included (`seed-float32-nan`; tracked in #1615, which adds the finite check).

Any other exception, a frame or message past its configured bound, more output than input where the
format forbids it, a hang or a memory blow-up is a finding.

## Running

```bash
'Tools~/fuzz/run.sh'                                        # replay the committed corpus, every target
'Tools~/fuzz/run.sh' --driver mutate --execs 1000000        # seeded mutation loop
'Tools~/fuzz/run.sh' --driver libfuzzer --runs 1000000 --time 3600 --target hpack
```

Common options: `--target <name>` (repeatable, default all), `--seed N`, `--max-len N` (default 4096),
`--minimize` (libfuzzer: shrink the work corpus after a run that succeeded),
`--no-shadow-build` (reuse `.build/shadow/editor-harness`, which `check.sh --full` or an earlier harness run built;
a plain `check.sh` does not refresh it). Exit 3 means a tool is missing; exit 1 means a finding, with the input saved
under `.build/fuzz/artifacts/<target>/`.

- **replay** runs every corpus file once. It needs only dotnet and the Unity managed DLLs the shadow
  build uses (`Tools~/ci/fetch-unity-dlls.sh`).
- **mutate** is a fixed-seed mutation loop (bit flips, interesting values, protocol tokens, splices)
  with a watchdog for hangs (30 s per input) and memory (2 GB working set). It has **no coverage
  guidance**: use it where libFuzzer is not available, and do not report its runs as coverage-guided.
- **libfuzzer** is coverage guided. `run.sh` builds with `-p:FuzzDriver=libfuzzer` (adds the SharpFuzz
  package), instruments the TurboHTTP DLL copies in `.build/fuzz/bin` with `sharpfuzz` (never
  `.build/shadow`, which the interop and soak harnesses share) and starts `libfuzzer-dotnet` with
  `-timeout=30 -rss_limit_mb=2560`. It needs `sharpfuzz` (`dotnet tool install --global
  SharpFuzz.CommandLine --version 2.3.0`) and `libfuzzer-dotnet` (built with clang from
  [Metalnem/libfuzzer-dotnet](https://github.com/Metalnem/libfuzzer-dotnet); set `LIBFUZZER_DOTNET`
  to its path). New inputs go to `.build/fuzz/work/<target>`; the committed corpus is read only.
  libFuzzer runs the corpus itself first, so this driver skips the separate replay: instrumented DLLs
  only run under `libfuzzer-dotnet` (outside it they fail with `AccessViolationException`).

`.github/workflows/fuzz.yml` runs the libfuzzer driver, one job per target:

| Run | Executions per target | Time limit per target |
| --- | --- | --- |
| pull request that touches a parser | up to 1M | 3 minutes |
| weekly | no cap | 15 minutes (the run ends on it) |
| manual dispatch | `runs` input, default no cap | `seconds` input, default 15 minutes |

Fifteen minutes keeps the 16 weekly jobs well under an hour each. The slowest target,
`h2-connection`, ran 1,270 to 1,575 executions per second in CI on a restored corpus, so it should make
about 1.1M or more in that time (estimated from runs of 90 to 180 s). Pull requests use seed 1; the
weekly and manual runs use the workflow run number as the seed (`fuzz seed: N` in the log), so each run
explores a different mutation sequence.

The work corpus `.build/fuzz/work/<target>` persists through `actions/cache`: every run restores the
newest corpus saved for its target (key prefix `fuzz-corpus-<target>-`; a pull request reads the default
branch's), and the weekly and manual runs save theirs under a new key, so the next one starts from it
(`work corpus ...: N inputs` in the log). Before saving, `run.sh --minimize` shrinks it with libFuzzer
`-merge=1` (`minimize.sh`, `minimized work corpus ...: A -> B inputs`), so a pull request spends little
of its budget replaying it. Nothing is saved after a finding, a failed or partial merge (including an
input that crashes only during the merge, which lands in the artifacts), an empty result, a cancelled or
timed-out job, or a restore that failed while a saved corpus exists: the previous corpus stays the newest.
`h2-connection` runs on several threads, so its coverage counts vary from run to run and a minimized
corpus replays with fewer features than the full one. Inputs worth keeping for every run still go into
`corpus/<target>/` as committed files.

## Corpus

`corpus/<target>/seed-*` is generated by `dotnet .build/fuzz/bin/Release/net8.0/TurboHTTP.Fuzz.dll
seeds 'Tools~/fuzz/corpus'` from `Seeds.cs`: the inputs the parser tests use plus the RFC 7541
Appendix C and RFC 7692 Section 7.2.3 examples. `.gitattributes` keeps the files byte-exact. Add a
minimized crash input as `corpus/<target>/regression-<issue>` once its fix lands, so every run
replays it.

## Findings

1. Reproduce on an uninstrumented build (`'Tools~/fuzz/run.sh' --target <target>` rebuilds one):
   `dotnet .build/fuzz/bin/Release/net8.0/TurboHTTP.Fuzz.dll replay <target> <input>`.
2. Dedupe with `Tools~/agent-tools/issue_search.py` and file one issue per distinct defect with the
   issue template (protocol or security crashes go to milestone v1.0-beta). Attach the input as hex.
3. The fix adds a regression test under `Tests/Runtime/<area>/` (the `*FuzzRegressionTests` files
   take an inline input) and the input to the corpus.

The Unity Test Runner side is `Tests/Runtime/{Transport/ParserFuzzRegressionTests,
Transport/ConnectReplyFuzzRegressionTests, WebSocket/WebSocketFuzzRegressionTests,
WebSocket/WebSocketHandshakeFuzzRegressionTests, JSON/JsonFuzzRegressionTests,
Middleware/CookieFuzzRegressionTests, Middleware/InflateLayerFuzzRegressionTests,
Cache/CacheHeaderFuzzRegressionTests, Core/AuthChallengeFuzzRegressionTests,
Unity/WavFuzzRegressionTests, Unity/AiffFuzzRegressionTests}.cs`: a fixed seed over
inline seeds, a few thousand inputs per target, so the Unity runtime checks the same oracles the
harness does.

Both sides use one mutator source, `Tests/Runtime/SeededMutator.cs` (#886): the Unity tests compile it
in `TurboHTTP.Tests.Runtime`, and `TurboHTTP.Fuzz.csproj` links the same file (`Compile Include`) for
the mutate driver. Its NUnit helpers (`RunAsync`, `Ascii`, `Hex`, `Lines`) live in
`Tests/Runtime/SeededMutator.Runner.cs`, which the harness does not compile, so keep `SeededMutator.cs`
free of NUnit and Unity references. `Tests/Runtime/SeededMutatorGoldenTests.cs` pins its output for
fixed seeds: a change to the generator, the edits or the token list changes every seeded input, so
update the golden values with it.
