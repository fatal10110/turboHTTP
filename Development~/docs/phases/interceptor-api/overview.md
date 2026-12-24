# Interceptor extension API: design proposal (#76)

**Status: approved (owner decision of 2026-12-22 on #76, every recommendation of section 9), being implemented.
The lanes are in section 10. #1686, which had to come first, is fixed (#1692).**
Base: `main` at `f1ed2a2b` (package 1.1.1). Line numbers refer to that commit.

## 1. The proposal in short

A third-party interceptor cannot do three things the built-in ones do: re-send a request with a different
timeout, put a rewritten request on the context safely, and throw away an intermediate response within a bound.
This proposal adds **seven members to existing public types in Core and no new type**:

| # | Member | Replaces for first-party code |
| --- | --- | --- |
| P1 | `UHttpRequest.CreateDerived()` | internal `CopyWithSharedContent()` |
| P2 | `UHttpRequest.CreateDerived(TimeSpan timeout)` | `CopyWithSharedContent()` + internal `SetTimeoutInternal()` |
| P3 | `RequestContext.DispatchDerivedAsync(...)` | internal `RequestRewriteDispatch.DispatchAsync` |
| P4 | `RequestContext.DiscardResponseBodyAsync(...)` | internal `ResponseBodyDiscardHelper.DiscardBoundedAsync` |
| P5 | `DetachedBufferedBody.Sequence`, `.Dispose()` (and `: IDisposable`) | internal `Sequence`, `DisposeOwnedResources()` |
| P6 | `HttpHeaders.TryParseHttpDate(...)` (static) | internal `HttpDate.TryParse` |

What the owner should know before approving:

- **#76 cannot be met as written.** "`InternalsVisibleTo` for Transport and Testing only" would mean publishing
  at least 38 internal Core types. The type cap (#77) leaves room for 5. In v1.1 the list can go from 16 to 13 entries
  (section 6). Question 3 asks to amend the criterion.
- **P6 is an addition to the requested scope.** A retry interceptor needs it to read `Retry-After`, and `Retry`
  cannot leave the friend list without it (question 2).
- **Unity's exit is blocked by JSON, not by request derivation** (question 4).
- **#1686 comes first.** On `main` a streaming upload over HTTP/2 can send bytes of a buffer that is already back in the
  pool. Derived requests are one way to reach it, so the API should not ship before the fix (rule 7).

### How this was checked

A throwaway prototype (not pushed) added the members to a copy of `f1ed2a2b`:

- the friend usage in section 6 comes from the compiled assemblies: every type and member reference to a non-public
  Core symbol was read from each module's metadata. Constants are inlined by the compiler, so those come from a
  source search;
- the shadow build compiled with the Auth, Cache, Cookie, Decompression, DefaultHeaders, Retry and Adaptive
  interceptors moved to the new members, and with `Retry`, `Unity`, `Soak` and `Fuzz` removed from the list. The
  discard calls in Auth and Redirect stayed on the internal helper. `Unity` compiled only with the extra changes listed
  in section 6. The only new analyzer warnings were the prototype's missing XML docs;
- the scoped Unity-free tests of those areas passed (1667 passed, 8 skipped);
- the retry interceptor in section 8 was compiled in an assembly that is not a friend, and run against
  `MockTransport` and against `RawSocketTransport` on loopback;
- the pooled body cases in rule 7 were run against a real `Http2Connection` over an in-memory stream, with a body whose
  owner overwrites the buffer when it is released.

This is .NET 8 evidence. No Unity, IL2CPP or device run was made.

## 2. Public signatures

```csharp
namespace TurboHTTP.Core
{
    public sealed class UHttpRequest : IDisposable
    {
        /// <summary>
        /// Creates a copy to pass to the next pipeline stage: its own headers and metadata, the same method, URI
        /// and timeout, and the same body object. The body still belongs to this request.
        /// </summary>
        /// <exception cref="ObjectDisposedException">This request was disposed.</exception>
        public UHttpRequest CreateDerived();

        /// <summary>
        /// Like <see cref="CreateDerived()"/>, with another timeout. The timeout is not marked as chosen by the
        /// caller (<see cref="RequestMetadataKeys.ExplicitTimeout"/> keeps the value it has on this request).
        /// </summary>
        /// <param name="timeout">Same range as <see cref="WithTimeout"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is out of range.</exception>
        /// <exception cref="ObjectDisposedException">This request was disposed.</exception>
        public UHttpRequest CreateDerived(TimeSpan timeout);
    }

    public class RequestContext
    {
        /// <summary>
        /// Sends <paramref name="derived"/> through <paramref name="next"/> in place of <paramref name="request"/>.
        /// <see cref="Request"/> is the derived request while <paramref name="next"/> runs and
        /// <paramref name="request"/> again afterwards, on success, failure and cancellation. When
        /// <paramref name="next"/> fails, the derived request is disposed. Passing the same instance twice is a
        /// plain call of <paramref name="next"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        public Task DispatchDerivedAsync(
            DispatchFunc next,
            UHttpRequest request,
            UHttpRequest derived,
            IHttpHandler handler,
            CancellationToken cancellationToken);

        /// <summary>
        /// Throws away a response body the caller will never see and disposes it. At most 64 KiB are read, within
        /// <paramref name="timeout"/>, so that the connection can be reused; a longer or slower body is aborted.
        /// The built-in transports drain bodies themselves, within their own bounds, and the body is then only
        /// disposed.
        /// A failure of the body itself is swallowed. A null <paramref name="body"/> is a no-op.
        /// </summary>
        /// <param name="timeout">Positive and at most <see cref="int.MaxValue"/> milliseconds.</param>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is out of range.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while
        /// the body was being read; the body has been aborted.</exception>
        public ValueTask DiscardResponseBodyAsync(
            IResponseBodySource body,
            TimeSpan timeout,
            CancellationToken cancellationToken);
    }

    public readonly struct DetachedBufferedBody : IDisposable
    {
        /// <summary>The body bytes. Valid until <see cref="Dispose"/>, or until the response that adopted this
        /// body is disposed.</summary>
        public ReadOnlySequence<byte> Sequence { get; }

        /// <summary>Releases the memory behind the body. Runs once, whichever copy of this value it is called on.
        /// Call it only when the body is not handed on.</summary>
        public void Dispose();
    }

    public class HttpHeaders
    {
        /// <summary>Parses an HTTP-date in any of the three formats of RFC 9110 section 5.6.7. Anything else,
        /// including null, returns false.</summary>
        public static bool TryParseHttpDate(string value, out DateTimeOffset date);
    }
}
```

Why these shapes:

- **P1/P2 are instance methods without URI or method parameters.** The internal static
  `UHttpRequest.CreateDerived(method, uri, headers, ...)` (`Runtime/Core/UHttpRequest.cs:731`) stays internal: its
  caller must strip `Authorization`, `Cookie` and custom credential headers when the origin changes
  (`RedirectInterceptor.cs:275-287`). `Uri` and `Method` have private setters, so a request derived through the
  public API stays on its origin and its copied credentials cannot reach another one.
- **P2 does not mark the timeout explicit**, as `SetTimeoutInternal` (`UHttpRequest.cs:696`) does not. An
  interceptor's choice is not the caller's, and `AdaptiveInterceptor` adapts only timeouts the caller did not choose.
  Unlike the internal method, P2 validates.
- **P3 and P4 sit on `RequestContext`** because both need it: P3 swaps `context.Request`; P4 reads the
  `SelfDrainsResponseBody` flag the transport sets, so the flag itself can stay internal. It also costs no public type.
- **P4 has no byte limit parameter.** 64 KiB is the HTTP/1.1 keep-alive drain budget
  (`ResponseBodyDiscardHelper.cs:17`); a caller-chosen value could let a peer make an intermediate hop download an
  unbounded body. The three built-in callers all use a 2 s timeout.
- **P5 implements `IDisposable`** so a wrapper can re-wrap a body with the old one as owner:
  `new DetachedBufferedBody(newSequence, detached)`. That boxes the struct once. No public `DetachOwner()` is needed.

### Pooled access: what is really needed

Only P5. Neither the retry interceptor nor the timeout interceptor touches a pool. Third-party code that wants
pooled memory can use `System.Buffers.ArrayPool<byte>.Shared` and hand the result on with the public
`DetachedBufferedBody` constructors. `ByteArrayPool` and `SegmentedBuffer` stay internal.

## 3. What stays internal, and why

| Internal | Why |
| --- | --- |
| `UHttpRequest.CreateDerived(method, uri, ...)` | Can move credentials to another origin (above). |
| `UHttpRequest.SetTimeoutInternal` | Unvalidated, in-place. `RedirectInterceptor.cs:339` still needs it for the chain budget. |
| `UHttpRequestBody.CloneDetached`, read sessions, `DeferResourceReleaseUntil` | The body hierarchy is closed; a public read API belongs to #1237. |
| `TransportBehaviorFlags`, `HandlerCallbackSafetyWrapper`, `BufferedResponseBodySource` | Transport contract. #574 decided third-party transports stay unsupported; #1237 owns a later opening. |
| `HandlerCallbackException` | A signal between Transport and Redirect. An interceptor lets it propagate like any exception. |
| `DetachedBufferedBody.DetachOwner` | Moves ownership without a visible trace. Only the response collector needs it. |
| `ByteArrayPool`, `SegmentedBuffer`, `PooledArrayBufferWriter` | Pool ownership bugs corrupt other requests; publishing them freezes the buffer design. |
| `ProjectJsonBridge`, `IJsonBridge`, `IJsonDomBridge` | Made internal on purpose by #77. |
| `RedirectHopObservers`, `IRedirectHopRequestObserver`, `IRedirectResponseObserver` | #793, not needed for retry or timeouts. Question 5. |
| `UrlRedaction`, `SensitiveHeaders`, `RedactionDefaults` | Redaction policy must be free to become stricter in any release. |

## 4. Ownership and thread rules

These go into the XML docs and the user guide.

**Derived requests**

1. The original owns the body. A derived request holds nothing that needs disposing until it gets a body of its own
   (`WithBody`, `WithStreamBody`, ...). It owns that one. `DispatchDerivedAsync` disposes the derived request only on
   failure, so after a successful dispatch the interceptor disposes it. Dispose it only after the task of
   `DispatchDerivedAsync` has completed, never from a handler callback: an HTTP/2 upload can still be running when the
   response starts, and disposing a buffered body returns its memory at once. The dispatch ends only after the upload.
2. A derived request is valid only while the original is. Use it inside the dispatch that received the original;
   do not store it.
3. Derive a new request for every attempt, and only re-send when `Content.Replayability` is not `NonReplayable`.
4. Requests that share a body are sent one after another. A body allows one read session at a time
   (`UHttpRequestBody.BeginSession`, `:257`) and `context.Request` is one field, so parallel attempts (hedging) on one
   context are not supported.
5. Give a derived request to `next`, never to `client.SendBufferedAsync`. A client treats it as a standalone request
   and replaces a timeout that is not marked explicit with its `DefaultTimeout` (`UHttpRequest.cs:579`). Confirmed in
   the prototype.
6. Do not call `WithRequestTrailers` on a derived request that still shares its body. Trailers are stored on the body
   (`UHttpRequest.cs:364`), so the original changes too. Confirmed in the prototype. Question 8.
7. `UHttpResponse.Request` is the request passed to the outermost `OnRequestStart`
   (`ResponseCollectorHandler.cs:50-54`). The response holds the caller's lease only when that is the client-created
   request, not a derived one (`ResponseCollectorHandler.cs:247`, `StreamingDispatchBridge.cs:82`). An interceptor that
   derives only to change a timeout should forward the caller's request instead, as the sample does. The built-in
   interceptors that rewrite headers forward the derived one. Without the hold:
   - **Buffered send:** the shared body may already be disposed when the caller reads `response.Request.Content`.
   - **Streaming send:** the caller's request is disposed as soon as the response starts, and a pooled body
     (`WithJsonBody`, `WithLeasedBody`) goes back to the pool. Over HTTP/2 the server may answer before the upload ends
     (RFC 9113 section 8.1), and the upload then sends whatever the next renter wrote into that buffer. This was an
     existing bug, #1686, fixed by #1692.

   Forwarding the caller's request does not fully avoid this. An outer interceptor may already have derived it, a
   standalone request has no lease, and the hold ends with the response: when the server completes the response early
   and the caller disposes it, the upload goes on (`Http2Stream.cs:101-107`) from a released buffer, with no interceptor
   involved. So passing the hold on from the derived request to the body's owner is not enough. The body must be held
   from before the dispatch starts until its task has ended, for every send. #1692 delivered that. One rule is left for
   interceptors: that task is the outermost interceptor's, so always await the task of `DispatchDerivedAsync` before the
   interceptor's own task ends. To give up on an attempt, cancel its token and then await it. An interceptor that
   returns early (`Task.WhenAny` with a timer) ends the hold while the upload may still be running.

**Discarding**

8. Call `DiscardResponseBodyAsync` from `OnResponseStartAsync`, once, and do not touch the body afterwards. The body is
   disposed or aborted on every path except an out-of-range `timeout`, which throws before the body is touched.
9. Await it before the handler callback returns.

**Detached bodies**

10. After `TryDetachBufferedBody` returns true, exactly one party releases the body: hand it on (as the `out` value of
    a wrapper, or as the owner of a new `DetachedBufferedBody`), or call `Dispose()`.
11. `Dispose()` may race on several copies; an `Interlocked.Exchange` lets one win. Reading `Sequence` while another
    thread disposes is a caller bug.

**Threads**

12. Handler callbacks and continuations may run on any thread. Nothing here switches to Unity's main thread.
13. `Wrap` can be called more than once, so per-send state belongs in the dispatch or the handler, not in the
    interceptor.
14. The new members add no shared mutable state. `context.Request` is a volatile field written by the one dispatch
    that owns the context.

**In a plugin**, a retry interceptor needs `MutateRequests | AllowRedispatch | MutateResponses`. In the prototype,
leaving out any one failed the send with the matching capability message.

## 5. Compatibility with 1.1

- **Binary:** additive. The API baseline tool reports only added members and the added `IDisposable` interface on
  `DetachedBufferedBody`. No signature, interface member, enum value or default changes, so an assembly compiled
  against 1.1 keeps resolving everything it references. `IHttpHandler`, `IResponseBodySource` and `IHttpInterceptor`
  get no new members, so existing implementations still load.
- **Source:** two narrow cases. A class derived from `RequestContext` or `HttpHeaders` that already has a method with
  the same signature gets warning CS0108. An extension method named like a new member is no longer chosen over it.
- **Behavior:** none for existing callers. The built-in interceptors keep their logic.
- **Type cap (#77):** stays at 55 of 60.
- **AOT:** no reflection, no new generic instantiation, no default interface methods. P4 keeps the single catch clause
  that works around the IL2CPP filter bug (#320).
- **Removing friend entries** does not affect customers: modules and Core ship as source in one package and are
  compiled together. A customer assembly that takes a friend's name to reach internals would stop compiling; that was
  never supported.

## 6. InternalsVisibleTo before and after

`Runtime/Core/AssemblyInfo.cs`. "Left" names the main internals that still
block the module once P1 to P6 are used.

| Friend | Today | v1.1 | Left after this API |
| --- | :---: | :---: | --- |
| `Retry` | yes | **no** | Nothing. `BackoffJitter` is copied into Retry (WebSocket also uses it), and the default status set becomes a literal checked by a test against `UHttpError.IsRetryable()`. |
| `Soak` | yes | **no** | Not shipped. Emit the attribute only under a harness define (#869). |
| `Fuzz` | yes | **no** | Not shipped. Same. |
| `Unity` | yes | yes | `ProjectJsonBridge` (question 4), `StreamingFileWriter`, `TurboDiagnostics.Log`, `UHttpClient.ClientOptions`. |
| `Auth` | yes | yes | Redirect hop observer (#793), `ProjectJsonBridge` + `IJsonDomBridge`, `HttpOrigin`. |
| `Complete` | yes | yes | One member: `HttpTransportFactory.DetachCreatedDefault`. |
| `WebSocket.Transport` | yes | yes | `AuthChallengeParser`, `WireHost`, `TurboDiagnostics`. Belongs to #530. |
| `Files` | yes | yes | Custom request body (`CreateReadSession`), `WithContentInternal`, `PooledArrayBufferWriter`, `ByteArrayPool`, the decompression opt-out key. |
| `JSON` | yes | yes | Bridge registration, `PooledArrayBufferWriter`, `ByteArrayPool`, redaction. |
| `Cache` | yes | yes | `SegmentedBuffer`, `BufferedResponseBodySource`, `ByteArrayPool`, `HttpOrigin`, `ThreadPoolHop`, redaction, diagnostics, two `RequestContext` members. |
| `Middleware` | yes | yes | Redirect internals, `CreateDerived(method, uri, ...)`, `CloneDetached`, `SegmentedBuffer`, `HttpOrigin`, field-list parser, redaction, diagnostics. |
| `Observability` | yes | yes | `EditorMonitorHook`, pool diagnostics, `SegmentedBuffer`, redaction, `IPassThroughResponseBodySource`, `RequestBodyBytesSent`. |
| `WebSocket` | yes | yes | 17 internal types: sockets, header parsing, pools (#530). |
| `Transport` | yes | yes | 29 internal types. Stays by design. |
| `Testing` | yes | yes | 16 internal types. Stays by design. |
| `Tests.Runtime` | yes | yes | White-box tests. |
| **Total** | **16** | **13** | |

`Unity` is the next to leave, which gives 12. The prototype compiled it without the grant after these changes:
`StreamingFileWriter` moved into `TurboHTTP.Unity` (its only user), with `ArrayPool<byte>.Shared` instead of
`ByteArrayPool`; `GetOptionsSnapshot()` instead of `ClientOptions`; a public `UHttpDiagnostics.Log(string, Exception)`;
and a JSON slot. The first two can be done in v1.1.

Later (#1363): `StreamingFileWriter` is in `Core.Internal` again and rents from `ByteArrayPool`, because
`FileDownloader` now uses it too. Removing the `Unity` grant needs another answer for it.

## 7. What it unblocks

| Issue | Effect |
| --- | --- |
| **#76** | Criteria 1 (public derivation and discard) and 3 (sample) fully. Criterion 2 partly: 16 to 13. |
| **#518** | Fully, by P5. |
| **#978** | Criterion 1 (public copy and timeout), and `AdaptiveInterceptor` needs no internals. Criteria 2 and 3 need question 4. |
| **#793** | Its timeout item. The role declaration is already public (`Runtime/Core/Pipeline/InterceptorOrdering.cs:26-66`). `DetachedBufferedBody` could always be constructed publicly. The non-friend test assembly of lane 1 is what its last criterion asks for. The redirect observer and the auth-skip option remain (question 5). |
| **#1075** | Nothing. It asks for a public transport contract, which #574 declined for now and #1237 covers (question 7). |
| **#924** | Nothing. It is about the Transport assembly's friend list and the TLS test anchors. It can share the harness define with #869. |

## 8. A retry interceptor on the public API

Compiled outside the friend list and run in the prototype. Over a real loopback connection it survived a timed-out
attempt, then a 503, then returned the 200, replayed a stream body on all three attempts, and reused the 503's
connection. Outside a `RedirectInterceptor` it forwarded one start for a 302 followed by a 200. Jitter is left out for
brevity; production code should add it.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace Acme.Http
{
    /// <summary>Retries idempotent requests; each attempt gets its own timeout.</summary>
    public sealed class AttemptRetryInterceptor : IHttpInterceptor, IInterceptorRole
    {
        private static readonly TimeSpan DiscardTimeout = TimeSpan.FromSeconds(2);

        private readonly int _maxAttempts;
        private readonly TimeSpan _attemptTimeout;
        private readonly TimeSpan _baseDelay;
        private readonly TimeSpan _maxDelay;

        public AttemptRetryInterceptor(int maxAttempts, TimeSpan attemptTimeout, TimeSpan baseDelay, TimeSpan maxDelay)
        {
            if (maxAttempts < 1)
                throw new ArgumentOutOfRangeException(nameof(maxAttempts));
            // Finite: Timeout.InfiniteTimeSpan is negative and is rejected too.
            if (attemptTimeout <= TimeSpan.Zero || attemptTimeout.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(attemptTimeout));
            if (baseDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(baseDelay));
            if (maxDelay < TimeSpan.Zero || maxDelay.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(maxDelay));

            _maxAttempts = maxAttempts;
            _attemptTimeout = attemptTimeout;
            _baseDelay = baseDelay;
            _maxDelay = maxDelay;
        }

        // Lets UHttpClient reject this interceptor inside a concurrency limiter.
        public InterceptorRole Role => InterceptorRole.Retry;

        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return (request, handler, context, cancellationToken) =>
                request.Method.IsIdempotent()
                && request.Content.Replayability != RequestBodyReplayability.NonReplayable
                    ? SendWithRetriesAsync(next, request, handler, context, cancellationToken)
                    : next(request, handler, context, cancellationToken);
        }

        private async Task SendWithRetriesAsync(
            DispatchFunc next, UHttpRequest request, IHttpHandler handler,
            RequestContext context, CancellationToken cancellationToken)
        {
            // Never longer than the caller asked for. InfiniteTimeSpan is -1 ms, so test it first.
            var timeout = request.Timeout == Timeout.InfiniteTimeSpan || request.Timeout > _attemptTimeout
                ? _attemptTimeout
                : request.Timeout;

            for (var attempt = 1; ; attempt++)
            {
                var attemptHandler = new AttemptHandler(
                    handler, request, attempt == 1, attempt < _maxAttempts, _maxDelay, cancellationToken);

                // A fresh copy per attempt: own headers, metadata and timeout, same body object.
                await context.DispatchDerivedAsync(
                    next, request, request.CreateDerived(timeout), attemptHandler, cancellationToken)
                    .ConfigureAwait(false);

                if (!attemptHandler.RetryRequested)
                    return;

                await Task.Delay(attemptHandler.RetryAfter ?? Backoff(attempt), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private TimeSpan Backoff(int attempt)
        {
            var ms = _baseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
            return TimeSpan.FromMilliseconds(Math.Min(ms, _maxDelay.TotalMilliseconds));
        }

        private sealed class AttemptHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly UHttpRequest _callerRequest;
            private readonly bool _mayRetry;
            private readonly TimeSpan _maxDelay;
            private readonly CancellationToken _cancellationToken;
            private bool _forwardStart;
            private bool _committed;

            internal AttemptHandler(
                IHttpHandler inner, UHttpRequest callerRequest, bool forwardStart, bool mayRetry,
                TimeSpan maxDelay, CancellationToken cancellationToken)
            {
                _inner = inner;
                _callerRequest = callerRequest;
                _forwardStart = forwardStart;
                _mayRetry = mayRetry;
                _maxDelay = maxDelay;
                _cancellationToken = cancellationToken;
            }

            internal bool RetryRequested { get; private set; }
            internal TimeSpan? RetryAfter { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                // One start per send: a redirect interceptor inside this one reports every hop. Forward the
                // caller's request, not the derived one, so that the response refers to it.
                if (!_forwardStart)
                    return;

                _forwardStart = false;
                _inner.OnRequestStart(_callerRequest, context);
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                if (_mayRetry && IsRetryableStatus(statusCode))
                {
                    RetryAfter = ParseRetryAfter(headers);
                    // A longer pause than allowed: hand the response over instead of retrying early.
                    if (RetryAfter == null || RetryAfter <= _maxDelay)
                    {
                        RetryRequested = true;
                        await context.DiscardResponseBodyAsync(body, DiscardTimeout, _cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }
                }

                _committed = true;
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                if (_mayRetry && !_committed && error.HttpError.IsRetryable())
                {
                    RetryRequested = true;
                    return;
                }

                RetryRequested = false;
                _inner.OnResponseError(error, context);
            }

            private static bool IsRetryableStatus(int statusCode) =>
                statusCode == 500 || statusCode == 502 || statusCode == 503 || statusCode == 504;

            // RFC 9110 section 10.2.3: delay-seconds or an HTTP-date.
            private static TimeSpan? ParseRetryAfter(HttpHeaders headers)
            {
                var value = headers?.Get("Retry-After");
                if (string.IsNullOrEmpty(value))
                    return null;
                if (IsAllDigits(value))
                    return uint.TryParse(value, out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.MaxValue;
                if (!HttpHeaders.TryParseHttpDate(value, out var retryAt))
                    return null;

                // Measured against the origin's clock when the response has a valid Date.
                var now = HttpHeaders.TryParseHttpDate(headers.Get("Date"), out var date)
                    ? date
                    : DateTimeOffset.UtcNow;
                return retryAt > now ? retryAt - now : TimeSpan.Zero;
            }

            private static bool IsAllDigits(string value)
            {
                foreach (var c in value)
                {
                    if (c < '0' || c > '9')
                        return false;
                }

                return true;
            }
        }
    }
}
```

## 9. Open questions for the owner

Approving the document without comments accepts every recommendation.

1. **Names and placement of P1 to P5.** Recommended: as in section 2.
2. **Publish P6, the HTTP-date parser?** Recommended: yes. RFC 9110 section 5.6.7 requires a recipient to accept three
   date formats, and Core already has a tested parser for them (`HttpDate.cs`). If not, `Retry` stays on the friend
   list (14 entries) and the sample supports only the seconds form of `Retry-After`.
3. **Amend #76's criterion 2** from "except Transport/Testing" to the v1.1 column of section 6? Recommended: yes. The
   literal target needs at least 38 more public types.
4. **How does `GetJsonCoroutine<T>` reach JSON without a friend grant?**
   - a. Keep the `Unity` grant in v1.1 and change it in v1.2. #978 stays open until then. **Recommended.**
   - b. Now: a public registration slot in `TurboHTTP.Unity`, filled by the bootstrap in `TurboHTTP.Complete`. Projects
     without Complete that call only `JsonModuleRegistration.EnsureRegistered()`, as documented, would break until they
     add a line.
   - c. Now: one new public JSON type in Core (56 of 60), which partly reverses #77.
5. **The rest of #793.** Recommended: publish the auth-skip key as a `RequestMetadataKeys` constant (additive, and it can
   only remove a credential). Leave the redirect observer internal until someone needs it: an interceptor placed inside
   `RedirectInterceptor` already sees every hop.
6. **What does the plugin capability model promise (#542)?** You tied this to #76. Recommended: a guard against
   accidents, not a security boundary, and say so in the XML docs. Plugins are code in the same process. This API
   works with either answer. If you choose a restriction, `DispatchDerivedAsync` must go through the same check as
   `UpdateRequest`.
7. **Close #1075 in favor of #1237?** Recommended: yes; both ask for the same contract.
8. **`WithRequestTrailers` on a derived request:** document it, or throw? Recommended: document. Once the built-in
   interceptors use `CreateDerived`, inner interceptors receive derived requests, so throwing could break code that
   works in 1.1.

## 10. Implementation lanes

| Lane | Contents | Needs | Issues |
| --- | --- | --- | --- |
| 1. `interceptor-api-core` | P1 to P6 with XML docs, API baseline. A new test assembly without a friend grant (`TurboHTTP.Tests.PublicApi`) with tests for the rules in section 4. | approval, Q1, Q2, #1686 fixed | Closes #518; part of #76, #793 |
| 2. `interceptor-api-adopt` | Built-in interceptors use the public members; remove `CopyWithSharedContent` (Transport and tests included). `Retry` leaves the list. | lane 1 | Part of #76 |
| 3. `interceptor-api-sample` | Section 8 as `Samples~/06-CustomInterceptor`, with its own asmdef and `package.json` entry, plus a "Writing an interceptor" page in `Documentation~`. | lane 1 | Part of #76 |
| 4. `interceptor-api-unity` | `AdaptiveInterceptor` on P2 and P3, the file writer move, the options snapshot. With Q4 b or c, also JSON, diagnostics and the grant. | lane 1, Q4 | Part of #978, or closes it with b or c |
| 5. `ivt-harness-define` | `Soak` and `Fuzz` grants only under the harness define, in every shipped assembly. A test that pins the friend lists. | none | #869; part of #76 |
| 6. `auth-skip-key` | The public key and a test. | Q5 | Part of #793 |

Issue #1686 is a bug fix with its own issue and tests, not a lane of this plan. Lanes 1 to 4 wait for it, directly or through
lane 1.

Lanes 2 and 5 edit `Runtime/Core/AssemblyInfo.cs`, and lane 4 does too with Q4 b or c, so these run one after the
other. The last one to merge checks the list against the v1.1 column of section 6.

Notes for the lanes:

- The existing test assembly is a friend, so it cannot prove that something compiles with public API only. The shadow
  build compiles each asmdef on its own, so `TurboHTTP.Tests.PublicApi` and the sample turn that into a gate.
- P2 rejects a zero timeout and `SetTimeoutInternal` does not. `AdaptTimeout` can round a timeout of a few ticks to zero
  when `MinTimeout` is zero; lane 4 must keep its result positive.
- Before the milestone closes: the usual host-editor run, and an IL2CPP player run of the sample
  (`needs-device-validation`).
