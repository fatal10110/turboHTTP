# Unity Module

The `TurboHTTP.Unity` module integrates TurboHTTP's background networking with the Unity Engine: main-thread dispatch, texture, sprite and audio decoding, coroutines, file downloads to Unity paths, and mobile networking policies.

## MainThreadDispatcher

All network I/O in TurboHTTP runs on background thread pool threads, so a continuation after `await` may not run on the main thread, and Unity objects (like a `Texture2D`) cannot be created there. TurboHTTP handles this for its own Unity helpers; dispatch manually for everything else:

<!-- snippet: with GameObject myGameObject = null; -->
```csharp
using TurboHTTP.Unity;

MainThreadDispatcher.Enqueue(() => myGameObject.SetActive(true));
```

`Enqueue` always queues the work and runs it on a later frame, also when you call it from the main thread. It never runs inline, and the work is dropped silently after the application quits or Play Mode exits. In the Editor outside Play Mode nothing drains the dispatcher, so the work runs on a later editor tick (`EditorApplication.delayCall`). A work item that throws is logged. To run work in order behind what is already queued, from any thread, use `await MainThreadDispatcher.ExecuteInOrderAsync(action)`: unlike `ExecuteAsync`, a main-thread caller is not run inline but queued behind earlier work. The `Execute*Async` methods throw only for argument errors (for example a null action); every other failure, such as a full queue or an exception thrown by the work, is reported through the returned task.

The dispatcher is created on first use, not at startup. The first use can come from a worker thread through `Enqueue` or an `Execute*Async` method. `MainThreadDispatcher.Instance` must be read on the main thread the first time (before the dispatcher exists it throws `InvalidOperationException` on a worker thread). A worker's first use reaches the main thread through Unity's `SynchronizationContext`: if your game replaces that context after the first scene has loaded and the first use would start on a worker thread, read `Instance` at startup on the main thread, or the work stays queued until the main thread uses the dispatcher.

Settings you pass to `MainThreadDispatcher.Configure` belong to the Play session that set them: with Enter Play Mode set to skip the domain reload they are reset when the next session starts, so configure the dispatcher again at startup.

## Content handlers

Extension methods on `UHttpClient` download and decode common Unity asset types. The download runs on background threads and the Unity object is created on the main thread.

Managed decoding supports **WAV and AIFF only**. PNG/JPEG images and OGG and MP3 audio are decoded by Unity's own decoders unless you register a custom decoder for them. A managed decode runs on a thread-pool thread, and the Unity object is then created on the main thread. It is used only when the options ask for it: `AudioClipPipelineOptions.EnableThreadedDecode` for audio, `TextureOptions.EnableThreadedDecode` for images. The `ThreadedDecodeMinBytes` option (and, for textures, `ThreadedDecodeMinPixels`) keeps small payloads on Unity's path. There is no built-in managed image decoder: without a custom one, an image is decoded on the main thread. A custom MP3 or OGG decoder is used only with `MaxDecodedSamples = null` (see "Audio clips").

