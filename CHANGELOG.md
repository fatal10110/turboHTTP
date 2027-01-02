# Changelog

All notable changes to TurboHTTP will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Breaking
- **Breaking:** the types in `TurboHTTP.Unity.Mobile.Android` (`AndroidCleartextTrafficPolicy`, `AndroidBackgroundWorkBridge`, `AndroidBackgroundWorkConfig`) exist only in Android builds and the Editor, and `TurboHTTP.Unity.Mobile.iOS.IosBackgroundTaskBridge` only in iOS builds and the Editor. Code shared with other platforms needs `#if UNITY_ANDROID || UNITY_EDITOR` or `#if UNITY_IOS || UNITY_EDITOR` around each use, the `using` line included. See `Documentation~/MigrationGuide.md`, "Upgrading TurboHTTP".

### Changed
- HTTP/2 downloads wait for fewer round trips: the default stream receive window (`Http2Options.InitialWindowSize`) is 1 MiB
  instead of 65535 bytes, and the connection window is raised right after the handshake. A slow or unread
  response can hold up to 1 MiB, and all unread responses of one connection up to 8 MiB plus 1 MiB with the
  default limits; set a smaller window to use less memory per response. In a CoreCLR loopback benchmark (not
  Unity, not a device) a 1 MiB download took 1.2 to 1.35 times as long as over HTTP/1.1 with TLS, 2.2 to 2.5
  times before.
- HTTP/1.1 uploads write up to 256 KiB at a time instead of 32 KiB unless
  `StreamingOptions.DefaultStreamingSendBufferBytes` is assigned; `SslStream` connections and HTTP/2 keep
  32 KiB. A streamed upload rents a send buffer of at most 256 KiB. Assign the option to lower it. The effect
  on upload speed in Unity has not been measured.
- `HttpHeaders`: a plain `new HttpHeaders()` (also `UHttpClientOptions.DefaultHeaders`,
  `WebSocketConnectionOptions.CustomHeaders` and `Clone()`) throws `ArgumentException` from `Set`, `Add` and
  the indexer for a name that is not an RFC 9110 token or a value with CR, LF or NUL. `GetValues` and `Names`
  return read-only snapshots. The headers of a request keep the stricter field-value rule, and `Clone()`
  keeps the rule of its source.
- The UniTask adapters resume an `await` that is pending when the response is returned on the main thread,
  for every `PlayerLoopTiming`, `Update` included, from any calling thread. A worker thread that awaits after
  the response was returned (for example a cached one) stays on the worker, and a failed or canceled send is
  not yielded. Blocking the main thread while a worker's pending `await` needs it now deadlocks.
- Forwarded `http://` requests through a proxy count `MaxConnectionsPerHost` per origin and count toward the
  proxy endpoint cap shared with CONNECT tunnels.
- `PooledBuffer<T>`: `TURBOHTTP_POOL_DIAGNOSTICS` adds allocation stack traces and the double-`Dispose`
  exception; `DEBUG` alone no longer captures stack traces or throws on a double `Dispose`.
- `PoolHealthReporter` reports `ByteArrayPool` only.
- The Observability `link.xml` no longer preserves `StackTrace` and `StackFrame`.
- `ConcurrencyLimiter.Release(string)` and `AcquireAsync` are obsolete: hold a permit with `AcquireLeaseAsync`.
- TLS negotiation and platform failures are the new, non-retryable `UHttpErrorType.TlsError`. In 1.1.1 a
  negotiation failure was `CertificateError` over HTTP and `WebSocketError.CertificateError` over `wss://`; its
  `WebSocketException.Error` is now `HandshakeFailed`. A runtime that cannot run the handshake was
  `CertificateError`, `NetworkError` or `Unknown` (WebSocket: `CertificateError` or `ConnectionClosed`). A missing
  TLS backend was `Unknown` (WebSocket: `ConnectionClosed`), BouncyCastle on Linux failed as `CertificateError`,
  and both are now `InvalidRequest`. Builds of `main` after 1.1.1 reported negotiation and platform failures as
  `Unknown` (WebSocket: `HandshakeFailed` with `HttpError.Type` `InvalidRequest`). Certificate verdicts stay
  `CertificateError`. A `switch` over `UHttpErrorType` without a `default` case needs one for the new value. See
  `Documentation~/MigrationGuide.md`, "Upgrading TurboHTTP".
- `BackgroundNetworkingPolicy.RequireReplayableBodyForQueue` is obsolete: it has no effect, so remove the
  assignment.
