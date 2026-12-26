# Parallel requests

`TurboHTTP.Parallel` sends several requests at once through one `UHttpClient`. Responses are buffered, and every request goes through the client's interceptors, limits and timeouts as `SendBufferedAsync` sends it. An HTTP 4xx or 5xx response is a response, not a failure; a request fails when its send throws.

| Method | Returns | When a request fails |
| :--- | :--- | :--- |
| `client.BatchAsync(requests)` | one `ParallelRequestResult` per request, in input order | its result has `Error`; the others go on |
| `client.BatchAsync(requests, maxConcurrency)` | the same, with at most `maxConcurrency` requests of this call in flight, started in input order | the same |
| `client.RaceAsync(requests)` | the first response; the others are cancelled | the race goes on; `AggregateException` when all fail |
| `client.AllOrNoneAsync(requests)` | every response, in input order | the others are cancelled; `AggregateException` |

<!-- snippet: with UHttpClient client = null; CancellationToken cancellationToken = default; -->
```csharp
using TurboHTTP.Parallel;

var requests = new[]
{
    client.Get("https://api.example.com/profile"),
    client.Get("https://api.example.com/inventory")
};

try
{
    var results = await client.BatchAsync(requests, maxConcurrency: 4, cancellationToken);
    foreach (var result in results)
    {
        using (result.Response)
        {
            if (result.IsSuccess)
                Debug.Log(result.Index + ": " + (int)result.Response.StatusCode);
            else
                Debug.LogWarning(result.Index + ": " + result.Error.HttpError.Type);
        }
    }
}
finally
{
    foreach (var request in requests)
        request.Dispose();
}
```

## Ownership

*   You own the responses you get: dispose each one. The helper disposes every other response, also one that arrives after the winner of a race or after a cancel.
*   You own the requests: dispose each one after the call, also when it throws. Unlike `request.SendBufferedAsync()`, the helpers do not dispose the request, so what a request owns (a stream or a leased body buffer) is released only when you do.
*   Create one request object per send. The collection is enumerated once, and it is refused with an `ArgumentException`, before anything is sent, when it is empty or holds a null or the same request object twice.

## Cancellation and failures

*   A call ends only after every request it started has ended. A custom interceptor or transport that ignores its cancellation token delays that.
*   Cancelling your token cancels the whole call. A call that has no complete outcome then throws `OperationCanceledException`, not `AggregateException`, also when some requests had failed. A race that already has its winner still returns it, an all-or-none call that has every response returns them, and a batch returns its results when the cancel ended none of its requests.
*   The `AggregateException` of `AllOrNoneAsync` holds the failure that stopped the call first, then the other failures in input order. Plain `OperationCanceledException`s and `TaskCanceledException`s of the others are left out; a more specific type, such as `BackgroundRequestQueuedException` (the request was queued for replay), is listed. The one of `RaceAsync` lists every request's exception in input order.
*   A cancelled request may already have reached its server. Race only requests that are safe to send more than once.

## Assembly

`TurboHTTP.Parallel` depends only on `TurboHTTP.Core`. Scripts without an assembly definition see it; code in your own `.asmdef` references it. In code declared inside `namespace TurboHTTP` or a namespace nested in it, `Parallel` means this module's namespace: write `System.Threading.Tasks.Parallel` there.
