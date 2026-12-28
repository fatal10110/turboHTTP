# 2026-12: converted timing tests under CPU load on .NET 8 (#887, #1333)

2026-12-28, commit 6d1b3147 (main 04abf7dc plus the test changes of this lane). This is a result of the Unity-free
harness on .NET 8, not of Unity: the host-editor, player and emulator runs of both issues are still open.
The two "second round" rows ran on commit ac73d6c2, which changed more tests; the other rows were not repeated on it.

## Environment and method

Linux 6.18 x86-64 VM, 4 vCPUs, 15 GB, .NET SDK 8.0.134, loopback only. The harness (`Tools~/unit-tests`) was built
once; each run is one `dotnet test <TurboHTTP.Tests.Runtime.dll> --filter <set>` process with its own results folder.
Several of these processes ran at the same time, next to busy loops (one process per loop), all at nice 5. "Passes"
counts processes; every one had to exit with 0, with the same number of executed tests and no failure. No failed run
was left out or repeated.

## Results

| Set | Tests per run | Runs at once + busy loops | Load average (median) | Passed runs |
| --- | --- | --- | --- | --- |
| #887, converted Http1 and WebSocket tests | 23 | 8 + 8 | 59 | 200 of 200 |
| #1333, converted Http2, WebSocket and Cache tests | 71 | 8 + 8 | 57 | 100 of 100 |
| #887, second round (ac73d6c2) | 5 | 8 + 8 | 53 | 200 of 200 |
| #1333, second round (ac73d6c2) | 18 | 8 + 8 | 57 | 100 of 100 |
| `Http1/` and `WebSocket/` folders | 1709 | 8 + 4 | 54 | 40 of 40 |
| `Http2/` and `Cache/` folders | 2816 | 8 + 4 | 56 | 40 of 40 |
| `Http1/` and `WebSocket/` folders on main 04abf7dc, before the changes | 1709 | 4 + 4 | 31 | 24 of 24 |

The folder rows are extra: they are fewer than the 200 runs that #887 asks for the two folders. The folder counts are
the tests the harness compiles (files without `UnityEngine`, `UnityEditor` or `UnityTest`). Four `[Explicit]`
200-iteration `Loop384_*` tests in the Http1 and WebSocket set were not executed.

## Tests in the #887 set

- From #1639 and #1335: `RawSocketTransport_StreamingBodyRead_IgnoresRequestTimeoutAfterHeaders`,
  `RawSocketTransport_BufferedBodyRead_StillRespectsRequestTimeout`,
  `RawSocketTransport_StreamingConnectionClose_EarlyDispose_SkipsDrainAndCloses`,
  `RawSocketTransport_StreamingBodyRead_UserCancellation_ClosesConnection`,
  `KeepAlive_ReceivesPongWithinTightTimeout_ConnectionStaysOpen`, `ReceiveAsync_ConcurrentCalls_RejectSecondCall`.
- Changed in this lane: `DispatchAsync_HandlerTerminalFailure_DoesNotLeakLeaseOwnership`,
  `RawSocketTransport_ExpectContinue_FinalResponseBefore100_DoesNotConsumeBody`,
  `RawSocketTransport_ExpectContinue_Interim103BeforeFinalResponse_DoesNotConsumeBody`,
  `RawSocketTransport_ExpectContinue_Timeout_SendsBodyAnyway`,
  `RawSocketTransport_ExpectContinue_Timeout_Late100DuringSlowBody_CompletesWithoutByteLoss`,
  `RawSocketTransport_ExpectContinue_Timeout_Late103DuringSlowBody_CompletesFinalResponse`,
  `ReusedConnectionCancelCauseTests` (10 cases), `KeepAlive_ApplicationResumeDuringPongWindow_RestartsDeadline`.
- Second round: `SilentReusedConnection_CallerCancelOrRequestTimeout_KeepsItsErrorAndIsNotRetried` (2 cases) and
  `RawSocketTransportCancellationTests` (3 tests). Their request timeouts of 200 and 500 ms are now 2 s.

## Tests in the #1333 set

From #1335, #1410 and #1739, and the four Http2 tests changed in this lane. The Http2 connection fixtures run each test
three times, so 34 names are 71 tests.

- Cache: `CacheInterceptor_StreamingAccumulatorWriteFailure_DetachesAndDeliversFullResponse`,
  `CacheInterceptor_StreamingResponse_DisposedBeforeEof_IsNotCached`,
  `CacheInterceptor_FaultedPendingStore_DoesNotAbortNextLookup`,
  `CacheInterceptor_WaitsForPendingStoreBeforeServingNextLookup`.