- `CookieJar.StoreFromSetCookieHeaders` and `GetCookieHeader` with `utcNowOverride` are obsolete and will be
  removed in v1.2: call the overloads without it (#1457).
- The `LoggingInterceptor` constructor with `redactSensitiveHeaders` is obsolete and will be removed in v1.2:
  omit `redactSensitiveHeaders: true`, and replace `false` with
  `redactionPolicy: new RedactionPolicy(Array.Empty<string>())`. A bare `default` literal as the fifth and last
  positional argument, `(sink, level, true, true, default)`, meant `false` and is now a null policy, so headers
  are redacted.
- `DownloadToPersistentDataAsync` and `DownloadToTempCacheAsync` stream the body to disk and fail an integrity
  check with a `UHttpException` (`UHttpChecksumException` for a SHA-256 mismatch) instead of the
  `InvalidOperationException` of 1.1.1. `PathSafety.WriteAtomicAsync` still throws `InvalidOperationException`.
- The `FollowRedirects` warning appears only when `FollowRedirects = true` is set explicitly without a
  `RedirectInterceptor`. A default client returns 3xx responses without logging.
- `CacheInterceptor` honors a request `max-stale`: it serves a stale stored response marked `X-Cache: STALE`
  (never one with `no-cache` or `must-revalidate`, and not past a request `max-age` or with `min-fresh`).
  An `Expires` or `Date` that is not an RFC 9110 HTTP-date is invalid, and an invalid `Expires` makes the
  response already stale. `Retry-After` accepts only delay-seconds or an HTTP-date in IMF-fixdate, RFC 850 or
  asctime form.
- `RetryPolicy.RetryableStatusCodes` accepts 408 and 429. `UHttpError.IsRetryable()` is true for an
  `HttpError` only with 500, 502, 503 or 504.
- A `WebSocketException` for a failed proxy CONNECT carries `HttpError.StatusCode` and redacted
  `HttpError.ResponseHeaders`. `IsRetryable()` is then true only for 500, 502, 503 or 504 (also for a handshake rejection), and a 4xx other than 408 and 429
  stops `ResilientWebSocketClient` reconnects. A CONNECT 407 body over 64 KB is no longer drained: the
  authenticated CONNECT uses a new proxy connection.
- HTTP/1.1 accepts `Content-Length: N, N` with identical values as one length, ignores empty list members
  and treats only SP and HTAB as optional whitespace in list-valued fields.
- `WebSocketConnectionOptions.MaxFrameSize` above `MaxMessageSize` is lowered to it instead of failing
  `Validate`; `FragmentationThreshold` sizes outbound frames only.
- An explicit `PerMessageDeflateExtension` limit above the connection's `MaxMessageSize` is lowered to it.
- Assigning any `Http2` or `Streaming` option, even to its default value, makes the client build its own
  transport, like `ConnectionPool`. `Http2.InitialWindowSize` accepts 1 to 2^31-1, and the HTTP/2
  connection receive window follows `InitialWindowSize` and `Streaming.MaxConnectionBufferedBytes`.
- Custom image and audio decoders resolve before the built-in ones. `TextureOptions.MaxSourceBytes`,
  `MaxConcurrentDecodes` and `MaxQueuedDecodes` are obsolete: use `MaxBodyBytes` and
  `TextureDecodeScheduler.Shared.Configure(...)`.
- `TryAsJson` throws `ArgumentNullException` for a null response and returns false only for an empty body or
  a `JsonSerializationException`. `JsonSerializer.HasCustomSerializer()` is false for the startup
  `JsonUtilitySerializer`.
- `TurboHTTP.Transport` and every other assembly leave `allowUnsafeCode` off.
- `UHttpResponse.TryGetCharsetEncoding(out Encoding)` and `GetCharsetEncoding()` return `false` or `null`
  for a `charset` this runtime cannot decode, and UTF-8 when none is named. `GetContentEncoding()` is
  obsolete. ISO-8859-1 aliases and windows-1252 always decode; other code pages need the I18N assemblies
  in players.
- `PerMessageDeflateOptions.CompressionLevel` uses one scheme for both outbound encoders: 0 is stored, 1-3
  fastest, 4-9 optimal.
- LiteJson hashes object member names with a per-process randomized comparer.
- `FileDownloader` flushes the finished `.part` file to disk before the commit rename (`DownloadOptions.FlushToDisk`,
  default on), refuses a second download to the same destination in the process with `IOException`, and
  creates new partials and sidecars exclusively. `BasePath` is checked again after the partial is open.
- The Android audio temp directory is `Context.getCacheDir()/TurboHTTP/audio` instead of the external
  `Application.temporaryCachePath`. Float WAV samples decode into [-1, 1], with NaN and infinity as 0.
- The background plugin gate follows the defines the build uses, including `BuildPlayerOptions.extraScriptingDefines`, and a
  build whose bridges and plugins disagree fails naming the define. Android logs once when the Java plugin is missing.
  The Android background plugin declares the Gradle `namespace` and `lint {}` block that Unity 2022.3 (AGP 7.1.2 and 7.4.2) and
  Unity 6000 (AGP 8.x and 9.x) need; player builds are pending device validation (#266, #865).
- BouncyCastle certificate verification on Apple platforms needs macOS 10.14 or iOS 12 or later.
- WebSocket `ConnectionQuality` is rated against absolute round-trip time and jitter bands. A slow but steady
  link that reported `Excellent` now reports its real band (a steady 2 s round trip is `Critical`), and small
  rises on a fast link no longer lower the quality.
- `PluginLifecycleState.Created` and `Initializing` are obsolete, because they are never reported.
- `UnityWebSocketClient` closes with the reason "Client disconnected." (before: "Unity component disabled.").
- The HTTP/1.1 response limits are configurable and larger by default: a field line up to 64 KiB (was 8 KiB)
  and a trailer section up to 64 KiB (was 32 KiB). A response over a limit fails with a non-retryable
  `UHttpErrorType.LimitExceeded` instead of a retryable `NetworkError`.
- `MultipartFormDataBuilder.ApplyTo` and `WithMultipartBody` stream a body with a file from disk, or larger
  than 1 MiB, with a known `Content-Length`; the 64 MiB cap of `ApplyTo` and `BuildAsOwner` is removed.
  `AddFileFromDisk` no longer reads the file when called, so keep it unchanged until the request completes,
  and `TryGetBufferedContent` returns `false` for a streamed multipart body.
- The plugin capability guard no longer reads request body bytes, and it guards against accidents, not as a
  security boundary: a plugin interceptor passes on at least one of the handler, context or request it received.
  `GetHashCode()` of `BufferedRequestBody` and `OwnedMemoryRequestBody` is no longer a content hash.
- `UHttpResponse`: the public constructor ignores `bodyFromPool` and never returns the caller's array to a
  pool. The parameter is obsolete and will be removed in v1.2.
- HTTP/2 sends each frame in one stream write (one TLS record for frames up to 16 KB), and a buffered request
  body starts right behind its headers.
- The first request on a new HTTP/2 connection no longer waits for the server's SETTINGS ACK.
- The connection pool reuses the most recently returned idle connection first, so surplus connections reach
  `ConnectionIdleTimeout` and close.
- An entry returned by `MemoryCacheStorage.GetAsync` is read-only; use `CacheEntry.Clone()` to change one.
- An HTTP/2 header or trailer list over `Http2Options.MaxHeaderListSize`, too many interim responses on an HTTP/2
  stream, and a proxy CONNECT reply over a line, header block or interim limit fail with a non-retryable
  `UHttpErrorType.LimitExceeded` instead of a retryable `NetworkError`, also for a WebSocket tunnel. The HTTP/2
  messages start with "HTTP/2 response exceeds a client limit: ".
- The `RetryAttempt` state and timeline event start with the second attempt; before it,
  `GetState<int>("RetryAttempt")` returns 0 instead of 1.
- A redirect hop that keeps the method (such as 307 or 308) sends the body of the original request instead of a
  copy, so `response.Request` shares it: a leased body is not readable there after the request was released.
- A stale-while-revalidate revalidation no longer downloads a replacement body the cache will not store. A
  storable response above the storage's own body limit is not copied for the cache, and the entries it
  supersedes are removed without waiting for its body.
- `CookieJar` calls the `isPublicSuffix` predicate outside its lock, possibly on several threads at once and also
  for cookies it then ignores. A predicate that throws leaves the jar unchanged.
- A WebSocket fragment over the message-size or fragment-count limit, or a continuation frame with RSV1, fails
  on its header, before the payload is read. The close codes are unchanged.
- HTTP/1.1 writes each chunk of a streamed request body in one stream write and sends a ready first read with the
  head (up to `SmallBufferedRequestThresholdBytes`). A chunk holds at most `DefaultStreamingSendBufferBytes` when that is assigned, also when it is not a power of two.
- `DefaultStreamingReceiveBufferBytes` is now the exact bound of one HTTP/1.1 drain read and sizes no buffer.
- An HTTP/2 response header or trailer block over the connection's hard limit fails its own request with a
  non-retryable `UHttpErrorType.LimitExceeded`; the connection's other requests still get `NetworkError`.
- Managed audio and image decoders run on a thread-pool thread, so a custom decoder must not use main-thread
  Unity APIs. The StbImageSharp, NVorbis and NLayer placeholder decoders are no longer registered; their
  public types stay.
- While a fragmented WebSocket message is received, the arrays that hold it take at most twice its size.
- `FileDownloader` reports progress at most every 100 ms instead of after every read, plus one final report
  once the file is at its destination.
- Interceptors behind `AdaptiveInterceptor`, and `response.Request`, see the caller's `Timeout`; the adapted
  value applies to the send without a copy of the request.
- `MainThreadDispatcher`, its PlayerLoop system and its low-memory subscription are created on first use, not
  at startup. `MainThreadDispatcher.Instance` read on a worker thread before the first use throws.
- Old audio temp files are swept from the first audio use, not at startup, on a background thread.
- The HTTP Monitor redacts sensitive fields of request and response bodies, which 1.1.1 kept unredacted. This is
  on by default (`RedactionPolicy.Default`) and changes only the monitor's copy. In JSON bodies the values of
  `password`, `token`, `access_token`, `refresh_token`, `id_token`, `client_secret`, `code`, `code_verifier`,
  `authorization`, `apiKey`, `secret` and `cookie` become `[REDACTED]`. In `application/x-www-form-urlencoded`
  and `multipart/form-data` bodies the same applies to these names and to `api_key`, `key`, `signature`, `sig`,
  `auth`, `X-Amz-Signature`, `X-Amz-Credential`, `X-Amz-Security-Token`, `X-Goog-Signature` and
  `X-Goog-Credential`. Names match ignoring case and `_`, `-`, `.` and spaces. A JSON, form or multipart body
  that cannot be redacted (for example malformed, content-coded, or truncated JSON or multipart) is stored as
  `[REDACTED]` as a whole, and so is a content-coded body without a media type, an image for example. Plain text,
  XML and other bodies are not redacted. To see raw
  bodies, set `MonitorInterceptor.RedactionPolicy = RedactionPolicy.None` (`MonitorCaptureStore.RedactionPolicy`
  for a store of your own) or turn off **Redact Captured Secrets** under Preferences > TurboHTTP; this also
  turns off header and URL redaction at capture. Bodies in exports and in the copy buttons are redacted even
  then. The field names cannot be configured. Replaying a capture with a redacted body warns that the
  placeholder is sent.
- The HTTP Monitor registration is compiled only in the Editor: `ObservabilityModuleRegistration.EnsureRegistered()`
  does nothing in a player.
- The HTTP Monitor details panel shows at most 16,000 characters per text; "Copy full body" and "Copy full
  text" copy everything captured, redacted like an export.
- `SaveRecordings` writes through a temporary file next to the recording, so the directory must allow new files
  and a recording path that is a symbolic link is replaced.
- The NAT64 fallback for IPv4 literals remembers prefixes and unroutable literals per connection pool for 30
  seconds.
- The package's `link.xml` files no longer keep types that TurboHTTP references directly (such as `SslStream`,
  `HMACSHA256`, `RawSocketTransport`, `JsonSerializer` and `UHttpStreamingResponse`), so a stripped player no
  longer keeps their unused members. An application that looks such a type up by name needs its own rule. Not
  verified with a stripped player build.
- Fewer allocations and copies: main-thread delivery of WebSocket messages and `MainThreadDispatcher.Enqueue`,
  LiteJson string, number and top-level array reading, `PollSelect` receives, and pending `Saea` reads and
  writes (measured on .NET).
- `RecordReplayTransport` records a content-coded JSON, form or multipart response with fewer copies of it in
  memory.
- HTTP/2 connections without open streams close with GOAWAY after `ConnectionPoolOptions.ConnectionIdleTimeout`,
  and the next request opens a new one (#717).
- On iOS and Android players `Http2Options.ReuseProbeIdleThreshold` now defaults to 15 seconds; set
  `TimeSpan.Zero` to turn the probe off. Device validation is pending (#717).
- HTTP/2 uploads size DATA frames to fill whole TLS records: 16375 bytes of payload at the default
  MAX_FRAME_SIZE instead of 16384, so a large upload over BouncyCastle needs about half the TLS records at that
  size.
- With `SocketIoMode.Saea` or `SocketIoMode.PollSelect`, the synchronous `Read` and `Write` of a connection leased
  from `TcpConnectionPool` throw `NotSupportedException` instead of blocking a thread on the asynchronous
  operation. Use `ReadAsync` and `WriteAsync`. Requests, `WebSocketClient` and the default `NetworkStream` mode
  are not affected. A stream taken directly from `RawSocketWebSocketTransport.ConnectAsync` with `Saea` or
  `PollSelect` refuses the synchronous calls too.
- `JsonUtilitySerializer`: when an element of a top-level JSON array repeats a member name, `JsonUtility` decides
  which value is kept, as it already did for a single object. 1.1.1 kept the last value in arrays (#1904).
- Fewer allocations for idempotent HTTP/1.1 requests on a reused connection, proxied ones included (one token
  source and one timer, no pool key string per request), and for HTTP/2 requests with common mixed-case header
  names, which are lowercased without a new string. An idle HTTP/2 connection no longer runs its maintenance and
  keep-alive timers (measured on .NET).
- A request that reuses an HTTP/2 connection waits in fewer async layers. A small GET (ten request headers, an
  empty 200 response) allocates 3,792 bytes, against 4,648 just before this change (#1956). Measured on an
  optimized .NET 8 build, not on Mono or IL2CPP; 1.1.1 was not measured.
- A warm HTTP/1.1 request (direct, reused connection, no retry) allocates about 1,100 to 1,250 bytes less than
  just before this change (#120). Measured with `Tools~/bench` on loopback with an optimized .NET (CoreCLR) build,
  not on Mono, IL2CPP or a device. A further step, measured the same way against the build just before it, takes
  about 750 to 820 bytes more off a buffered 1 KB GET or POST on a reused connection (#120).
- On .NET (the experimental CoreCLR backend of Unity 6.7), `SslStream` connections offer TLS 1.2 and 1.3 by name.
  Before, the operating system chose (`SslProtocols.None`), and a Windows machine could still offer TLS 1.1
  (#1996). On Linux, a `MinProtocol` or `MaxProtocol` in `openssl.cnf` no longer narrows this offer. Mono and
  IL2CPP are unchanged. Tested with .NET 8 on Linux, not on Unity 6.7, Windows or macOS.
- WebSocket: `new PerMessageDeflateOptions(clientNoContextTakeover: false)` now keeps the compression window
  between outgoing messages; before, each message was still compressed on its own. It changes the bytes sent and
  holds about 224 KB per connection (measured on .NET 8), unless the server's response has
  `client_no_context_takeover` (#1097).
- BouncyCastle TLS: certificate verification no longer blocks a thread-pool thread (#923). The effect on Android
  has not been measured on a device.
- Windows with `TlsBackend.BouncyCastle`: when no installed root matches, certificate verification lets Windows
  download the missing root of its own root program (#938). The 10 s limit of a verification includes the download.
  AIA fetching and revocation checks stay off. This follows Microsoft's documentation of the crypt32 flags; it was
  not checked on Windows.
- Outside IL2CPP players a new connection no longer waits, for up to 1 s, for a socket operation that was
  abandoned while pending; IL2CPP players behave as before (#531). Not run in a Mono player.
- Android background networking no longer makes a blocking JNI call per request once its plugin is initialized
  (#983). Not checked on a device or emulator.
- `AndroidBackgroundWorkConfig.GuardGraceMilliseconds` is obsolete: it has no effect, so remove the assignment.
  `BackgroundBudgetMilliseconds` sets when a paused app's requests expire.

### Added
- WebSocket: permessage-deflate can keep its window between messages (context takeover):
  `PerMessageDeflateOptions` with `clientNoContextTakeover: false` and/or `serverNoContextTakeover: false` (the
  constructor rejected `serverNoContextTakeover: false` before). Experimental, like the rest of permessage-deflate,
  and not yet run on Unity (#1097).
- `Http2Options.Enabled` (default `true`) keeps a client on HTTP/1.1. A server that answers
  `HTTP_1_1_REQUIRED` moves its origin to HTTP/1.1, and the refused request is sent once more when that is safe.
- `WebSocketConnectionOptions.DeliverPooledMessages` (default `false`): `OnMessage` gets the pooled message
  without a copy, valid until the handlers return.
- `WebSocketConnectionOptions.EnableMetrics` (default `true`).
- `RecordReplayTransportOptions.MaxTotalRecordBytes` (off by default) limits the body bytes of a whole recording.
- `TURBOHTTP_NO_BOOTSTRAP` scripting define: leaves the `TurboHTTP.Complete` assembly out, and the project
  registers what it needs itself.
- `PluginContext.RegisterInterceptor(IHttpInterceptor, InterceptorPlacement)` and `InterceptorPlacement`.
- `ConcurrencyLimiter.AcquireLeaseAsync(string, CancellationToken)`.
- `UHttpErrorType.TlsError`.
- `WebSocketConnectionOptions.SocketIoMode` selects the socket I/O mode of a WebSocket connection:
  `NetworkStream` (default), `Saea` or `PollSelect` (#1964). `ConnectionPool.SocketIoMode` covers HTTP only.
  `Saea` and `PollSelect` are not yet validated for WebSocket on an IL2CPP player (#2012).
- `StreamingOptions.StreamingResponseIdleTimeoutMs` (default 0, off): a read of a streamed response body that
  waits this long with no body byte arriving fails with `UHttpException` (`Timeout`), and the HTTP/1.1
  connection is closed or the HTTP/2 stream is reset.
- `UHttpError.ResponseBody`: `GetJsonAsync`, `PostJsonAsync`, `PutJsonAsync`, `PatchJsonAsync` and
  `DeleteJsonAsync` keep a copy of a non-2xx response body on the exception they throw. The copy is redacted and
  cut to 4096 characters; a body that cannot be redacted safely is only `[REDACTED]`.
- `UHttpRequest.AddHeaders(HttpHeaders)` adds fields and keeps the ones the request already has; `WithHeaders`
  still replaces the whole set.
- `MonitorCaptureStore` and the `MonitorInterceptor(MonitorCaptureStore)` constructor: a client captures with its
  own settings, history and byte budget.
- `UHttpStreamingResponse.IsSuccessStatusCode`, `EnsureSuccessStatusCode()`, `Request` and `ElapsedTime`.
- `DownloadOptions.ResumeKey`: `FileDownloader` resumes a partial after its URL changed, for example a signed URL.
- `UHttpChecksumException`, the base of `ChecksumMismatchException`: one `catch` handles a checksum mismatch of
  `FileDownloader` and of the Unity download helpers.
- `UnityAtomicWriteOptions.IntegrityStreamValidator`: a custom integrity check that reads the payload as a stream.
- `CachePolicy.AddXCacheHeader` and `CacheInterceptor.ProvenanceStateKey`.
- `CachePolicy.AddCacheStatusHeader` (default `false`) appends an RFC 9211 `Cache-Status` member to each response
  that passes the cache. `X-Cache` is unchanged and still on by default.
- `LiteJsonSerializer(int, int, bool readFractionsAsDecimal)` and `ReadFractionsAsDecimal`.
- `TurboHTTP.Core.UHttpDiagnostics.SetSink`/`ResetSink`: the diagnostic sink in Core, without the
  Observability module. `TurboHttpDiagnostics` forwards to it.
- `CachePolicy.VariantIndexCapacity` (0 = automatic) bounds the in-memory `Vary` variant index.
- `request.WithMultipartBody(MultipartFormDataBuilder)` (Files), the fluent form of `ApplyTo`.
- `IWebSocketLimitAwareExtension` (experimental): an extension receives the connection's message limit
  before negotiation. `PerMessageDeflateExtension` implements it.
- `RequestQueue<T>(int capacity)`, `Capacity` and `TryEnqueue` in `TurboHTTP.RateLimit`.
- `DecoderRegistryBuilder.SetMaxImageDecodeConcurrency` and `SetMaxAudioDecodeConcurrency` bound managed
  decodes.
- `TurboHTTP.JSON.SystemTextJson`: an opt-in assembly with `SystemTextJsonSerializer`, compiled only with
  `TURBOHTTP_USE_SYSTEM_TEXT_JSON` or the UPM package `org.nuget.system.text.json` 8.0.0 or newer, and
  registered with `JsonSerializer.SetDefault`. `TurboHTTP.JSON` keeps only the `WithJsonBody(options)` overload.
- `BackgroundNetworkingPolicy.GracePeriodBeforeQueue` (default 2 s) queues a replayable request shortly before the
  platform expires its background budget.
- `PlatformConfig.RecommendedMaxConnectionsPerHost` (16, or 8 on iOS and Android players) is the default of
  `ConnectionPoolOptions.MaxConnectionsPerHost`.
- `UHttpError.RedirectRefusal` and `RedirectRefusalReason` say why a redirect was refused.
- `WebSocketConnectionOptions.QualityBands` (`ConnectionQualityBands`, experimental) sets the limits behind
  `ConnectionQuality`.
- `IWebSocketReconnectEvents` carries `OnReconnecting` and `OnReconnected`; `ResilientWebSocketClient` and
  `UnityWebSocketBridge` implement it.
- `UnityWebSocketClient.ConfigureOptions` adjusts the options of each connect, and its `OnClosed` event gives
  the close code and description (`UnityWebSocketCloseReason`).
- `UHttpRequest.CreateDerived()` and `CreateDerived(TimeSpan)`, `RequestContext.DispatchDerivedAsync` and
  `RequestContext.DiscardResponseBodyAsync`, for interceptors that rewrite or re-send a request.
- `DetachedBufferedBody.Sequence` and `Dispose()` (it implements `IDisposable`), and
  `HttpHeaders.TryParseHttpDate`.
- Sample `Custom Interceptor`: a retry interceptor written with the public API only.
- `RequestMetadataKeys.SkipAuth`: a request sent without a credential from `AuthInterceptor`.
- `CookieJar` snapshot and restore: `CreateSnapshot`, `RestoreSnapshot` and `CookieSnapshotEntry` (#759).
- `RawSocketTransport(TcpConnectionPool, Http2Options, StreamingOptions, bool ownsPool = true)` and
  `TcpConnectionPool(ConnectionPoolOptions, TlsBackend)`: transports can share a pool they do not own.
- `StreamingOptions.MaxHttp11FieldLineBytes`, `MaxHttp11HeaderBytes`, `MaxHttp11TrailerBytes` and
  `MaxHttp11InterimResponses`.
- `CacheInterceptor.InvalidateAsync(Uri, CancellationToken)` and `ClearAsync(CancellationToken)`.
- `ICacheStorageLimits` (`MaxEntryBodyBytes`): an `ICacheStorage` reports the largest body it keeps.
  `MemoryCacheStorage` implements it.
- `ICacheMetadataStorage` (`GetMetadataAsync`, `TryReplaceAsync`), `CacheEntry.WithoutBody` and
  `CacheEntry.IsMetadataOnly`: an `ICacheStorage` answers cache decisions without loading bodies and can be shared by
  several `CacheInterceptor` instances. `MemoryCacheStorage` implements it. An unsafe method through one of them also
  covers the responses the others are about to store.
- `JsonWebSocketSerializer<T>(Func<T, string> serialize, Func<string, T> deserialize)`: a serializer of its own
  instead of the registered one.
- `UHttpClient.WebSocketBridge(...)` (string or `Uri`, with or without a configure callback) connects like
  `UHttpClient.WebSocket(...)` and returns `Task<UnityWebSocketBridge>`. To migrate, replace
  `(UnityWebSocketBridge)await client.WebSocket(url)` with `await client.WebSocketBridge(url)`; `WebSocket(...)`
  is unchanged and still returns `Task<IWebSocketClient>`.
- `RateLimitInterceptor` (`TurboHTTP.RateLimit`, added with `options.WithRateLimit(...)`): a token bucket limit on
  requests per time window, per host, route or client. A request without a token fails with
  `RateLimitExceededException` or waits, and a 429 with `Retry-After` pauses the bucket (#118).
- `TurboHTTP.Parallel`: `BatchAsync`, `RaceAsync` and `AllOrNoneAsync` on `UHttpClient` send several requests at
  once (#119). In code declared inside a `TurboHTTP` namespace, `Parallel` now means this namespace: write
  `System.Threading.Tasks.Parallel` there.
- From this release on, GitHub Releases attach the Asset Store copy of the package
  (`TurboHTTP-vX.Y.Z-asset-store.zip`).

### Fixed
- Unread HTTP/2 responses that had been received in full or reset by the server no longer block the other
  responses of their connection for good.
- `PooledBuffer<T>.Memory` throws `ObjectDisposedException` after `Dispose` in release builds.
- The Editor preferences no longer overwrite the `MonitorInterceptor` settings on every Play Mode change. Each
  is written after a domain reload and when that preference changes, so a value set by application code (for
  example in a `BeforeSceneLoad` initializer) is kept, and **Redact Captured Secrets** never replaces a custom
  `RedactionPolicy`.
- A final non-2xx response during an HTTP/1.1 upload now stops the body over TLS and for large buffered
  bodies, not only for streamed cleartext bodies. Connections to HTTP/1.0 peers are closed after each
  response.
- A leased or stream request body is kept until its send has finished internally, so an HTTP/2 upload that goes
  on after an early response no longer sends bytes of a buffer that is back in its pool. After a streaming send
  the body may be released shortly after `Dispose`, on another thread. Disposing an incomplete HTTP/2 response
  ends an upload that waits for window, and a request whose error was reported is not sent again (#1686).
- HTTP/2 ends an upload blocked on flow control after a complete response with `RST_STREAM(NO_ERROR)`, and a
  `Host` header sets `:authority` (two values or an invalid one fail with `InvalidRequest`).
- `Dispose()` of a streaming response drains an unread HTTP/1.1 body like `DisposeAsync()`.
- WebSocket metrics and quality events no longer run on the receive loop, so a slow handler cannot delay
  Pong replies or reads.
- `CacheInterceptor` freshness no longer follows a device clock set back, and an origin `X-Cache` is kept.
- `UnregisterPluginAsync` no longer holds the plugin gate during `ShutdownAsync`, and `UHttpClient.DisposeAsync`
  awaits `IAsyncDisposable` interceptors and an owned transport.
- The HTTP Monitor logs capture failures to the diagnostics sink by default, runs `HeaderValueTransform`
  after redaction, and bounds streamed captures.
- `JsonUtilitySerializer` ignores a byte order mark, limits nesting to 64 levels and throws on NaN and
  Infinity fields.
- A `WebSocketClient` connect that fails or is canceled raises `OnError` and `OnClosed` on a thread-pool
  thread, never inside the `ConnectAsync` call, so a handler that reconnects no longer nests one attempt in
  another until the stack overflows.
- Direct `ws://` and `wss://` connections to a scoped IPv6 literal dial with the zone id, and a TLS provider gets an
  IPv6 literal without brackets or zone. Device validation is pending (#1621).
- An interface name as the zone id of an IPv6 literal (`http://[fe80::1%25eth0]/`, `ws://` alike) is dialled
  as that interface's index; Mono failed it with `Invalid arguments`. A name that matches no interface, or a zone
  id longer than 64 characters or with characters other than RFC 3986 unreserved ones, fails with
  `InvalidRequest`; an empty zone id counts as no zone. On Windows use the number. Not confirmed in a player on a
  real link-local address (#825, #1621).
- `FileDownloader`: on Windows, a destination whose `.part` path is over the runtime's path limit now fails with
  `PathTooLongException` before the request, instead of `DirectoryNotFoundException` after it. Not yet run on
  Windows (#1497).
- HTTP/2 no longer sends the body of an `Expect: 100-continue` request when the final response arrives before
  the wait for the 100 has started.
- `ProxySettings.Validate` rejects a password that `NetworkCredential` cuts at a NUL, instead of the client
  sending the shortened one.
- `CacheInterceptor` no longer counts a `Last-Modified` that is not an HTTP-date as a validator: a stale entry
  with no `ETag` is refetched as a miss, also inside its `stale-while-revalidate` window.
- `WebSocketClient` raises `OnMessage`, and the `OnClosed` of a connection that the server closes or that
  fails, only after the `OnConnected` handlers returned, and never on the `ConnectAsync` stack. No message is
  delivered while such a handler runs, so do not block on `ReceiveAsync` inside `OnConnected`.
- A `ProxySettings` set directly in request metadata with credentials that Basic cannot send fails the request
  with `InvalidRequest` instead of sending them.
- A `Dispose` that overlaps `ConnectAsync` no longer leaves the factory's WebSocket transport undisposed.
- HTTP/2 repeats a request once without `Expect: 100-continue` after an early 417, like HTTP/1.1 (#391).
- A response body read that starts after its transport was disposed fails with `NetworkError`.
- Discarding an intermediate response no longer fails when the body's `Abort` throws.
- Over HTTP/2, a failure of the upload after the response started (a lost connection, a body source that throws,
  the deadline) is reported only through the response body; an `IHttpHandler` no longer also gets
  `OnResponseError` after `OnResponseStart`.
- `WithFileBody` fails the send of a file that changed size instead of sending a truncated file, sends the whole
  target of a symbolic link, and reports an unreadable file when the body is created.
- A streamed HTTP/1.1 request body whose source returns an invalid read count fails the request instead of
  writing past the buffer or the `Content-Length`.
- On Mono, a URI with a malformed punycode host label no longer lets an `IndexOutOfRangeException` escape; it is
  rejected like any other host without an A-label form.
- A leased or stream body that an interceptor put on the final redirect hop is released when the send ends.
- `WithFileBody` fails the send instead of sending an empty body when an empty file has grown. An empty file is
  now opened at the send, so a missing or unreadable one fails too. This also holds for a redirect hop.
- `AudioClipHandler.GetOptions()` reports the temp-file values in use, also after a direct
  `UnityTempFileManager.Shared.Configure`.
- A failed `SaveRecordings` keeps the previous recording file.
- A recording no longer keeps a sensitive JSON field of a member that a later member of the same name replaces
  (`{"data":{"token":"..."},"data":1}`) when nothing else in the body is redacted. Such a body is now stored without
  the replaced member. A recording made before holds the secret, and one with such a request body no longer matches it
  strictly: record it again.
- A recording redacts a JSON body sent without a `Content-Type`, replaces a body with several media types, one of them
  redactable, keeps secrets of URL-valued match headers out of the match key and mismatch messages, and drops digest
  headers of a body that is not stored as it was sent. A gzip or deflate-coded JSON, form or multipart request body is
  decoded before it is redacted and matched, so different bodies no longer share a match key. Some older recordings no
  longer match strictly and may still hold the secret: see `Documentation~/Modules/Testing.md`, "Upgrading".
- A redirect that keeps the method (such as 307 or 308) of a request with an empty body keeps its request
  trailers; before, the hop sent the `Trailer` field without them. A hop that drops the body no longer sends that
  `Trailer` field.
- Canceling the token of `DecoderRegistry.WarmupImageDecodersAsync` or `WarmupAudioDecodersAsync` while a decoder
  warms up cancels the returned task. Before, it logged "decoder warmup failed" and could complete successfully.
- A redirect to another origin no longer sends trailers named `Authorization`, `Proxy-Authorization`, `Cookie` or
  listed in `CrossOriginStrippedHeaders`, on that hop or a later one. Before, the hop removed these names from the
  header fields but still announced and sent them as request trailers.
- Record mode fails a recording when a `gzip` or `deflate`-coded response that it has to decode (JSON, form,
  multipart or no `Content-Type`) is cut or fails its checksum. Before, what decoded could be stored as a complete,
  shorter body.
- Disposing a `CacheInterceptor` no longer cancels the invalidations of an unsafe method in a storage passed in
  through `CachePolicy.Storage`, so another interceptor over it does not keep serving the invalidated response.
  Dispose such a storage after `DisposeAsync` has completed and the unsafe requests in flight have finished.
- A form body with a sensitive field and without a media type is now redacted by recordings, the HTTP Monitor and
  the error-body copy in `UHttpError.ResponseBody`. A recording made before may hold the secret, and a schema
  version 2 one with such a request body no longer matches strictly: record it again.
- Proxy bypass rules: a port or CIDR prefix length written with a plus sign (`example.com:+443`, `10.0.0.0/+8`)
  matches in every region. Where the culture's plus sign is not a plain `+` (for example `he-IL`), such a rule
  did not match (#1903).
- `Texture2DHandler`: the source size limit reads `Content-Length` as digits only (RFC 9110 section 8.6). A
  signed value is ignored in every region, and the received body is still measured against the limit.
- `CookieJar`: a very large `Max-Age` is compared with the time left before the last representable date, instead
  of relying on an exception that a 32-bit ARM IL2CPP player did not raise, which dropped the cookie. The fix has
  not been run on ARMv7 (#1718).
- `RetryExhausted` is recorded in the request timeline before the last attempt's error or response reaches the
  caller.
- `RetrySucceeded` is no longer recorded when the body of a retried buffered response fails or exceeds
  `MaxBufferedResponseBodySize` (#1921, #1946).
- HTTP/2: cancelling a request during its upload, after the response started, always ends the request at once. It
  could wait for the response handler when a frame write or a body read was in progress.
- HTTP/2: a request whose body can be sent only once goes to another connection when its connection refuses it
  before it gets a stream (for example a GOAWAY while it waits for a free one) or does not answer the reuse PING.
  1.1.1 failed it with `NetworkError`.
- HTTP/2: when a server raises `SETTINGS_MAX_CONCURRENT_STREAMS`, queued requests now open their streams after
  the SETTINGS ACK. A server that enforces its settings from the ACK on could end the connection.
- WebSocket: the buffer returned by `IWebSocketExtension.TransformOutbound` is now disposed also when the
  connection rejects that extension's RSV bits.
- WebSocket: with permessage-deflate and default options, a compressed message that ends inside a DEFLATE block
  now fails with `WebSocketError.DecompressionFailed` (close code 1007) and data after a final block is decoded;
  both reached the application as a shortened message without an error (#2021). A managed decoder replaces
  `DeflateStream` for inbound messages. In a Linux benchmark (different messages of 1 to 100 KB) it took 0.7 to
  1.2 times as long as `DeflateStream` on .NET 8 and 1.2 to 2.3 times as long on Mono 6.8, depending on the data
  and size. Not measured on Unity, IL2CPP or a device (#2027).
- WebSocket: sending a message of about 2 GB no longer aborts the connection after the message was written.
- WebSocket: when every address of a connect fails, the first failure keeps its original stack trace, as over HTTP.
- HTTP/2: a cancellation callback on a connection's token that throws (for example one the transport stream
  registered) no longer stops the connection's disposal or failure handling half way, which could leave requests
  open and the stream unclosed.

## [1.1.1] - 2026-12-14

A maintenance release for Unity 6.7.

### Fixed
- Unity 6000.7 no longer reports static-state (`UAL0010`, `UAL0013`) or deprecated-symbol (`UAC0009`)
  warnings for the package in the default configuration (#1327). 1.0.1 and 1.1.0 show them there, so the
  1.0.1 entry about Unity 6 warnings does not hold for 6000.7. With `TURBOHTTP_BOUNCYCASTLE` defined, the
  bundled BouncyCastle library still reports warnings.

### Known issues
- With Enter Play Mode set to skip domain reload (the default for new projects from Unity 6.6), a
  `UHttpClient` kept in a `static` field is unusable in the next Play session. Create it once per session,
  as Troubleshooting shows ([#1328](https://github.com/fatal10110/turboHTTP/issues/1328)).
- The Windows IL2CPP disposal issue listed under 1.1.0 remains
  ([#1324](https://github.com/fatal10110/turboHTTP/issues/1324)).

The known issues listed under 1.0.0 still apply, as do the items not verified there. No physical iOS device
and no macOS machine was used to check this release.

## [1.1.0] - 2026-12-14

Raises the minimum Unity version. The runtime and editor code is the same as in 1.0.1.

### Changed
- The minimum supported Unity version is now 2022.3 LTS; it was 2021.3 LTS. Projects on Unity 2021.3 stay
  on 1.0.1.

### Known issues
- Windows IL2CPP players built with Unity 2022.3: when `DisposeInterceptors` is set and an interceptor's
  `Dispose` throws, `UHttpClient.Dispose()` can leave other interceptors undisposed or throw. Make sure
  interceptor `Dispose` methods do not throw. 1.0.1 does the same on Unity 2022.3
  ([#1324](https://github.com/fatal10110/turboHTTP/issues/1324)).

The known issues listed under 1.0.0 still apply, as do the items not verified there. No physical iOS device
and no macOS machine was used to check this release on Unity 2022.3.

## [1.0.1] - 2026-12-13

A maintenance release with no intended behavior change.

### Fixed
- Unity 6 no longer reports compiler warnings for the package's runtime, editor and sample code in the
  default configuration (#1318). With `TURBOHTTP_BOUNCYCASTLE` defined, the bundled BouncyCastle
  library still reports warnings.

The known issues listed under 1.0.0 still apply, as do the items not verified there. The physical-device
checks of 1.0.0 were not repeated for this release.

## [1.0.0] - 2026-12-12

The first stable release. It is 1.0.0-pre.2 plus the fixes and validation below.

### Release status
Validated on: the Unity 2021.3 Editor, Windows Mono and IL2CPP players, macOS Mono and IL2CPP players,
Android IL2CPP ARM64 (an Android 12 phone and API 23-36 emulators) and iOS IL2CPP ARM64 (an iPhone on iOS 27,
and the iOS 26.4 simulator). The full suites last ran on the commit whose package code this release ships
(Android and Windows), or on one that differs from it by a single device-only test (iOS and macOS).

Not verified in 1.0.0:
- IPv6-only and NAT64 networks (#1283).
- iOS versions older than the current one (#1302).
- On Android, a switch between Wi-Fi and mobile data (#1284). Losing and regaining Wi-Fi was checked.
- Linux players: the last full-suite runs did not include one.
- The Phase 22a latency budget for buffered small bodies (#1265).

Known issues:
- HTTP/2: resetting a stream while its data is still arriving can send an extra
  `RST_STREAM(STREAM_CLOSED)` (#1308).
- On an Android phone, an HTTP/2 download left unread across app suspension often failed with a network
  error on resume; the next request succeeded (#1314).
- A BouncyCastle handshake stall with a restricted thread pool was seen on the iOS simulator (#447).
- A Windows IL2CPP test player hung once at the end of a full run; the cause is not known (#1309).

Android is ARM64 only; ARMv7 is not supported (#1257).

### Fixed
- IL2CPP players that report raw errno values in `SocketException.SocketErrorCode` (Android, iOS) now
  classify those socket errors correctly (#1290).
- Windows IL2CPP: a refused connect is reported as a connection failure, not a timeout, when many sockets
  are pending (#1295).
- HTTP/2: a stream active when its connection is disposed reports the dispose, not a cancellation (#1298).
- Stripped players keep the WebSocket resume listener when the app uses only `TurboHTTP.WebSocket` (#1280).
- `MessagesReceived` already counts a message when `ReceiveAsync` returns it (#1271).

### Changed
- Buffered responses read the body straight into the response buffer, with fewer reads and one copy less
  (#1265).

## [1.0.0-pre.2] - 2026-11-22

The first tagged pre-release. It contains every change since the 1.0.0-pre.1 entry below, which was never
tagged. Feature freeze still applies: the changes are fixes, hardening, validation and documentation.

### Release status
- Not yet validated on a physical iOS device: the device matrix (#99) is pending. BouncyCastle TLS
  (opt-in, `TURBOHTTP_BOUNCYCASTLE`) verifies certificates through the platform on every target, but the
  iOS verifier has run only on the simulator so far (#33, #239).
- Validated for this release: the Unity 2021.3 Editor (full EditMode and PlayMode suites), Windows Mono and
  IL2CPP players at Managed Stripping High, Android IL2CPP ARM64 (a phone and API 23/33 emulators), and
  macOS players.
- Android is ARM64 only; ARMv7 is not supported in 1.0 (#1257).

### Added
- `Http2Options.EnableHttp2ThroughConnectTunnels` (default false): HTTP/2 inside CONNECT proxy tunnels is
  opt-in (#382, #103). `Http2Options` also gained optional extra connections per origin and an idle-reuse
  PING probe (#238, #396).
- The HTTP/2 response handler chain runs off the read loop (#29, #393).
- `UHttpClient.DisposeAsync` awaits plugin shutdown before disposing interceptors and the transport (#385).
- Public API reference documentation: the public Core, Transport, proxy, middleware, auth, cache, retry,
  WebSocket and Unity surfaces carry XML docs, and CS1591 is enforced for Core and Transport
  (#1228-#1233).

### Changed
- HTTP/2 through a CONNECT proxy (opt-in): a cold burst of requests to one origin opens one tunnel,
  and the other requests wait for it instead of each dialing their own (#1180).
- Android support in 1.0 is ARM64 only. ARMv7 (32-bit) has not been tested on a device and is no
  longer listed as supported (#1257).
- `WebSocket` `DisposeAsync` sends a Close frame (1000) instead of aborting (#301, #390).
- `LiteJson` follows the RFC 8259 grammar strictly (invalid JSON that parsed before now throws), accepts a
  BOM, reads UTC timestamps, has `MaxInputBytes` and throws `NotSupportedException` for POCOs (#75, #395).
- Download verification runs whenever an expected hash is set, not only with `VerifyChecksum` (#1201).
- Unity texture and audio decodes are bounded by default and fail closed on unreadable image headers (#1200).
- `SslStream` connections request ALPN through the netstandard2.1 API without reflection, and report no
  ALPN or HTTP/2 where the runtime cannot negotiate it (#303, #381, #418, #430).
- The wire host is checked as an RFC 3986 host before any socket opens (#340, #358); `localhost` names
  resolve to loopback without the platform resolver (#322, #351).
- Happy Eyeballs interleaves address families (#361, #362, #373).
- WebSocket sends the A-label wire host in the `Host` header and CONNECT authority (#309, #371).
- Decompression is bounded: chain cap, per-layer work budget and all `Content-Encoding` lines are
  honored (#1162); Range requests skip content coding and 206 passes through undecoded (#1172).
- HTTP/1.1: empty POST/PUT/PATCH are framed, request `Connection: close` is honored (#1165); response field
  values with control characters are rejected and only SP/HTAB are trimmed (#1186); one stale-connection
  retry for direct and proxied requests (#1193).
- Proxy decision is made per dispatch and request-level `ProxySettings` are validated (#1196); the wire
  (A-label) host is used for proxy bypass, cleartext policy, pool and DNS (#378, #368).
- `'/path'` requests resolve against `BaseUrl` on every runtime and client policy applies to standalone
  requests (#563, #564).
- Cache: sits inside Redirect and Cookie and guards stores on the request as sent (#1198); Vary variants
  are bounded per key and stale entries that can be revalidated are kept (#1179); delta-seconds clamp to
  2^31 and responses without freshness are stale (#1175); only complete streamed bodies are stored
  (#1191); `response_delay` is added to the stored Age (#306, #383).
- Redirects: credential defaults are origin-bound, hops dispatch after the previous hop (#1189).
- OAuth: `redirect_uri` is sent as registered, one refresh is shared per key and rejected tokens recover
  (#1185); `AuthInterceptor` scopes tokens to allowed origins and keeps a caller-set `Authorization` (#1182).
- Cookies: `CookieJar` rejects control characters, parses RFC 6265 cookie-date `Expires` and a
  trailing-dot `Domain` (#1178).
- HTTP/2: stream lifecycle hardening (late signals, upload failure after response start, `:status` rules)
  (#1170); trailers kept on buffered responses (#539, #1188); one dial for a cold origin (#736, #1181);
  consumed-chunk `WINDOW_UPDATE` sent under the connection token (#687, #689); a request deadline after
  response start reports `Timeout` (#409, #420).
- WebSocket: connect failures are classified by cause, `MaxFragmentCount` raised, transport TLS backend
  honored (#1194); keep-alive is correct under backpressure and suspension (#1190); the resilient
  reconnect stops on `CloseAsync`/`Abort` (#1168); `client.WebSocket(url)` holds early messages, inherits
  only safe headers and applies the client proxy (#1199).
- Observability: URLs are redacted in timeline events, errors, URL-valued headers and Monitor exports
  (#1203); compressed bodies are decoded before redaction (#1187).
- Happy Eyeballs keeps racing at the attempt cap and after a failure (#814, #815, #1197).
- Android: deferred-work jobs end on their first run and orphans are cleared at startup (#1211); the
  cleartext policy is rooted in the Complete bootstrap (#1214).
- Tooling: `Tools~/ci/check.sh` gates compile the opt-in define code, replay the fuzz corpus and pin
  asmdef settings (#1224); allocation gates use counted bytes with measured baselines (#881).
- Transports: 1.0 supports only TurboHTTP's own transports (`RawSocketTransport` and the `TurboHTTP.Testing`
  transports); third-party `IHttpTransport` implementations are not supported and the custom-transport
  example is gone from the docs. Public custom transport support is planned (#574, #1237).
  `UHttpRequestBody` has a `private protected` constructor, which states the closed body hierarchy (no
  subclass outside TurboHTTP could compile before either).

### Fixed
- HTTP/1.1 repeats a request once without `Expect: 100-continue` after an early 417 (#214, #392).
- WebSocket: a disconnect of the replacement connection is never lost during a reconnect (#427).
- Socket channels: cancellation wins over any I/O error (#410, #415, #425); no new socket is opened while
  an abandoned socket read is pending (IL2CPP descriptor reuse, #369, #377); `PollSelect` `SendAsync` no
  longer blocks on a full send buffer (#329, #339).
- The HTTP/1.1 head read and the CONNECT reply read race the cancellation token (#293, #346).
- IL2CPP: exceptions thrown in catch clauses stay out of sibling clauses and the HTTP/2 stream is claimed
  before cancel (#318, #320, #334).
- Android: JNI calls run on one attached thread (#328, #335).
- Apple TLS: "no chain to a trusted anchor" (-25318) is reported as `UntrustedRoot` (#333).
- Managed Stripping Medium/High keeps Mono's configuration init (#453).
- The vendored BouncyCastle library (`TurboHTTP.SecureProtocol`) compiles only with `TURBOHTTP_BOUNCYCASTLE`,
  like its glue: without the define no player contains it, including Mono builds with managed stripping
  Disabled, which shipped it before (#870).
- HPACK: the `{` Huffman code and the encoder dynamic table cap (#1161).
- HTTP/1.1 body, 407-drain and WebSocket handshake reads race their token (#345, #226, #1204); pending body
  reads fail on Abort/Dispose and a connection with unread bytes is never pooled (#1174).
- Socket channels: abandoned-read descriptors are held until the read ends (#384, #448, #455); the
  PollSelect poll thread owns the socket close (#1206).
- BouncyCastle TLS: the subject CN is never used as a server identity (#929, #1208); Dispose never blocks
  on a write and data survives a failed reply write (#910, #912); the handshake returns at its deadline
  or cancel (#344).
- Dropped response bodies keep their buffers off the pool and an abandoned streaming body aborts
  (#582, #583, #1183).
- Unity: coroutine requests clean up outside the iterator (#1205); Metrics and Monitor capture request
  data before a streamed body disposes the request (#1171).
- WebSocket user handlers are guarded, connect cancels on Abort and `Create()` works without a transport
  (#1177).

### Breaking
- WebSocket plumbing types are now `internal` (#1145, #1215): `WebSocketFrameReader`,
  `WebSocketFrameReadLease`, `WebSocketFrameWriter`, `WebSocketFrame`, `WebSocketCloseStatus`,
  `MessageAssembler`, `WebSocketAssembledMessage`, `WebSocketHandshakeRequest`, `WebSocketHandshake`,
  `WebSocketHandshakeResult`, `WebSocketHandshakeException`, `WebSocketHandshakeValidator`,
  `WebSocketExtensionNegotiator`, `WebSocketExtensionNegotiationResult`, `WebSocketConstants`,
  `WebSocketProtocolException` and `WebSocketConnection`. `WebSocketClient` is now `sealed`.
- HTTP/2 inside CONNECT tunnels is off by default (#382); set
  `Http2Options.EnableHttp2ThroughConnectTunnels` to opt in.

## [1.0.0-pre.1] - 2026-11-02

First pre-release entry. It was never tagged; its changes ship in 1.0.0-pre.2. TurboHTTP is released under the MIT License (`LICENSE.md`); third-party notices are in
`Third-Party Notices.md`.

### Release status
- Feature freeze until 1.0.0 GA: bug fixes, validation and docs only (#10). Phases 16, 19c, 22d, 23, 24
  (except decompression, already shipped) and 25 are post-1.0 and not in this package.
- Gated in 1.0: HTTP/2 through a CONNECT proxy tunnel is opt-in and off by default
  (`Http2Options.EnableHttp2ThroughConnectTunnels`, #382); device validation (#103) is required before 1.0.0;
  WebSocket permessage-deflate is experimental until its verification gates close (#104); background
  networking is experimental and opt-in (#266); BouncyCastle TLS is opt-in (`TURBOHTTP_BOUNCYCASTLE`, #259).
- `1.0.0-pre.N` tags are to be cut from `main` once published, while the physical-device matrix (#99) waits for hardware;
  `1.0.0` follows #99 and a green full host-editor run. Unity tests run only in the host editor (#188).
- Distribution: Git URL pinned to a commit hash (`https://github.com/fatal10110/turboHTTP.git#<commit-sha>`; the
  `#v<version>` tag form applies once a tag is published) and OpenUPM (`com.turbohttp.complete`). There is no `.unitypackage` or Asset Store listing for 1.0 (#6, #101).
  Internal docs moved to `Development~/`, so Unity no longer imports them into projects.
- The roadmap and milestone mapping are in `Development~/docs/00-overview.md`.

### Modules
Assemblies shipped in this package: `TurboHTTP.Core`, `TurboHTTP.Transport` (raw-socket HTTP/1.1 and
HTTP/1.1 over `SslStream`; Unity's `SslStream` sends no ALPN, so HTTP/2 over TLS needs the BouncyCastle backend,
see `Documentation~/PlatformNotes.md`), `TurboHTTP.Transport.BouncyCastle` (opt-in TLS fallback over the vendored `TurboHTTP.SecureProtocol`
library, compiled with the `TURBOHTTP_BOUNCYCASTLE` scripting symbol; the vendored `TurboHTTP.SecureProtocol` assembly itself is always compiled), `TurboHTTP.Middleware` (redirect, cookie, decompression and
default-header interceptors), `TurboHTTP.Auth` (OAuth 2.0, OIDC, PKCE), `TurboHTTP.Retry`,
`TurboHTTP.Cache`, `TurboHTTP.RateLimit`, `TurboHTTP.Observability`, `TurboHTTP.Files`, `TurboHTTP.JSON`
(with a built-in LiteJson reader/writer), `TurboHTTP.Testing` (`MockTransport`, `RecordReplayTransport`),
`TurboHTTP.Unity` (asset handlers, decoders, mobile networking), `TurboHTTP.WebSocket`,
`TurboHTTP.WebSocket.Transport`, `TurboHTTP.Unity.WebSocket`, `TurboHTTP.UniTask` and
`TurboHTTP.UniTask.WebSocket` (both need the UniTask package), `TurboHTTP.Complete` (startup registration) and the Editor HTTP Monitor window. Retry, cache,
authentication and rate limiting are interceptors on `UHttpClientOptions.Interceptors`.


### Added
- Initial feature set (this is the first release, so these are the shipped features rather than changes
  since an earlier one):
  - Happy Eyeballs (RFC 8305) dual-stack connection racing (`HappyEyeballsOptions`).
  - Proxy support: HTTP/HTTPS proxies with `Proxy-Authorization` and CONNECT tunnels; HTTP/2 through
    CONNECT is opt-in via `Http2Options.EnableHttp2ThroughConnectTunnels` (default false, #382); device
    validation is tracked in #103 (required before 1.0.0).
  - Adaptive networking (`UseAdaptiveNetworking`): timeouts adapted to measured network quality
    (`TurboHTTP.Unity`).
  - Background networking (`UseBackgroundNetworking`): experimental and opt-in with
    `TURBOHTTP_BACKGROUND_NETWORKING`; iOS and Android device validation is pending (#99, #266).
  - OAuth 2.0 and OIDC token acquisition and refresh with PKCE (`TurboHTTP.Auth`).
  - Interceptor pipeline (`IHttpInterceptor`) for request and response mutation.
  - `MockTransport` and `RecordReplayTransport` for offline unit and integration testing.
  - Plugin hooks (`IHttpPlugin`, `PluginContext`) for modular extensions.
  - Modular assembly definitions, documentation (`Documentation~/`), samples and contributing guidelines.
- `UHttpClientOptions.UseAdaptiveNetworking(...)` and `UseBackgroundNetworking(...)` extension methods
  (`TurboHTTP.Unity.Mobile`, `TurboHTTP.Unity` module) replace the removed options properties.
- `BouncyCastleModuleRegistration.EnsureRegistered()` (`TurboHTTP.Transport.BouncyCastle`, only with
  `TURBOHTTP_BOUNCYCASTLE`): registers the BouncyCastle TLS provider explicitly; it also runs at
  startup automatically (#196).
- `JsonUtilitySerializer` (`TurboHTTP.JSON` namespace, `TurboHTTP.Complete` assembly): an
  `IJsonSerializer` backed by Unity's `JsonUtility`, so `AsJson<T>()`, `WithJsonBody(...)` and
  `JsonWebSocketSerializer<T>` work with `[Serializable]` classes with public fields (#271). Types
  without a serializable field (property-only DTOs) and anonymous types throw
  `JsonSerializationException` instead of producing `{}`.
- CI check `check_repo.py coreapi`: the public types of `TurboHTTP.Core` must match
  `Tools~/ci/api-baseline/core-public-types.txt` (at most 60).

### Changed
- `JsonSerializer.Default` is `JsonUtilitySerializer` after startup when `TurboHTTP.Complete` is in the
  project (installed only over the built-in LiteJson default, so an earlier `SetDefault` wins), and
  `JsonSerializer.HasCustomSerializer()` returns true after startup. `ResetToDefault()` still restores
  LiteJson (#271).
- `DecompressionInterceptor`: the default decoded-size limit (`maxDecompressedBodySizeBytes`) is now
  32 MB instead of 256 MB, sized for mobile memory budgets (#74). The same value caps a compressed body
  with a known length. Pass a larger value to the constructor to keep the old limit.
- `DecompressionInterceptor`: buffered responses are decoded into pooled 16 KB segments that the
  response takes over, instead of a growing `MemoryStream` and a final copy (about half the peak
  memory) (#74).
- WebSocket permessage-deflate: on Unity Mono (and IL2CPP) client messages to a server that keeps
  its inflater context (no `client_no_context_takeover`) are now compressed by a managed sync-flush
  encoder instead of being sent uncompressed (#270).

### Fixed
- Background networking (experimental): Android builds no longer break on the Kotlin plugin's missing
  `androidx.work` dependency; the plugin is now `Plugins/Android/TurboHttpBackground.androidlib`
  (Java) declaring `androidx.work:work-runtime` itself (#89). iOS begin/end and Android JNI calls run
  on the calling thread instead of through `MainThreadDispatcher`, so they work while the player loop
  is paused and no worker blocks on the main thread (#88). An iOS foreground request is no longer
  cancelled after 25 s: `backgroundTimeRemaining` = `DBL_MAX` reads as unlimited and expiry comes only
  from iOS's expiration handler (#87). The iOS native plugins are no longer shipped to tvOS (#176).
- `Content-Encoding: deflate` is decoded as the zlib format (RFC 9110 section 8.4.1.2) with its
  Adler-32 checked; raw DEFLATE bodies still decode. A gzip body made of several members decodes, and
  each member's CRC32 and size trailer is checked (#219).

### Breaking
- `JsonWebSocketSerializer<T>`: the reflection mapper is removed; messages go through the registered
  JSON serializer only (#192). DTOs with properties are no longer read or written (with
  `JsonUtilitySerializer`, a property-only DTO fails with `WebSocketError.SerializationFailed`; use
  public fields or register a full serializer with `JsonSerializer.SetDefault`), and a serializer failure
  is no longer retried through dictionary normalization or private-constructor activation.
- Background networking is experimental and opt-in (#106): define `TURBOHTTP_BACKGROUND_NETWORKING`
  per build target in Player Settings to build in the iOS/Android native bridges (an Editor gate
  leaves the plugins out of builds without it). Without the define, `UseBackgroundNetworking()` runs
  with foreground semantics. `IosBackgroundTaskBridge` lost its `fallbackBudget` constructor
  parameter (expiry no longer uses a timer).
- BouncyCastle TLS is opt-in (#196): define `TURBOHTTP_BOUNCYCASTLE` per build target in
  Player Settings > Scripting Define Symbols to compile the `TurboHTTP.Transport.BouncyCastle`
  glue. Without the define, TLS connections with `TlsBackend.BouncyCastle` fail (the provider
  lookup throws `InvalidOperationException`, the inner exception of the request's
  `UHttpException`) and nothing roots the BouncyCastle library, so IL2CPP builds and Mono builds with managed stripping enabled leave `TurboHTTP.SecureProtocol` out (recorded at stripping High; a Mono build with stripping Disabled ships it). `TlsBackend.Auto` is unchanged
  (it never selects BouncyCastle).

Core public surface reduced before the API freeze (#77, #156). Moved types keep their names; add
`using TurboHTTP.Unity.Mobile;` and reference the `TurboHTTP.Unity` assembly.
- `AdaptiveInterceptor` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile` (`TurboHTTP.Unity`).
- `AdaptivePolicy` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `BackgroundNetworkingInterceptor` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `BackgroundNetworkingPolicy` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `BackgroundRequestQueuedException` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `BackgroundRequestBuilderExtensions` (`WithBackgroundReplayKey`) moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `IBackgroundExecutionBridge` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `IBackgroundExecutionScope` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `IDeferredBackgroundWorkBridge` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `NetworkQualityDetector` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `NetworkQuality` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `NetworkQualitySample` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `NetworkQualitySnapshot` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `NetworkQualityThresholds` moved from `TurboHTTP.Core` to `TurboHTTP.Unity.Mobile`.
- `UHttpClientOptions.AdaptivePolicy`, `.BackgroundNetworkingPolicy`, `.BackgroundExecutionBridge` and
  `.NetworkQualityDetector` removed, and `UHttpClient` no longer inserts the adaptive/background
  interceptors itself: call `options.UseAdaptiveNetworking(...)` / `options.UseBackgroundNetworking(...)`.
  `UnityExtensions.CreateUnityClient` no longer reads a background policy; `UseBackgroundNetworking`
  picks the platform bridge when none is passed.
- `ObjectPool<T>` (`TurboHTTP.Core.Internal`) is now internal.
- `ObjectPoolDiagnostics` (`TurboHTTP.Core.Internal`) is now internal.
- `ByteArrayPool` (`TurboHTTP.Core.Internal`) is now internal.
- `ByteArrayPoolDiagnostics` (`TurboHTTP.Core.Internal`) is now internal.
- `SegmentedBuffer` (`TurboHTTP.Core.Internal`) is now internal.
- `SegmentedReadStream` (`TurboHTTP.Core.Internal`) is now internal.
- `PlatformConfig` is now internal.
- `PlatformInfo` is now internal.
- `IL2CPPCompatibility` is now internal (its checks run in the package's PlayMode tests).
- `ProjectJsonBridge` is now internal: `TurboHTTP.JSON` registers itself as before (bootstrap or
  `JsonModuleRegistration.EnsureRegistered()`); plug a custom serializer in with `JsonSerializer.SetDefault`.
- `IJsonBridge` is now internal (it was only usable through `ProjectJsonBridge.Register`).
- `PoolHealthReporter.Register<T>(string, ObjectPool<T>)` (`TurboHTTP.Observability`) is now internal.
- `LegacyHttpHandlerCompatExtensions` removed from Core (it compiled only with `UNITY_INCLUDE_TESTS`; now test code).
- Obsolete `MockTransport.SendAsync(UHttpRequest, RequestContext, CancellationToken)` and
  `RecordReplayTransport.SendAsync(...)` (`TurboHTTP.Testing`) removed: use `DispatchAsync` or
  `TransportDispatchHelper.CollectResponseAsync`.