A custom `IImageDecoder` or `IAudioDecoder` is called on a thread-pool thread and must not use main-thread Unity APIs. Register it at startup, before the first decode (`DecoderRegistry.Initialize(b => b.AddImageDecoder(...))` or `RegisterImageDecoder` / `RegisterAudioDecoder`; `Initialize` throws `InvalidOperationException` once the registry has bootstrapped, which includes the lazy bootstrap on the first managed decode or warmup, so call it once at startup). Custom decoders resolve before the built-in ones. The StbImageSharp, NVorbis and NLayer classes are placeholders that are not registered, and their defines enable nothing (#1777, #1778, #1779). See [Modules and manual registration](ModulesAndRegistration.md).

### Textures and sprites

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Unity;

Texture2D tex = await client.GetTextureAsync("https://example.com/image.png");
Sprite sprite = await client.GetSpriteAsync("https://example.com/image.png");
```

`GetTextureAsync` and `GetSpriteAsync` reject invalid `TextureOptions` and a `pixelsPerUnit` that is zero, negative or NaN with `ArgumentOutOfRangeException` before any request is sent. Creating the `Texture2D` or the `AudioClip` on the main thread is not subject to the main-thread user-lane backpressure policy (it runs on the dispatcher's control lane, bounded by the decode scheduler and the audio decode limiter), so a full user queue does not drop a finished download. `GetSpriteAsync` creates its sprite the same way: on the control lane, inside the decode scheduler slot.

`TextureOptions` bounds the work so a hostile image cannot exhaust memory: `MaxBodyBytes` defaults to 64 MiB (`MaxSourceBytes` is an obsolete alias of the same limit: both read and write one value, so use `MaxBodyBytes`) and `MaxPixels` to 4096 x 4096. The pixel limit is checked against the PNG or JPEG header before decoding; while it is set, an image whose header dimensions cannot be read is rejected with `InvalidOperationException`. That includes formats other than PNG and JPEG handled by a custom `IImageDecoder` registered through `DecoderRegistry.RegisterImageDecoder`: such a decoder needs `MaxPixels = null` (keep `MaxBodyBytes` set, and bound the decoded size inside the decoder). Set either limit to `null` to remove it. Concurrent decodes are bounded by `TextureDecodeScheduler`: configure it once at startup with `TextureDecodeScheduler.Shared.Configure(new TextureDecodeSchedulerOptions { MaxConcurrentDecodes = ..., MaxQueuedDecodes = ... })`. `TextureOptions.MaxConcurrentDecodes` and `MaxQueuedDecodes` are obsolete: a per-request value only seeds the shared scheduler while it still has its defaults, and a different value on a later request is not applied (a warning says so). A custom `IImageDecoder` or `IAudioDecoder` registered through `DecoderRegistry` resolves before the built-in decoders, so it can replace a default one; if its `CanDecode` declines, the built-in decoder is tried next. To decode a response you already have, use `response.AsTexture2D()`, and `texture.AsSprite()` for a sprite.

### Audio clips

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Unity;

AudioClip clip = await client.GetAudioClipAsync("https://example.com/sound.mp3", AudioClipType.MP3);
```

`AudioClipType` is `WAV`, `MP3`, `OGG` or `AIFF`. Tune decoding and temp-file behavior with `AudioClipHandler.Configure(new AudioClipPipelineOptions { ... })`: it is the entry point for all audio settings. `AudioClipHandler.GetOptions()` returns a copy of the options in use, with the temp-file values as they are now, also after a direct `UnityTempFileManager.Shared.Configure`. Two bounds are on by default, and both reject with `InvalidOperationException` before a temp file is written:

- `MaxSourceBytes` (64 MiB) limits the encoded payload.
- `MaxDecodedSamples` (32 Mi samples, frames x channels) limits what is decoded into memory. A WAV or AIFF clip that is not streamed is checked against the sample count its header declares. MP3 and OGG declare no reliable decoded size, so while the limit is set they are never decoded to PCM up front: clips at or above `StreamingThresholdBytes` stream as before (a streamed clip keeps its temp file until it is destroyed), and smaller ones load compressed in memory, bounded by `MaxSourceBytes`, and release their temp file once loaded.

Set either one to `null` to remove it; `MaxDecodedSamples = null` restores full PCM decoding of compressed clips below `StreamingThresholdBytes`.

`AsAudioClipAsync` reads the response body until it completes, so do not dispose the response before then (`GetAudioClipAsync` handles this itself).

Managed WAV decoding yields samples in [-1, 1]: values beyond full scale are clamped, and NaN or infinite samples of a 32-bit float file decode as silence.

Temporary audio files live in `Application.temporaryCachePath/TurboHTTP/audio/session-<id>/` on every platform except Android players, one folder per session. On Android they live in the app-internal cache, `Context.getCacheDir()/TurboHTTP/audio/session-<id>/`, because Unity maps `temporaryCachePath` to the external app cache, which other apps that hold storage permissions can read and write on Android 10 (API 29) and lower. If the internal directory cannot be resolved, TurboHTTP logs a warning and falls back to `temporaryCachePath`. Old session folders are swept once, starting with the first audio use, not at startup. The sweep runs on a background thread, so it can still be deleting files after that first use. It removes only sessions whose owner process has exited, so a second running instance keeps its files.

### Downloads to Unity paths

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Unity;

string path = await client.DownloadToPersistentDataAsync("https://example.com/pack.zip", "packs/pack.zip");
string cached = await client.DownloadToTempCacheAsync("https://example.com/pack.zip", "pack.zip");
```

The relative path is validated: it cannot leave `Application.persistentDataPath` or the temp cache. It must name a file inside that folder: `ArgumentException` is thrown when the path is the folder itself (`"."`) or ends in a directory separator, as well as for an absolute path or a `..` segment.

How the file is written:

- **Streaming.** The body is streamed to a temporary file next to the destination through a fixed 32 KB buffer. A large asset pack is never held in memory, and `MaxBufferedResponseBodySize` (100 MB by default) does not apply. The temporary file is then promoted to the destination: an atomic replace where the platform supports it. Where it does not, the fallback keeps the previous file, renamed to `<name>.bak-<id>` until the new file is in place, and restores it if the move fails. Stale `<name>.tmp-*` siblings of an earlier interrupted write are removed on the next write to that path.
- **Integrity.** Set `ExpectedSha256Hex` in `UnityAtomicWriteOptions` to verify the SHA-256 while streaming. A mismatch throws `UHttpChecksumException` (a `UHttpException` with `UHttpErrorType.Unknown`). It is the base of `FileDownloader`'s `ChecksumMismatchException`, so catching it handles both. For a custom check of a large file, set `IntegrityStreamValidator` (`Func<Stream, CancellationToken, Task<bool>>`): it reads the complete temporary file, read-only, before the file is published, after the SHA-256 check and before `IntegrityValidator`. Return `false` to reject the file. It can run on a thread-pool thread, so do not use the Unity API in it. A custom `IntegrityValidator` receives the whole payload, so the downloaded file is read back into memory to call it. That read is bounded by `MaxBufferedResponseBodySize`; prefer `ExpectedSha256Hex` or `IntegrityStreamValidator` for large files. Integrity is verified before the file is published, so a rejected payload never reaches the destination.
- **Failures.** On a non-2xx status nothing is written. On a checksum mismatch, a failure or a cancellation, the temporary file is deleted and an existing destination is left untouched. The client's request timeout (`DefaultTimeout` or the per-request timeout) ends when the response headers arrive and does not bound the body stream; pass a `CancellationToken` with a deadline (for example `CancellationTokenSource.CancelAfter`) to bound a long or stalled download.
- **Threads.** The helpers can be awaited from any thread: the Unity data paths are read on the main thread at startup (`BeforeSceneLoad`) and cached. Called off the main thread before that (or in Edit Mode before any main-thread call), the returned task fails with `InvalidOperationException`; an invalid relative path still throws `ArgumentException` at the call.
- **No resume.** An interrupted download starts over. For resumable downloads of large files use `FileDownloader` from the Files module. It resumes from a `.part` file when the server sends a strong validator.

### AssetBundles

TurboHTTP does not load AssetBundles. Download the bundle with `DownloadToPersistentDataAsync`, which streams to disk (or `FileDownloader` when you need resume) and load it from disk with `AssetBundle.LoadFromFileAsync`. A dedicated AssetBundle handler is tracked in #122.

## Coroutine integration

If you prefer coroutines over `async`/`await`, `SendCoroutine` and `GetJsonCoroutine<T>` wrap a request and deliver the result on the main thread through callbacks. `GetJsonCoroutine<T>` uses the registered JSON serializer ([JSON serializers](../APIReference.md#json-serializers)).

<!-- snippet: with UHttpClient client = null; -->
```csharp
using System.Collections;
using TurboHTTP.Unity;

IEnumerator LoadData()
{
    yield return client.Get("https://api.example.com/data").SendCoroutine(
        onSuccess: response =>
        {
            Debug.Log($"Loaded: {response.StatusCode}");
            response.Dispose();
        },
        onError: ex => Debug.LogError(ex.Message));
}
```

The callback owns the response and disposes it. A response the callback never receives (callbacks suppressed, no `onSuccess`, coroutine disposed) is disposed for you. Pass `callbackOwner` to cancel the request when that object is destroyed, and add `cancelOnOwnerInactive: true` to cancel it when its GameObject is deactivated.

Unity never disposes a coroutine it stops, so the wrapper cannot see `StopCoroutine` or `StopAllCoroutines` by itself. The returned enumerator implements `IDisposable`: when you stop the coroutine yourself, dispose it as well. That cancels the request and disposes a response that was not delivered.

<!-- snippet: with UHttpClient client = null; -->
<!-- snippet: with MonoBehaviour host = null; -->
```csharp
using System;
using TurboHTTP.Unity;

var request = client.Get("https://api.example.com/data").SendCoroutine(
    onSuccess: response => response.Dispose(),
    callbackOwner: host);
host.StartCoroutine(request);

// Later, to cancel it:
host.StopCoroutine(request);
(request as IDisposable)?.Dispose();
```

## Mobile networking

`options.UseAdaptiveNetworking(new AdaptivePolicy { Enable = true, ... })` adds an interceptor that adapts request timeouts from the measured network quality (timeouts only). It touches only requests without an explicit timeout: their `DefaultTimeout` is multiplied by 0.8 (Excellent), 1 (Good), 1.5 (Fair) or 2 (Poor). The bounds are relative to that timeout: `MinTimeout` (default 2 s) limits how far Excellent shortens it but never lengthens it, and `MaxTimeout` caps how far Fair and Poor lengthen it but never shortens it (default: no fixed cap, so at most twice `DefaultTimeout`). An infinite (`Timeout.InfiniteTimeSpan`) or non-positive timeout is left unchanged. The adapted value applies to the send without changing the request: interceptors behind the adaptive one, and `response.Request`, see the caller's `Timeout`, and an interceptor that sets a timeout itself (`CreateDerived(timeout)`, `WithTimeout`) replaces the adapted one. Network quality counts only timeouts and transport failures against the network, as proportions over the last 64 requests with one isolated failure tolerated; a 4xx or 5xx response is a normal response. `options.UseBackgroundNetworking(new BackgroundNetworkingPolicy { Enable = true })` extends a request's lifetime with the platform background-execution grace period when the app is paused on iOS and Android. A request that is safe to send again, expires and fits the bounded in-memory queue (`MaxQueuedRequests`, default 256) is copied into it and fails with `BackgroundRequestQueuedException`; any other request the expiry ended (for example not replayable, queue full, or `QueueOnAppPause` off) fails with a `UHttpException` of type `Cancelled` whose inner exception is the cancellation, so `SendCoroutine` reports it to `onError`; cancelling through your own token still throws `OperationCanceledException`; the library does not replay that queue by itself: handle `RequestQueued`, drain it with `TryDequeueReplayable`, call `CompleteReplay` after each replay, and dispose the interceptor (see PlatformNotes, "Replaying queued requests"). Only idempotent requests (GET, HEAD, PUT, DELETE, OPTIONS) are queued by default, because the expired original may already have reached the server. A POST or PATCH is queued only when you mark it with `request.WithNonIdempotentBackgroundReplay()`, and you must make the server side safe for a repeat, for example with an idempotency key. A request dequeued for replay reports `request.BackgroundReplayMayHaveReachedServer()`, which is always `true` today. A request whose body cannot be read twice (a stream body) is never queued and is counted in `Dropped`; `BackgroundNetworkingPolicy.RequireReplayableBodyForQueue` is obsolete: it has no effect, so remove the assignment. `BackgroundNetworkingPolicy.GracePeriodBeforeQueue` (default 2 s) queues a request a little before the platform expires its background scope: once the remaining background budget is above zero and below the grace period, every running request that can be queued is cancelled and queued as an expired one (counted in `Expired`, and the interceptor records the `mobile.bg.grace` event). The budget is read on the thread pool at the start and then every half grace period, clamped to between 100 ms and 1 s. It applies only with `QueueOnAppPause` and only to requests that can be queued; any other request keeps running until the platform expires its scope. Zero or a negative value turns it off, and an unknown budget (what the iOS and Android bridges report in the foreground) or a failed read never triggers it. A request whose scope the platform expired is queued, if it is replayable, whatever budget a later read reports. Background networking is experimental and needs the `TURBOHTTP_BACKGROUND_NETWORKING` define; see PlatformNotes.

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Unity.Mobile;

options.UseAdaptiveNetworking(new AdaptivePolicy
{
    Enable = true,
    MinTimeout = TimeSpan.FromSeconds(2),
    MaxTimeout = TimeSpan.FromSeconds(30)
});
```

## CreateUnityClient

`UnityExtensions.CreateUnityClient(configure)` creates a client with Unity-friendly defaults (a `User-Agent` header) and lets you adjust the options.