- Http2: `FailAllStreams_PreventsNewStreamCreation`, `ControlFrameWrites_AcquireWriteLock`,
  `SendRequest_AfterGoaway_Throws`, `ContinuationFrame_WrongStream_ConnectionDies`,
  `DataFrame_PaddingLengthExceedsPayload_ConnectionDies`, `NonContinuation_WhileExpectingContinuation_ConnectionDies`,
  `SettingsAck_NonZeroPayload_FrameSizeError`, `SettingsAck_OnNonZeroStream_ProtocolError`,
  `PoolLeak_GoAwayRefusesInFlightStreams_DrainedStreamReturnsToPool`,
  `PoolLeak_MixedOutcomesUnderZeroWindow_EveryStreamReturnsToPool`,
  `ContentLengthPreallocation_CappedByMaxResponseBodySize`,
  `HandlerFailsAfterCancelledUploadAndDisposedBody_NextRequestOnPooledStreamIsUnaffected`,
  `RequestBodyFailsAfterResponseHeaders_BodyReaderFaultsAndBufferedBytesAreReleased`; changed in this lane:
  `SendPostRequest_WithExpectContinue_Interim100_SendsBodyAfterContinue`,
  `SendPostRequest_WithExpectContinue_FinalResponseSkipsBody`,
  `SendPostRequest_WithExpectContinue_RstStreamDuringWaitFaultsRequest`,
  `TrailingHeaders_WithoutEndStream_FailsOnlyAffectedStream`.
- WebSocket: `InvalidUtf8FromServer_ClosesWithInvalidPayloadStatus`, `NormalClose_DoesNotTriggerReconnection`,
  `ReceiveAllAsync_BlocksDuringReconnect_ThenResumesAfterReconnected`, `ReceiveAsync_ConcurrentCalls_RejectSecondCall`,
  `KeepAlive_ReceivesPongWithinTightTimeout_ConnectionStaysOpen`, `WebSocketClientClosedEventOrderTests` (class),
  `ReconnectFromOnClosed_NewConnectionReceivesMessages`,
  `WebSocketClient_EventOnly_AnswersPingAndProcessesCloseBehindFlood`,
  `WebSocketClient_EventOnly_RaisesOnClosedAfterMessagesAheadOfClose`,
  `CloseAsync_ZeroCloseHandshakeTimeout_WaitsForThePeersClose`, `CloseHandshakeLimit_ZeroIsNoLimit`,
  `PeerClose_ZeroCloseHandshakeTimeout_WaitsForServerToCloseTransport`, `CloseAsync_WaitsForServerToCloseTransport`.

The second round is 10 names, 18 tests. They had bounds of 1 or 2 s on something that must arrive; now the test's own
10 s watchdog (Http2) or 10 s (Cache) ends the wait.

- Http2: `SendPostRequest_WithExpectContinue_Interim100_SendsBodyAfterContinue`,
  `SendPostRequest_WithExpectContinue_FinalResponseSkipsBody`, `SendPostRequest_WithExpectContinue_TimeoutSendsBody`,
  `SendRequest_Cancelled_SendsRstStream`.
- Cache: `CacheInterceptor_StaleWhileRevalidate_ServesStaleAndUsesBackgroundContext`,
  `CacheInterceptor_QueuesStoreAfterInnerResponseEndReturns`,
  `CacheInterceptor_WaitsForPendingStoreBeforeServingNextLookup`,
  `CacheInterceptor_FaultedPendingStore_DoesNotAbortNextLookup`,
  `CacheInterceptor_Dispose_CancelsBackgroundRevalidation`, `CacheInterceptor_StreamingResponse_CachesAfterNaturalEof`.

## Not run here

- `Http2FlowControlTests` (`DataReceiving_SendsWindowUpdate`, `WindowUpdate_IncreasesConnectionWindow`,
  `WindowUpdate_Overflow_ConnectionDies`, `WindowUpdate_Zero_ConnectionDies`) and `TcpConnectionPoolTests`
  (`MaxConnectionsPerHost_BlocksWhenAtLimit`, `MaxConnectionsPerHost_WaitThenProceed`,
  `GetConnection_WithPoolKeyOverride_SemaphoreUsesPhysicalEndpoint`): the harness does not compile these files, because
  they mention Unity. They need the host editor.
- `InitializeAsync_WaitsForSettingsAck`, converted in #1335, no longer exists: #1732 removed it together with the wait.
- Converted tests outside the three areas: the `FileDownloader` progress tests, `PollSelectSocketChannelTests`, the Unity
  lifecycle test, and `AbandonedLoopGateTests` (100 loaded runs in #1775).
- Unity EditMode and PlayMode, IL2CPP players and the slow emulator.
