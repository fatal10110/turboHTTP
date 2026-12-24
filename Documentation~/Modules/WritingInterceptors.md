# Writing an interceptor

An interceptor sees every request a client sends and every response it receives. It can change the request, answer
it, observe the response, or send the request again. Everything on this page is public API; you do not need access
to TurboHTTP internals. The sample **Custom Interceptor** (Package Manager, TurboHTTP, Samples) is a complete retry
interceptor built this way.

## The shape

`IHttpInterceptor.Wrap` receives the next stage and returns a function that calls it. Interceptors run in list order:
the first one added is the outermost.

```csharp
using TurboHTTP.Core;

public sealed class ClientVersionInterceptor : IHttpInterceptor
{
    public DispatchFunc Wrap(DispatchFunc next)
    {
        return async (request, handler, context, cancellationToken) =>
        {
            var derived = request.CreateDerived().WithHeader("X-Client-Version", "1.4.0");
            await context.DispatchDerivedAsync(next, request, derived, handler, cancellationToken)
                .ConfigureAwait(false);
        };
    }
}
```

- `Wrap` can be called more than once for one client. Keep the state of a send in the returned function or in a
  handler, not in fields of the interceptor.
- Callbacks and continuations may run on any thread. Nothing switches to Unity's main thread for you.
- An interceptor that retries, caches, limits concurrency or adds credentials should implement `IInterceptorRole`, so
  that `UHttpClient` can reject an unsafe order.

## Changing the request: derive a copy

Do not change the request you received; the caller still owns it. Call `request.CreateDerived()`, or
`request.CreateDerived(timeout)` for another timeout. The copy has its own headers and metadata and shares the body.
Send it with `context.DispatchDerivedAsync(next, request, derived, handler, cancellationToken)`, which keeps
`context.Request` correct while the copy is in flight.

The `Timeout` you read can differ from the one the send uses: `AdaptiveInterceptor` (Unity module) applies an
adapted timeout without copying the request, so an interceptor behind it sees the caller's value. A timeout you set
yourself (`CreateDerived(timeout)`, `WithTimeout`) replaces the adapted one.

- The copy is valid only while the original is. Use it inside the dispatch that received the original; do not store it.
- A copy that only shares the body needs no disposal. If you give it a body of its own (`WithBody`, `WithStreamBody`,
  ...), dispose the copy after the task of `DispatchDerivedAsync` has completed successfully, never from a callback.
  On failure `DispatchDerivedAsync` disposes it.
- Always await the task of `DispatchDerivedAsync` before your own task ends. To give up on an attempt, cancel the token
  you passed and then await the task. Returning early (for example `Task.WhenAny` with a timer) can let a running
  upload read memory that already belongs to another request.
- Do not pass a copy to `client.SendBufferedAsync` or `client.SendStreamingAsync`. For a separate request use
  `request.Clone()`.
- Do not call `WithRequestTrailers` on a copy that shares its body: trailers are stored on the body, so the original
  would send them too.
- `response.Request` is the request that reached the client's own handler through `OnRequestStart`. The example above
  passes the caller's handler straight on, so `response.Request` is the copy, and the response does not keep the
  caller's body alive: `response.Request.Content` may already be released when the caller reads it. If callers need
  `response.Request`, pass your own handler and forward the caller's request to `OnRequestStart` instead, as the sample
  does.

## Sending more than once

- Retry only idempotent methods (`request.Method.IsIdempotent()`), and only when
  `request.Content.Replayability` is not `RequestBodyReplayability.NonReplayable`.
- Derive a new copy for every attempt, and await one attempt before the next. Parallel attempts on one context are
  not supported.
- Forward `OnRequestStart` to the inner handler once per send. If you derive only to change the timeout, forward the
  caller's request, not the copy, so that `response.Request` is the request the caller made (see the last point
  above).
- `Retry-After` is a number of seconds or an HTTP date. `HttpHeaders.TryParseHttpDate` reads the three date formats
  HTTP allows.
- `error.HttpError.IsRetryable()` tells whether a failure is worth another attempt.
- Place the interceptor inside a redirect or cache interceptor and outside a concurrency limiter.

## Handling the response

Pass your own `IHttpHandler` to `next` to see the response. Forward every callback you do not handle yourself.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

public sealed class MaintenanceHandler : IHttpHandler
{
    private readonly IHttpHandler _inner;
    private readonly CancellationToken _cancellationToken;

    public MaintenanceHandler(IHttpHandler inner, CancellationToken cancellationToken)
    {
        _inner = inner;
        _cancellationToken = cancellationToken;
    }

    // Read it after the dispatch has completed.
    public bool InMaintenance { get; private set; }

    public void OnRequestStart(UHttpRequest request, RequestContext context) =>
        _inner.OnRequestStart(request, context);

    public async ValueTask OnResponseStartAsync(
        int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
    {
        if (statusCode == 503)
        {
            InMaintenance = true;
            await context.DiscardResponseBodyAsync(body, TimeSpan.FromSeconds(2), _cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
    }

    public void OnResponseError(UHttpException error, RequestContext context) =>
        _inner.OnResponseError(error, context);
}
```

- When the inner handler will never see a body, throw it away with `context.DiscardResponseBodyAsync`. Call it once,
  from `OnResponseStartAsync`, await it there, and do not touch the body afterwards. It reads a small rest so that the
  connection can be reused, and aborts a long or slow one.
- After you discard a response, the send still needs an outcome: send another attempt, or report an error with
  `OnResponseError`.
- If you wrap the body in your own `IResponseBodySource`, you also implement `TryDetachBufferedBody`. Once it has
  returned `true`, exactly one party releases the `DetachedBufferedBody`: hand it on (as the `out` value of your
  wrapper, or as the owner of a new `DetachedBufferedBody` over other bytes), or call `Dispose()`. After handing it on,
  neither read it nor dispose it.
- `DetachedBufferedBody.Dispose()` may be called from several threads; one call wins. Reading `Sequence` while another
  thread disposes the body is a bug in your code: the memory may already belong to another request.

## In a plugin

Interceptors that a plugin registers are checked against its declared capabilities. A retry interceptor needs
`PluginCapabilities.MutateRequests`, `PluginCapabilities.AllowRedispatch` and `PluginCapabilities.MutateResponses`.
The check guards against accidents; it is not a security boundary.
