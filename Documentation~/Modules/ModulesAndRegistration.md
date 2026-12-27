# Modules and manual registration

This page covers what the `TurboHTTP.Complete` assembly does at startup, what to call yourself when you do not use it, the scripting defines, and terse reference tables for features that have no page of their own. Member names were checked against the code; see the module pages and the XML docs for behavior.

## What `TurboHTTP.Complete` does

`TurboHTTP.Complete` (`Runtime/TurboHTTP.Complete.asmdef`) is auto-referenced and excluded on WebGL. It references Core, Transport, WebSocket, WebSocket.Transport, Unity.WebSocket, Retry, Cache, Auth, Observability, Files, Unity, Testing, RateLimit, Parallel, JSON and the redirect, cookie and decompression module. Its bootstrap runs at `RuntimeInitializeLoadType.SubsystemRegistration`, before any scene loads, and calls:

| Call | Effect |
| --- | --- |
| `RawSocketTransport.EnsureRegistered()` | Registers the default HTTP transport with `HttpTransportFactory`, so `new UHttpClient()` works. |
| `RawSocketWebSocketTransport.EnsureRegistered()` | Registers the default WebSocket transport. |
| `JsonModuleRegistration.EnsureRegistered()` | Registers the JSON bridge that OAuth, mocks, `GetJsonCoroutine` and the WebSocket JSON helpers use. |
| `JsonSerializer.SetDefault(...)` | Sets `JsonSerializer.Default`. `TurboHTTP.Complete` registers the `JsonUtility` based serializer here when it is built in; without it the default stays the bundled LiteJson serializer. |
| `AndroidCleartextTrafficPolicy.EnsureRegistered()` | Registers the Android cleartext policy. The type exists only in Android builds and the Editor (where the call does nothing), so a call of your own needs `#if UNITY_ANDROID \|\| UNITY_EDITOR`. |

`ObservabilityModuleRegistration.EnsureRegistered()` also runs at `SubsystemRegistration` from its own assembly, only in the Editor (it lets clients append the HTTP Monitor interceptor there). In a player it does nothing; to capture there, add a `MonitorInterceptor` to `UHttpClientOptions.Interceptors`.

If a request fails with "No transport factory configured", the transport registration did not run. `TurboHTTP.Complete` runs these registrations and is kept in builds by `[assembly: AlwaysLinkAssembly]`, so it is missing only when it was excluded from the build (with `TURBOHTTP_NO_BOOTSTRAP`, see below, or removed from an embedded copy of the package). In that case call the methods above yourself at startup, before the first client is created (for example from a `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]` method). Without `TurboHTTP.Complete`, register the JSON serializer you want with `JsonSerializer.SetDefault`. `JsonModuleRegistration.EnsureRegistered()` replaces a JSON bridge registered earlier (see [API Reference](../APIReference.md), "JSON serializers").

### Leaving `TurboHTTP.Complete` out (`TURBOHTTP_NO_BOOTSTRAP`)

Add the scripting define `TURBOHTTP_NO_BOOTSTRAP` in Player Settings (it is set per build target) to leave the `TurboHTTP.Complete` assembly out. The project then makes these calls itself, before the first client is created, from a `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]` method:

| Call | When |
| --- | --- |
| `TurboHTTP.Transport.RawSocketTransport.EnsureRegistered()` | Always. |
| `TurboHTTP.Unity.Mobile.Android.AndroidCleartextTrafficPolicy.EnsureRegistered()` | Always when the project builds for Android, under `#if UNITY_ANDROID \|\| UNITY_EDITOR`. Without it `AllowCleartext = true` can permit cleartext to every host, whatever the app's network security configuration says. |
| `TurboHTTP.WebSocket.Transport.RawSocketWebSocketTransport.EnsureRegistered()` | With WebSockets. |
| `TurboHTTP.JSON.JsonModuleRegistration.EnsureRegistered()` | With OAuth, JSON in the `TurboHTTP.Testing` mocks, record/replay, `GetJsonCoroutine<T>` or WebSocket JSON messages. |
| `TurboHTTP.JSON.JsonSerializer.SetDefault(...)` | To serialize custom types. |

