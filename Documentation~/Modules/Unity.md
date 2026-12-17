# Unity Module

The `TurboHTTP.Unity` module integrates TurboHTTP's background networking with the Unity Engine: main-thread dispatch, texture, sprite and audio decoding, coroutines, file downloads to Unity paths, and mobile networking policies.

## MainThreadDispatcher

All network I/O in TurboHTTP runs on background thread pool threads, so a continuation after `await` may not run on the main thread, and Unity objects (like a `Texture2D`) cannot be created there. TurboHTTP handles this for its own Unity helpers; dispatch manually for everything else:

<!-- snippet: with GameObject myGameObject = null; -->
```csharp
using TurboHTTP.Unity;

MainThreadDispatcher.Enqueue(() => myGameObject.SetActive(true));
```

## Content handlers

Extension methods on `UHttpClient` download and decode common Unity asset types. The download runs on background threads and the Unity object is created on the main thread; pixel decoding currently runs on the main thread: `TextureOptions.EnableThreadedDecode` falls back to it with a warning until the managed decoders (StbImageSharp, NVorbis, NLayer; defines `TURBOHTTP_STBIMAGESHARP`, `TURBOHTTP_NVORBIS`, `TURBOHTTP_NLAYER`) are implemented (#158). To decode off the main thread now, register your own `IImageDecoder` at startup, before the first decode (`DecoderRegistry.Initialize(b => b.AddImageDecoder(...))` or `RegisterImageDecoder`; it throws once the registry is sealed), and set `TextureOptions.EnableThreadedDecode = true`. See [Modules and manual registration](ModulesAndRegistration.md).

### Textures and sprites

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Unity;

Texture2D tex = await client.GetTextureAsync("https://example.com/image.png");
Sprite sprite = await client.GetSpriteAsync("https://example.com/image.png");
```

`GetTextureAsync` and `GetSpriteAsync` reject invalid `TextureOptions` and a `pixelsPerUnit` that is zero, negative or NaN with `ArgumentOutOfRangeException` before any request is sent. Creating the `Texture2D` or the `AudioClip` on the main thread is not subject to the main-thread user-lane backpressure policy (it runs on the dispatcher's control lane, bounded by the decode scheduler and the audio decode limiter), so a full user queue does not drop a finished download.

`TextureOptions` bounds the work so a hostile image cannot exhaust memory: `MaxSourceBytes` (alias `MaxBodyBytes`) defaults to 64 MiB and `MaxPixels` to 4096 x 4096. The pixel limit is checked against the PNG or JPEG header before decoding; while it is set, an image whose header dimensions cannot be read is rejected with `InvalidOperationException`. That includes formats other than PNG and JPEG handled by a custom `IImageDecoder` registered through `DecoderRegistry.RegisterImageDecoder`: such a decoder needs `MaxPixels = null` (keep `MaxSourceBytes` set, and bound the decoded size inside the decoder). Set either limit to `null` to remove it. Concurrent decodes are bounded by `TextureDecodeScheduler`. To decode a response you already have, use `response.AsTexture2D()`, and `texture.AsSprite()` for a sprite.

### Audio clips

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Unity;

AudioClip clip = await client.GetAudioClipAsync("https://example.com/sound.mp3", AudioClipType.MP3);
```

`AudioClipType` is `WAV`, `MP3`, `OGG` or `AIFF`. Tune decoding and temp-file behavior with `AudioClipHandler.Configure(new AudioClipPipelineOptions { ... })`. Two bounds are on by default, and both reject with `InvalidOperationException` before a temp file is written:

- `MaxSourceBytes` (64 MiB) limits the encoded payload.
- `MaxDecodedSamples` (32 Mi samples, frames x channels) limits what is decoded into memory. A WAV or AIFF clip that is not streamed is checked against the sample count its header declares. MP3 and OGG declare no reliable decoded size, so while the limit is set they are never decoded to PCM up front: clips at or above `StreamingThresholdBytes` stream as before (a streamed clip keeps its temp file until it is destroyed), and smaller ones load compressed in memory, bounded by `MaxSourceBytes`, and release their temp file once loaded.

Set either one to `null` to remove it; `MaxDecodedSamples = null` restores full PCM decoding of compressed clips below `StreamingThresholdBytes`.

### Downloads to Unity paths

<!-- snippet: with UHttpClient client = null; -->
```csharp
using TurboHTTP.Unity;

string path = await client.DownloadToPersistentDataAsync("https://example.com/pack.zip", "packs/pack.zip");
string cached = await client.DownloadToTempCacheAsync("https://example.com/pack.zip", "pack.zip");
```

The relative path is validated: it cannot leave `Application.persistentDataPath` or the temp cache. It must name a file inside that folder: `ArgumentException` is thrown when the path is the folder itself (`"."`) or ends in a directory separator, as well as for an absolute path or a `..` segment.

How the file is written:

- **Streaming.** The body is streamed to a temporary file next to the destination through a fixed 32 KB buffer. A large asset pack is never held in memory, and `MaxBufferedResponseBodySize` (100 MB by default) does not apply. The temporary file is then promoted to the destination atomically.
- **Integrity.** Set `ExpectedSha256Hex` in `UnityAtomicWriteOptions` to verify the SHA-256 while streaming. A mismatch throws `UHttpException` with `UHttpErrorType.Unknown`. That is the same base type and error type as `FileDownloader`'s `ChecksumMismatchException`, so catch `UHttpException` to handle both. A custom `IntegrityValidator` receives the whole payload, so the downloaded file is read back into memory to call it. That read is bounded by `MaxBufferedResponseBodySize`; prefer `ExpectedSha256Hex` for large files.
- **Failures.** On a non-2xx status nothing is written. On a checksum mismatch, a failure or a cancellation, the temporary file is deleted and an existing destination is left untouched. The client's request timeout (`DefaultTimeout` or the per-request timeout) ends when the response headers arrive and does not bound the body stream; pass a `CancellationToken` with a deadline (for example `CancellationTokenSource.CancelAfter`) to bound a long or stalled download.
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

`options.UseAdaptiveNetworking(new AdaptivePolicy { Enable = true, ... })` adds an interceptor that adapts request timeouts from the measured network quality (timeouts only). It touches only requests without an explicit timeout: their `DefaultTimeout` is multiplied by 0.8 (Excellent), 1 (Good), 1.5 (Fair) or 2 (Poor). The bounds are relative to that timeout: `MinTimeout` (default 2 s) limits how far Excellent shortens it but never lengthens it, and `MaxTimeout` caps how far Fair and Poor lengthen it but never shortens it (default: no fixed cap, so at most twice `DefaultTimeout`). An infinite (`Timeout.InfiniteTimeSpan`) or non-positive timeout is left unchanged. Network quality counts only timeouts and transport failures against the network, as proportions over the last 64 requests with one isolated failure tolerated; a 4xx or 5xx response is a normal response. `options.UseBackgroundNetworking(new BackgroundNetworkingPolicy { Enable = true })` extends a request's lifetime with the platform background-execution grace period when the app is paused on iOS and Android. A replayable request that expires and fits the bounded in-memory queue (`MaxQueuedRequests`, default 256) is copied into it and fails with `BackgroundRequestQueuedException`; any other request the expiry ended (for example not replayable, queue full, or `QueueOnAppPause` off) fails with a `UHttpException` of type `Cancelled` whose inner exception is the cancellation, so `SendCoroutine` reports it to `onError`; cancelling through your own token still throws `OperationCanceledException`; the library does not replay that queue by itself: handle `RequestQueued`, drain it with `TryDequeueReplayable`, call `CompleteReplay` after each replay, and dispose the interceptor (see PlatformNotes, "Replaying queued requests"). Background networking is experimental and needs the `TURBOHTTP_BACKGROUND_NETWORKING` define; see PlatformNotes.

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
