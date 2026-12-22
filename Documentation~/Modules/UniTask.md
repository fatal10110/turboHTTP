# UniTask Module

TurboHTTP's async methods return `ValueTask`/`Task`. If you use [UniTask](https://github.com/Cysharp/UniTask), two optional assemblies add adapters: `TurboHTTP.UniTask` for HTTP (references only `TurboHTTP.Core`) and `TurboHTTP.UniTask.WebSocket` for the WebSocket client.

## Enabling UniTask support

Both assemblies compile only when `TURBOHTTP_UNITASK` is defined. Installing UniTask as the `com.cysharp.unitask` package (2.0.0 or newer) defines it automatically. A UniTask copied into `Assets/` or imported from a `.unitypackage` does not: add `TURBOHTTP_UNITASK` to **Project Settings > Player > Scripting Define Symbols** yourself (UniTask's assembly must be named `UniTask`, as it is in the official releases). Both assemblies are auto-referenced, so scripts without their own `.asmdef` (compiled into `Assembly-CSharp`) can call the adapters as soon as `TURBOHTTP_UNITASK` is defined; without the define they compile to nothing. Code in your own `.asmdef` references `TurboHTTP.UniTask` explicitly, and adds `TurboHTTP.UniTask.WebSocket` only if it uses the WebSocket adapters. Both put their types in the `TurboHTTP.UniTask` namespace. Because of that namespace, the bare name `UniTask` binds to `TurboHTTP.UniTask` (not to Cysharp's non-generic `UniTask` type) inside any namespace that starts with `TurboHTTP`, such as `TurboHTTP.Samples.*`. Keep your own code, including code copied from the samples, out of `TurboHTTP.*` namespaces, or write `Cysharp.Threading.Tasks.UniTask` in full there (`UniTask<T>` is not affected). The snippets on this page are compiled against UniTask by the repository's CI with the rest of the documentation.

## Usage

`GetAsync`, `PostAsync`, `PutAsync`, `PatchAsync`, `DeleteAsync`, `HeadAsync` and `OptionsAsync` on `UHttpClient` return `UniTask<UHttpResponse>` (buffered), and `AsUniTask()` converts any request. Where your code resumes depends on the thread you call from; see [Which thread you resume on](#which-thread-you-resume-on).

<!-- snippet: requires unitask -->
```csharp
using Cysharp.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.UniTask;
using UnityEngine;

public class DataService : MonoBehaviour
{
    private UHttpClient _client;

    public async UniTask<MyData> FetchDataAsync()
    {
        using var response = await _client.GetAsync("https://api.example.com/data");
        return response.AsJson<MyData>(); // [Serializable] DTO, see APIReference.md#json-serializers
    }
}
```

### Which thread you resume on

TurboHTTP completes requests on thread-pool threads and uses `ConfigureAwait(false)` internally, so it never brings you back to the main thread by itself. The adapter awaits the response with a plain `await`, which captures the `SynchronizationContext` of the thread that made the call, and then applies the player-loop timing (the `playerLoopTiming` argument, else `TurboHttpUniTaskOptions.DefaultPlayerLoopTiming`):

An `await` that is pending when the response is returned resumes on the main thread, for every `PlayerLoopTiming`, from any calling thread:

- `PlayerLoopTiming.Update`, the default, adds no player-loop yield only when the call already resumed on the main thread, which is the case for a call made on the main thread (through Unity's `SynchronizationContext` that the adapter's `await` captured). Called from a thread without one, for example after `await UniTask.SwitchToThreadPool()` or inside `Task.Run`, it yields to the Update phase like any other timing, so a pending `await` still resumes on the main thread.
- Any other timing (for example `PlayerLoopTiming.PreUpdate` or `PostLateUpdate`) ends with `UniTask.Yield(timing)`, so a pending `await` resumes on the main thread in that player-loop phase from any calling thread.

As with any UniTask, an `await` that finds the task already completed does not switch threads. A worker thread therefore stays on the worker, for every timing, when the response is returned before the worker awaits it (for example a cached response). A failed or canceled send is not yielded either.

**Do not block the main thread on the result.** Because a pending `await` comes back on the main thread, a caller on a worker thread that makes the main thread wait for it (for example `.GetAwaiter().GetResult()` or `.Wait()` on the main thread while the worker owns the request) deadlocks: the continuation needs the main thread you blocked. Before, an `Update` call from a worker thread resumed on a thread-pool thread and did not.

A call made and awaited on the main thread needs no `await UniTask.SwitchToMainThread()` before using the response. Code that starts on a worker thread and then needs the main thread calls it after the `await` (and in the `catch` block, if that needs the main thread too); on the main thread it is a no-op.

## Timeouts and cancellation

Cancel or time out the request itself, not the `UniTask` that waits for it. The `CancellationToken` you pass to `GetAsync`/`AsUniTask` reaches the transport, so cancelling it aborts the request and releases its connection. A deadline set with `UHttpRequest.WithTimeout` is enforced by the transport and fails with `UHttpErrorType.Timeout`:

<!-- snippet: requires unitask -->
<!-- snippet: with UHttpClient _client = null; string url = ""; CancellationToken ct = default; -->
```csharp
using TurboHTTP.UniTask;

// Deadline enforced by the transport.
using var response = await _client.Get(url).WithTimeout(TimeSpan.FromSeconds(5)).AsUniTask(ct);

// Or cancel from your own timer: the same token reaches the transport.
using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
cts.CancelAfter(TimeSpan.FromSeconds(5));
using var other = await _client.GetAsync(url, cts.Token);
```

UniTask's `Timeout()` and `AttachExternalCancellation()` operators only stop waiting: the request keeps its connection until the transport's own timeout, and a response that arrives later is never disposed. If you use `Timeout()`, pass it the `CancellationTokenSource` whose token the request was sent with (`taskCancellationTokenSource:`) so the request is cancelled too. The adapter's own `WithTimeout(TimeSpan)` and `AttachToCancellationToken(token)` on a `UniTask<UHttpResponse>` are obsolete for the same reason; they still dispose a late response, but they cannot cancel the request.

## WebSocket

The WebSocket adapters are in the `TurboHTTP.UniTask.WebSocket` assembly; add it to your `.asmdef` references. `ConnectAsUniTask` connects an `IWebSocketClient` as a `UniTask`.

<!-- snippet: requires unitask -->
```csharp
using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using TurboHTTP.UniTask;
using TurboHTTP.WebSocket;

public static class WebSocketExample
{
    public static async UniTask ConnectAsync(IWebSocketClient ws, CancellationToken ct)
    {
        await ws.ConnectAsUniTask(new Uri("wss://echo.websocket.events"), ct);
    }
}
```

Plain `Task`/`ValueTask` awaiting also works inside UniTask methods. TurboHTTP itself never captures the Unity `SynchronizationContext` (it uses `ConfigureAwait(false)` internally), but your own `await` on the returned `Task`/`ValueTask` does: called from the main thread, it resumes on the main thread through Unity's `SynchronizationContext`. That is the `Task`/`ValueTask` awaiter at work, not UniTask's; called from a thread-pool thread, the same `await` stays on the thread pool.