```csharp
#if UNITY_ANDROID || UNITY_EDITOR
using TurboHTTP.Unity.Mobile.Android;
#endif
using TurboHTTP.JSON;
using TurboHTTP.Transport;
using TurboHTTP.WebSocket.Transport;
using UnityEngine;

static class TurboHttpStartup
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void Register()
    {
        RawSocketTransport.EnsureRegistered();
#if UNITY_ANDROID || UNITY_EDITOR
        AndroidCleartextTrafficPolicy.EnsureRegistered();
#endif
        RawSocketWebSocketTransport.EnsureRegistered(); // only with WebSockets
        JsonModuleRegistration.EnsureRegistered();      // only when something above needs JSON
    }
}
```

- `JsonUtilitySerializer` is part of `TurboHTTP.Complete` and is not available with the define; the default serializer is the bundled LiteJson.
- The bootstrap's Editor hooks are gone too: Editor code that sends requests outside Play Mode makes the calls from an `[InitializeOnLoadMethod]` method.
- Observability, the Public Suffix List and BouncyCastle (when enabled) register from their own assemblies; the define does not change that.
- With Enter Play Mode without a domain reload, the default HTTP transport of the previous session stays in use.

## Scripting defines

| Define | Effect |
| --- | --- |
| `TURBOHTTP_BOUNCYCASTLE` | Compiles the bundled BouncyCastle TLS provider (needed for ALPN and HTTP/2 on Unity's runtime). Opt-in. |
| `TURBOHTTP_BACKGROUND_NETWORKING` | Enables the experimental background networking bridges (see [Unity](Unity.md), "Mobile networking"). |
| `TURBOHTTP_UNITASK` | Set automatically by the UniTask modules when UniTask is installed. |
| `TURBOHTTP_USE_SYSTEM_TEXT_JSON` | Opt-in `System.Text.Json` adapter: compiles the `TurboHTTP.JSON.SystemTextJson` assembly (`SystemTextJsonSerializer`) and adds the `WithJsonBody<T>(value, System.Text.Json.JsonSerializerOptions)` overload (the project must provide `System.Text.Json`). See [System.Text.Json adapter](#systemtextjson-adapter). |
| `TURBOHTTP_POOL_DIAGNOSTICS` | Adds allocation stack traces to `PooledBuffer<T>`'s `ObjectDisposedException` and makes a double `Dispose` throw `InvalidOperationException` (`DEBUG` alone enables neither). |
| `TURBOHTTP_VERBOSE_DIAGNOSTICS` | Logs the selected socket I/O mode to the diagnostic sink (success-path information, compiled out by default). |
| `TURBOHTTP_NO_PUBLIC_SUFFIX_LIST` | Leaves the bundled Public Suffix List (`TurboHTTP.PublicSuffix`, about 45 KB compressed) out of the build; the cookie jar then uses a small built-in list of common suffixes (see [Interceptors](Interceptors.md#redirect-adjacent-interceptors)). |
| `TURBOHTTP_NO_BOOTSTRAP` | Leaves the `TurboHTTP.Complete` assembly, and with it the startup registrations, out of the build; see [above](#leaving-turbohttpcomplete-out-turbohttp_no_bootstrap). |
| `TURBOHTTP_STBIMAGESHARP` | Enables nothing today: the StbImageSharp decoder is an unregistered placeholder (#1777). |
| `TURBOHTTP_NVORBIS` | Enables nothing today: the NVorbis decoder is an unregistered placeholder (#1778). |
| `TURBOHTTP_NLAYER` | Enables nothing today: the NLayer (MP3) decoder is an unregistered placeholder (#1779). |

Managed decoding is **WAV and AIFF only**. `StbImageSharpDecoder`, `NVorbisDecoder` and `NLayerMp3Decoder` are public placeholder types that always throw, are not registered, and reference no third-party library, so the last three defines enable nothing. PNG/JPEG, OGG and MP3 are decoded by Unity. To decode a format yourself, register an `IImageDecoder` or `IAudioDecoder` at startup, before the first decode (`DecoderRegistry.Initialize(b => b.AddImageDecoder(...))`, or `RegisterImageDecoder` / `RegisterAudioDecoder`); registration throws once the registry is sealed by the first decode, and `DecoderRegistry.Initialize` throws `InvalidOperationException` once the registry has bootstrapped, including the lazy bootstrap on the first managed decode or warmup: call it once at startup. A managed decoder is called on a thread-pool thread and must not use main-thread Unity APIs. It is used only when the options ask for it: set `TextureOptions.EnableThreadedDecode = true` or `AudioClipPipelineOptions.EnableThreadedDecode = true` (see [Unity](Unity.md), "Content handlers").

### System.Text.Json adapter

`LiteJsonSerializer` is the default and needs no setup. `System.Text.Json` is an opt-in adapter in its own assembly, `TurboHTTP.JSON.SystemTextJson` (it references `TurboHTTP.JSON`, is engine-free and ships `SystemTextJsonSerializer`). It compiles only when the project provides `System.Text.Json` and one of these holds:

- the UPM package `org.nuget.system.text.json` 8.0.0 or newer (for example from UnityNuGet) is installed, which sets the define for the assembly itself; or
- you add `System.Text.Json.dll` and its dependencies to the project and define `TURBOHTTP_USE_SYSTEM_TEXT_JSON` in Player Settings.

Nothing registers it. Install it at startup with `JsonSerializer.SetDefault(new SystemTextJsonSerializer(options))` (namespace `TurboHTTP.JSON.SystemTextJson`). On IL2CPP, pass options whose `TypeInfoResolver` is a source-generated `JsonSerializerContext` that covers every type you send or receive: without one, `System.Text.Json` uses reflection, which managed stripping can remove. Parse failures surface as `JsonSerializationException`, so `TryAsJson` returns false for them as with the other serializers.

## Reference tables

### Core

| Type | Members worth knowing |
| --- | --- |
| `HttpTransportFactory` | `Register`, `RegisterCapabilities`, `Capabilities` (`TransportCapabilities`: `None`, `Http2`), `Default`, `CreateWithBackend`, `CreateWithOptions`. The registered factories must produce TurboHTTP's own transports (1.0 supports no third-party transports). `Register`, `SetForTesting` and `Reset` dispose a default that the previous factory already created, so register before you send requests. A transport you pin with `SetForTesting` stays yours and is never disposed by the factory. A failed default creation is retried on the next `Default` read. `CreateWithOptions` throws `ArgumentNullException` for null options when `RawSocketTransport` is registered. |
| `IHttpHandler`, `IResponseBodySource` | The callback and the pull-based body contracts that TurboHTTP's transports and interceptors implement (third-party transports are not supported in 1.0, see [Supported transports](Transport.md#supported-transports)); `IResponseBodySource.GetTrailersAsync` returns response trailers. |
| `IHttpPlugin`, `PluginCapabilities` | `UHttpClient.RegisterPluginAsync`, `GetRegisteredPlugins`. Capabilities (flags): `ObserveRequests`, `ReadOnlyMonitoring`, `MutateRequests`, `MutateResponses`, `HandleErrors`, `Diagnostics`, `AllowRedispatch`. Lifecycle (`PluginLifecycleState`): `Initialized`, `Faulted`, `ShuttingDown`, `Disposed` (`Created` and `Initializing` are obsolete and never reported). `PluginContext.RegisterInterceptor` works only during `InitializeAsync` and throws `InvalidOperationException` afterwards; the overload `RegisterInterceptor(interceptor, InterceptorPlacement)` places the interceptor `Outermost` (outside `options.Interceptors`) or `Innermost` (inside them, the default) (see [API Reference](../APIReference.md#plugins)). `UHttpClientOptions.PluginShutdownTimeout` bounds shutdown. The capabilities guard against accidents and are not a security boundary; a plugin interceptor must pass on at least one of the handler, context or request it received when it calls `next`. |
| `ConnectionPoolOptions` (`options.ConnectionPool`) | `MaxConnectionsPerHost`, `ConnectionIdleTimeout`, `DnsTimeoutMs`, `ConnectTimeout`, `ReusedConnectionFirstByteTimeout`, `HappyEyeballs`, `SocketIoMode`. |
| `SocketIoMode` | `NetworkStream` (default, most compatible), `Saea` (lower allocation socket I/O: a pending read or write allocates nothing in the channel, measured on .NET and not yet on IL2CPP), `PollSelect`. With `Saea` and `PollSelect`, a connection you lease from `TcpConnectionPool` yourself supports only `ReadAsync` and `WriteAsync`: the synchronous `Read` and `Write` throw `NotSupportedException`. Covers HTTP only: a WebSocket connection uses `WebSocketConnectionOptions.SocketIoMode` ([WebSocket](WebSocket.md#socket-io-mode)). |
| `HappyEyeballsOptions` (`ConnectionPool.HappyEyeballs`) | `Enable`, `PreferIpv6`, `FamilyStaggerDelay`, `AttemptSpacingDelay`, `MaxConcurrentAttempts`. A `FamilyStaggerDelay` or `AttemptSpacingDelay` below 10 ms is applied as 10 ms (RFC 8305 recommends 100 ms to 2 s). |
| `StreamingOptions` (`options.Streaming`) | HTTP/1.1 only: `SmallBufferedRequestThresholdBytes` (a buffered body up to this size is sent with the head, and it also limits the first read of a streamed body, when ready without waiting, that is sent with the head), `DefaultStreamingReceiveBufferBytes` (the most bytes one read discards while an HTTP/1.1 body nobody consumes is drained; it allocates no buffer and is not a socket buffer), `BufferedDrainReuseThresholdBytes`, and the response limits `MaxHttp11FieldLineBytes` (default 64 KiB), `MaxHttp11HeaderBytes` (100 KiB), `MaxHttp11TrailerBytes` (64 KiB) and `MaxHttp11InterimResponses` (10). HTTP/2 only: `DefaultHttp2PerStreamReceiveBufferBytes`, `MaxConnectionBufferedBytes` and `Http2StallTimeoutSeconds`. Both protocols: `DefaultStreamingSendBufferBytes` (most bytes of a request body read and sent at a time; while it is not assigned, HTTP/2 uses 32 KiB and HTTP/1.1 256 KiB, 32 KiB over `SslStream`; see [Transport](Transport.md#upload-write-size)), `StreamingResponseIdleTimeoutMs` (per-read idle bound for streamed bodies, off by default), `ExpectContinueTimeoutMs`, `AutoExpectContinueThresholdBytes`. Assigning any property, even to its default value, makes the client build its own transport. |
| `Http2Options` (`options.Http2`) | `Enabled` (default `true`; see [Transport](Transport.md#http2)), `MaxConcurrentStreams`, `MaxResponseBodySize`, `InitialWindowSize` (default 1 MiB), `MaxFrameSize`, `MaxHeaderListSize`, `MaxDecodedHeaderBytes`, `PingInterval`, `PingTimeout`, `EnableHttp2ThroughConnectTunnels`, `MaxConnectionsPerOrigin`, `ReuseProbeIdleThreshold`, `EnablePush` (default `false`). `InitialWindowSize` accepts 1 to 2^31-1 (2147483647); see [Transport](Transport.md#http2) for the header-block limits. |
| `ProxyRequestBuilderExtensions` | `request.WithProxy(ProxySettings)` overrides the client proxy for one request; `request.WithoutProxy()` sends it directly. |
| `UHttpRequest` | `WithRequestTrailers(declaredNames, provider)` sends request trailers (sent chunked on HTTP/1.1); `WithExpectContinue(bool)` sends `Expect: 100-continue`; the automatic `Expect: 100-continue` that the transport adds for large bodies (`AutoExpectContinueThresholdBytes`) is not on `context.Request`, so an interceptor does not see it. Responses expose `UHttpResponse.Trailers`. |

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
options.ConnectionPool.SocketIoMode = SocketIoMode.Saea;
options.Http2.PingInterval = TimeSpan.FromSeconds(20);
options.ConnectionPool.HappyEyeballs.PreferIpv6 = false;
```

### WebSocket

| Type | Members worth knowing |
| --- | --- |
| `WebSocketConnectionOptions` | `SubProtocols`, `CustomHeaders`, `PingInterval` (default 25 s), `IdleTimeout` (zero disables), `EnableHealthMonitoring` and `QualityBands` (see [Connection quality](WebSocket.md)), `DeliverPooledMessages` (default `false`), `EnableMetrics` (default `true`), `MetricsUpdateMessageInterval`, `MetricsUpdateInterval`. `CloseHandshakeTimeout`, `HandshakeTimeout`, `PingInterval`, `PongTimeout` and `ConnectTimeout` accept at most `int.MaxValue` milliseconds (about 24.8 days), as does the `maxDelay` of `WebSocketReconnectPolicy`. |
| `WebSocketClient`, `ResilientWebSocketClient` | `SubProtocol` (negotiated), `Metrics` (`WebSocketMetrics`), `OnMetricsUpdated`. With `EnableMetrics = false`, `Metrics` returns `default` and `OnMetricsUpdated` is never raised. |
| `WebSocketHealthMonitor` | `OnQualityChanged` (`ConnectionQuality`), `GetSnapshot()` (`WebSocketHealthSnapshot`). |
| `JsonWebSocketSerializer<T>` | An `IWebSocketMessageSerializer<T>` over the JSON module; `T` is a `[Serializable]` class with public fields unless you register another serializer. `new JsonWebSocketSerializer<T>(serialize, deserialize)` uses your own `Func<T, string>` and `Func<string, T>` instead of the registered one, for example to give the socket protocol its own JSON settings; no JSON serializer needs to be registered then. |
| `UnityWebSocketClient` | A `MonoBehaviour` with `Connect`/`ConnectAsync`, `Disconnect`/`DisconnectAsync`, `Send`/`SendAsync`, `IsConnected`, `ConnectionState`, `AllowCleartext` and UnityEvents (`OnConnectedEvent`, `OnMessageReceivedEvent`, `OnBinaryReceivedEvent`, `OnDisconnectedEvent`, `OnErrorEvent`). |

The Phase 18a features in this table (`Metrics`, `WebSocketHealthMonitor`, `JsonWebSocketSerializer<T>`) are experimental, like extensions and permessage-deflate (`WithCompression`), `ReceiveAllAsync` and HTTP CONNECT proxy tunneling (`WebSocketProxySettings`): they are verified in the Editor on Mono only, not yet on IL2CPP devices (#104, #99). See [WebSocket](WebSocket.md) for usage.

### Unity and observability

| Type | Members worth knowing |
| --- | --- |
| `DecoderRegistry` | `Initialize`, `BootstrapDefaults`, `RegisterImageDecoder`, `RegisterAudioDecoder`, `GetRoutingPolicy` (`DecoderRoutingPolicy`: `EnableManagedImageDecode`, `EnableManagedAudioDecode`, `MaxImageDecodeConcurrency`, `MaxAudioDecodeConcurrency`; set the limits with the builder's `SetMaxImageDecodeConcurrency` and `SetMaxAudioDecodeConcurrency`, which bound the managed decodes inside the decode scheduler or audio limiter slot), custom decoders resolve before the built-in ones, `TryResolveImageDecoder`, `TryResolveAudioDecoder`, `WarmupImageDecodersAsync`, `WarmupAudioDecodersAsync`. |
| `MonitorCaptureStore` | Capture settings, history and byte budget of its own for `new MonitorInterceptor(store)`: `CaptureEnabled`, `RedactionPolicy`, `HeaderValueTransform`, `DiagnosticLogger`, `MaxCaptureSizeBytes`, `MaxTotalCaptureBytes`, `HistoryCapacity`, `GetHistorySnapshot`, `OnRequestCaptured`, `ClearHistory`. |
| `RedactionPolicy` | `Default`, `None`, `DefaultSensitiveHeaderNames`, `WithSensitiveHeaders`, `WithoutSensitiveHeaders`, `WithQueryValueRedaction`, `IsSensitiveHeader`, `RedactHeaderValue`, `RedactUrl`. `LoggingInterceptor` and `MonitorInterceptor` take one. |

## HTTP Monitor

The Editor-only monitor shows requests sent by clients created in Play Mode, including clients built on a thread-pool thread. Open it from **Window > TurboHTTP > HTTP Monitor**. It needs no scripting define. A client configured with only its own `MonitorCaptureStore` does not appear in the window ([Interceptors](Interceptors.md#auth-logging-and-metrics)). Create your `UHttpClient` in `Awake` or `Start` (see [Troubleshooting](../Troubleshooting.md)).

Settings live under **Edit > Preferences > TurboHTTP**:

| Setting | Meaning |
| --- | --- |
| Enable HTTP Monitor | Turns capture on or off. Every client built in Play Mode carries the monitor interceptor, which checks this setting per request, so changing it applies to existing clients at once. |
| History Capacity | Number of requests kept. |
| Max Capture Size (MB) | Per-body capture cap. |
| Binary Preview (KB) | Size of the preview shown for binary bodies. |
| Total Capture Budget (MB) | Memory budget across all captured bodies. |
| Redact Captured Secrets | Masks sensitive headers, query values and sensitive JSON, form and `multipart/form-data` fields in what the monitor stores. |
| Capture While Monitor Closed | Keeps recording when the window is closed. |
| Mask Confidential Headers (Default) | Masks header values in the window even when redaction is off; exports are always masked. |
| Include Bodies In Export | Writes bodies into JSON exports. Sensitive JSON, form and multipart form fields are redacted as described below and other body text is written as captured, so this is off by default. |

**What is redacted.** A header is sensitive when its name is on `RedactionPolicy.DefaultSensitiveHeaderNames` or contains `auth`, `token`, `secret`, `session`, `signature` or `password`, or ends in `-key` (case-insensitive); `WithoutSensitiveHeaders` opts a name out (see [Interceptors](Interceptors.md#auth-logging-and-metrics)). Exports always apply the default names and the pattern, even when the active policy drops them. Redacted URLs drop the fragment, and a query component without a key is shown as `[REDACTED]`. In a captured or exported `multipart/form-data` body, the parts whose form-field name is sensitive are redacted; a multipart body that is malformed or truncated (so its parts cannot be told apart) is shown as `[REDACTED]` as a whole. Sensitive fields of JSON and `application/x-www-form-urlencoded` bodies are redacted the same way at capture while the policy is enabled, and always in exports; an unparseable JSON or form body becomes `[REDACTED]`. A body without a media type (no `Content-Type`, or one that names none) is treated as JSON when it starts like a JSON object or array, and as a form when it looks like one and has a sensitive field. Content codings are not decoded: a body without a media type that is still content-coded (a `Content-Encoding` other than `identity`) is kept only as `[REDACTED]`, whatever it holds, an image too, and so is a coded JSON, form or `multipart/form-data` body. Other bodies (text, other multipart types) are stored as received, coded or not.

The details panel shows at most 16,000 characters per text (6,000 per body on the Raw tab). **Copy full body** and **Copy full text** copy everything captured, redacted like an export.

## Request timelines

Every request has a `RequestContext.Timeline` (a list of `TimelineEvent`: `Name`, `Timestamp` relative to request start, optional `Data`). Interceptors can read it and add events with `context.RecordEvent`. The HTTP Monitor shows a snapshot of it (`HttpMonitorTimelineEvent`). Events recorded by the library:

| Source | Events |
| --- | --- |
| Client | `RequestStart`, `RequestComplete`, `RequestFailed`, `RequestCancelled` |
| Transport | `TransportStart`, `TransportConnecting`, `TransportSending`, `TransportReceiving`, `TransportComplete`; HTTP/2 and proxy paths also `TransportH2Reuse`, `TransportH2AwaitDial`, `TransportH2Init`, `TransportH2AwaitSettingsAck`, `TransportH2RequestSent`, `TransportProxyConnecting`, `TransportProxyH2Reuse`, `TransportProxyH2AwaitDial`, `TransportProxyAuthRetry`, `TransportRetryStale`, `TransportH2DialFallback`, `TransportH2ExtraDialFallback`, `TransportExpectContinueBodySendFailed`, `TransportRequestTrailerOmitted` (request trailer names left out of the `Trailer` header), `TransportExpectationFailedRetry`, `TransportProxyConnect`, `TransportProxyConnectTunnelEstablished`, `TransportProxyConnectAuthReconnect`, `TransportProxyAuthChallenge`, `TransportProxyH1Dispatch`, `TransportProxyH2Init` |
| Cache | `CacheHit`, `CacheMiss`, `CacheRevalidate`, `CacheRevalidateModified`, `CacheRevalidateNotModified`, `CacheRevalidateKept`, `CacheRevalidateValidatorMismatch`, `CacheInvalidated` |
| Redirects and cookies | `CookieAttached`, `CookieStored`, `Redirect` |
| Retry | `RetryAttempt` (from the second attempt on; for a request that needs no retry there is no such event and `context.GetState<int>("RetryAttempt")` returns 0), `RetryScheduled`, `RetryAfterExceedsMaxDelay`, `RetrySucceeded`, `RetryExhausted` |
| Rate limit | `ConcurrencyAcquire`, `ConcurrencyAcquired`, `ConcurrencyReleased`, `RateLimitAcquired`, `RateLimitWaited` (`waitedMs`), `RateLimitRejected` (`retryAfterMs`, absent when no token will ever come) |
| Unity mobile | `adaptive.applied`; with background networking `mobile.bg.acquire.start`, `mobile.bg.acquire.success`, `mobile.bg.expired`, `mobile.bg.deferred.enqueued`, `mobile.bg.release` |

`RetrySucceeded` (a retried attempt got a response whose status is not in `RetryableStatusCodes`, for example a 200 or a 404) and `RetryAfterExceedsMaxDelay` are recorded when the dispatch ends: before a buffered response is returned, but possibly after a streamed one is. `RetrySucceeded` is not recorded when the body of a buffered response fails while it is read. `RetryExhausted` (the last allowed attempt ended with a retryable error or a status in `RetryableStatusCodes`) is recorded before that attempt's error or response reaches the caller.

`CacheRevalidateKept`: the answer to a validation request was outside 2xx, 404 and 410, so it is forwarded to the caller and the stored entry is kept. `CacheRevalidateValidatorMismatch`: a 304 whose `ETag` does not match the stored entry drops the entry and refetches unconditionally.

There are no separate DNS, TLS handshake or time-to-first-byte events. `UHttpResponse.ElapsedTime` is the only total duration it exposes.
