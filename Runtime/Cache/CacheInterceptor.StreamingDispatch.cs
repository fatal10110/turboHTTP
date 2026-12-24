using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Cache
{
    public sealed partial class CacheInterceptor
    {
        private async ValueTask InvalidateAfterUnsafeResponseAsync(
            Uri requestUri,
            string partitionToken,
            HttpHeaders responseHeaders,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            var invalidationTargets = CollectInvalidationTargets(requestUri, responseHeaders ?? HttpHeaders.Empty);

            // RFC 9111 section 4.4: the non-error response is in hand, so every invalidation is queued now on the
            // background token (#463) and runs even if the caller cancels; cancellationToken only stops this request
            // waiting for it. Later lookups and stores of each key still queue behind its invalidation.
            var invalidatedAtUtc = GetUtcNow();
            var invalidations = new List<Task>(invalidationTargets.Count * 4);
            for (int i = 0; i < invalidationTargets.Count; i++)
                QueueUriInvalidation(invalidationTargets[i], partitionToken, invalidatedAtUtc, invalidations);

            var allInvalidations = Task.WhenAll(invalidations);
            await WaitForCompletionAsync(allInvalidations, cancellationToken).ConfigureAwait(false);
            await allInvalidations.ConfigureAwait(false);

            context.RecordEvent("CacheInvalidated", new Dictionary<string, object>
            {
                { "uri", UrlRedaction.RedactUrl(NormalizeUri(requestUri)) },
                { "count", invalidationTargets.Count }
            });

            // The invalidation is done either way; a caller that cancelled meanwhile still gets its cancellation (#462).
            cancellationToken.ThrowIfCancellationRequested();
        }

        private async ValueTask CompleteNotModifiedRevalidationAsync(
            IHttpHandler handler,
            UHttpRequest request,
            UHttpRequest effectiveRequest,
            RequestContext context,
            HttpHeaders notModifiedHeaders,
            IResponseBodySource body,
            string baseKey,
            CacheLookupResult lookup,
            DateTime requestTimeUtc,
            DateTime responseTimeUtc,
            CancellationToken cancellationToken)
        {
            // A 304 has no content (RFC 9110 section 15.4.5): release the transport body before touching storage.
            if (body != null)
                await body.DisposeAsync().ConfigureAwait(false);

            context.RecordEvent("CacheRevalidateNotModified");

            // RFC 9111 section 4.3.4: freshen the stored response with the 304's header fields. The storage rules
            // (no-store, private, Authorization) run on the merged fields and the conditional request as it was
            // sent (#487, #495); when they refuse, the stored body answers this request and the entry is removed.
            var merged = MergeNotModifiedEntry(
                request,
                effectiveRequest?.Headers ?? request.Headers,
                lookup.Entry,
                notModifiedHeaders ?? HttpHeaders.Empty,
                baseKey,
                requestTimeUtc,
                responseTimeUtc);
            var setCookies = notModifiedHeaders?.GetValues("Set-Cookie");
            // Storage is best-effort here (#462): the validated response is in hand, so a failed merge or removal
            // is logged and the entry is still served. Caller cancellation still propagates.
            if (merged.Entry != null)
            {
                try
                {
                    // Skipped when the stored entry is no longer the validated one (#477).
                    await ReplaceStoredEntryAsync(baseKey, merged, lookup.StorageKey, lookup.Entry, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] 304 merge store failed", ex);
                }

                await ServeCachedEntryAsync(handler, merged.Entry, request, context, "REVALIDATED", setCookies).ConfigureAwait(false);
                return;
            }

            try
            {
                await RemoveStoredEntryAsync(baseKey, lookup.StorageKey, lookup.Entry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] 304 removal failed", ex);
            }

            await ServeCachedEntryAsync(handler, lookup.Entry, request, context, "REVALIDATED", setCookies).ConfigureAwait(false);
        }

        private async ValueTask CompleteModifiedRevalidationAsync(
            IHttpHandler handler,
            UHttpRequest request,
            UHttpRequest effectiveRequest,
            bool effectiveTargetChanged,
            RequestContext context,
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            string baseKey,
            CacheLookupResult lookup,
            DateTime requestTimeUtc,
            CancellationToken cancellationToken)
        {
            if (!ValidationResponseReplacesStoredEntry(statusCode))
            {
                // RFC 9111 section 4.3.3 (and RFC 5861 section 3 for background revalidation): an answer that says
                // nothing about the stored representation (5xx, 429, 408 and any other status outside 2xx/404/410)
                // is forwarded as is; the stored entry is neither removed nor replaced (#461).
                context.RecordEvent("CacheRevalidateKept", new Dictionary<string, object>
                {
                    { "status", statusCode }
                });
                handler.OnRequestStart(request, context);
                await handler.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            context.RecordEvent("CacheRevalidateModified");

            try
            {
                // RFC 9111 section 4.3.3: the new response is authoritative and the stored one is no longer
                // valid. The replacement (when storable) is stored by CacheStoringHandler after its body
                // completes; storage is keyed by baseKey, so the queued removal runs before that store.
                await RemoveStoredEntryAsync(baseKey, lookup.StorageKey, lookup.Entry, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (IsCallerCancellation(ex, cancellationToken))
                {
                    body?.Abort();
                    throw;
                }

                // Best-effort (#462): the fresh response is delivered; its store below may replace the entry.
                TurboDiagnostics.Log("[TurboHTTP][Cache] Revalidation removal failed", ex);
            }

            // Built after the response arrived: request_time is the conditional request's send time.
            var storingHandler = new CacheStoringHandler(handler, this, request, baseKey, requestTimeUtc);
            storingHandler.OnRequestStart(request, context);
            // The caller's lifecycle starts with the original request; the storage guards use the conditional
            // request as it was sent (#495) and nothing is stored when it went to another target (#494).
            if (effectiveRequest != null)
                storingHandler.CaptureEffectiveRequest(effectiveRequest);
            if (effectiveTargetChanged)
                storingHandler.MarkTargetChanged();
            await storingHandler.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
        }

        // RFC 9111 section 4.3.3: a full successful response replaces the stored one and 404/410 say the representation
        // is gone. Any other answer (5xx, 429, 408, 3xx, 401, 403, ...) leaves the stored entry in place (#461).
        internal static bool ValidationResponseReplacesStoredEntry(int statusCode)
        {
            return (statusCode >= 200 && statusCode < 300) || statusCode == 404 || statusCode == 410;
        }

        // RFC 9111 section 4.3.4: a 304 updates the stored response its validator selects. Without an ETag it selects
        // the entry as before; with one, only an entry whose ETag is equal under weak comparison (RFC 9110
        // section 8.8.3.2) is selected (#485).
        internal static bool NotModifiedSelectsStoredEntry(HttpHeaders notModifiedHeaders, string storedETag)
        {
            var eTag = notModifiedHeaders?.Get("ETag");
            if (string.IsNullOrWhiteSpace(eTag))
                return true;

            return !string.IsNullOrWhiteSpace(storedETag) && WeakETagEquals(eTag, storedETag);
        }

        // RFC 9110 section 8.8.3.2: weak comparison matches the opaque-tags character by character, either tag may be weak.
        internal static bool WeakETagEquals(string left, string right)
        {
            if (left == null || right == null)
                return false;

            return StripWeakPrefix(left.AsSpan().Trim()).SequenceEqual(StripWeakPrefix(right.AsSpan().Trim()));
        }

        private static ReadOnlySpan<char> StripWeakPrefix(ReadOnlySpan<char> eTag)
        {
            return eTag.Length >= 2 && eTag[0] == 'W' && eTag[1] == '/' ? eTag.Slice(2) : eTag;
        }

        /// <summary>
        /// Pass-through handler for unsafe methods (RFC 9111 section 4.4): when the response status is
        /// non-error (2xx/3xx) it invalidates the target URI and same-origin Location/Content-Location before
        /// the response reaches the caller, then forwards the body untouched (no buffering).
        /// </summary>
        private sealed class UnsafeInvalidationHandler : IHttpHandler
        {
            private readonly CacheInterceptor _owner;
            private readonly IHttpHandler _inner;
            private readonly Uri _requestUri;
            private readonly string _partitionToken;
            private readonly CancellationToken _cancellationToken;

            internal UnsafeInvalidationHandler(
                CacheInterceptor owner,
                IHttpHandler inner,
                Uri requestUri,
                string partitionToken,
                CancellationToken cancellationToken)
            {
                _owner = owner ?? throw new ArgumentNullException(nameof(owner));
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _requestUri = requestUri ?? throw new ArgumentNullException(nameof(requestUri));
                _partitionToken = partitionToken;
                _cancellationToken = cancellationToken;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                _inner.OnRequestStart(request, context);
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                if (statusCode >= 200 && statusCode < 400)
                {
                    try
                    {
                        await _owner.InvalidateAfterUnsafeResponseAsync(_requestUri, _partitionToken, headers, context, _cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        if (IsCallerCancellation(ex, _cancellationToken))
                        {
                            body?.Abort();
                            throw;
                        }

                        // Best-effort (#462): the server already processed the unsafe request, so its response
                        // (a 201 stays a 201) reaches the caller unchanged; a failure here must not invite a retry.
                        TurboDiagnostics.Log("[TurboHTTP][Cache] Unsafe-method invalidation failed", ex);
                    }
                }

                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                _inner.OnResponseError(error, context);
            }
        }

        /// <summary>
        /// Receives the conditional (validation) response. 304: the empty body is released and the merged
        /// stored entry is served; a 304 whose ETag does not select the stored entry, or whose stored entry is gone when
        /// its body is read (#1346), is not delivered and marks the
        /// request for an unconditional refetch (<see cref="RefetchRequired"/>, #485). 2xx/404/410: the stored entry
        /// is removed and the response streams to the caller through <see cref="CacheStoringHandler"/>, which tees
        /// it into the store when storable. Any other status is forwarded and the stored entry is kept (#461).
        /// The caller's OnRequestStart is deferred to that point because a 304 synthesizes its own lifecycle.
        /// Callbacks for one dispatch are sequential; the flags only order OnResponseError against them.
        /// </summary>
        private sealed class RevalidationHandler : IHttpHandler
        {
            private readonly CacheInterceptor _owner;
            private readonly IHttpHandler _inner;
            private readonly UHttpRequest _request;
            private readonly string _baseKey;
            private readonly CacheLookupResult _lookup;
            private readonly CancellationToken _cancellationToken;
            // RFC 9111 section 4.2.3 request_time of the conditional request: the handler is created right before
            // it is dispatched (#306).
            private readonly DateTime _requestTimeUtc;
            private int _transportRequestStarted;
            private int _innerRequestStarted;
            // The conditional request as the interceptors inside the cache sent it (last attempt or hop), and whether
            // any of them had another target than _request (#494, #495). Written by OnRequestStart, read by
            // OnResponseStartAsync of the same dispatch.
            private UHttpRequest _effectiveRequest;
            private int _effectiveTargetChanged;
            // Set by OnResponseStartAsync when a 304 does not select the stored entry; read by RevalidateAsync after
            // the dispatch completed.
            private int _refetchRequired;
            // Set by OnResponseError: the caller's lifecycle has ended (e.g. the mismatched 304's body disposal failed
            // and the safety wrapper reported it), so no refetch may start another one.
            private int _callerErrored;

            internal RevalidationHandler(
                CacheInterceptor owner,
                IHttpHandler inner,
                UHttpRequest request,
                string baseKey,
                CacheLookupResult lookup,
                CancellationToken cancellationToken)
            {
                _owner = owner ?? throw new ArgumentNullException(nameof(owner));
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _request = request ?? throw new ArgumentNullException(nameof(request));
                _baseKey = baseKey ?? throw new ArgumentNullException(nameof(baseKey));
                _lookup = lookup;
                _cancellationToken = cancellationToken;
                _requestTimeUtc = owner.GetUtcNow();
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                if (request != null)
                {
                    if (!CacheStoringHandler.IsSameTarget(request, _request.Method, _request.Uri))
                        Volatile.Write(ref _effectiveTargetChanged, 1);
                    Volatile.Write(ref _effectiveRequest, request);
                }

                Volatile.Write(ref _transportRequestStarted, 1);
            }

            /// <summary>
            /// True when the validation answer was a 304 for another representation and the caller's lifecycle is still
            /// unstarted and unended, so RevalidateAsync may refetch with the same handler.
            /// </summary>
            internal bool RefetchRequired =>
                Volatile.Read(ref _refetchRequired) != 0 &&
                Volatile.Read(ref _innerRequestStarted) == 0 &&
                Volatile.Read(ref _callerErrored) == 0;

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                if (statusCode == 304 && !NotModifiedSelectsStoredEntry(headers, _lookup.Entry.ETag))
                {
                    // RFC 9111 section 4.3.4: the 304 updates no stored response. The caller's lifecycle stays unstarted:
                    // RevalidateAsync drops the entry and refetches unconditionally once this dispatch has completed.
                    Volatile.Write(ref _refetchRequired, 1);
                    context.RecordEvent("CacheRevalidateValidatorMismatch");
                    return body != null ? body.DisposeAsync() : default;
                }

                if (statusCode == 304)
                {
                    // RFC 9111 section 4.2.3 response_time: the 304's header fields have arrived.
                    var responseTimeUtc = _owner.GetUtcNow();
                    return _lookup.Entry.IsMetadataOnly
                        ? CompleteWithStoredBodyAsync(headers, body, responseTimeUtc, context)
                        : CompleteNotModifiedAsync(headers, body, _lookup, responseTimeUtc, context);
                }

                // Every other branch starts the caller's lifecycle with the original (unconditional) request.
                Interlocked.Exchange(ref _innerRequestStarted, 1);
                context.UpdateRequest(_request);

                return _owner.CompleteModifiedRevalidationAsync(
                    _inner,
                    _request,
                    Volatile.Read(ref _effectiveRequest),
                    Volatile.Read(ref _effectiveTargetChanged) != 0,
                    context,
                    statusCode,
                    headers,
                    body,
                    _baseKey,
                    _lookup,
                    _requestTimeUtc,
                    _cancellationToken);
            }

            // #1346: only a 304 needs the stored body, so it is read now. The 304 validated the looked-up entry; when that
            // one is gone, replaced or unreadable there is nothing it may freshen (RFC 9111 section 4.3.4), and
            // RevalidateAsync refetches unconditionally, like after a 304 for another representation.
            private async ValueTask CompleteWithStoredBodyAsync(
                HttpHeaders headers,
                IResponseBodySource body,
                DateTime responseTimeUtc,
                RequestContext context)
            {
                // A 304 has no content (RFC 9110 section 15.4.5): release the transport body before touching storage.
                if (body != null)
                    await body.DisposeAsync().ConfigureAwait(false);

                var complete = await _owner.LoadCompleteEntryAsync(_baseKey, _lookup, _cancellationToken).ConfigureAwait(false);
                if (!IsSameStoredEntry(complete.Entry, _lookup.Entry))
                {
                    Volatile.Write(ref _refetchRequired, 1);
                    context.RecordEvent("CacheRevalidateEntryGone");
                    return;
                }

                await CompleteNotModifiedAsync(headers, null, complete, responseTimeUtc, context).ConfigureAwait(false);
            }

            private ValueTask CompleteNotModifiedAsync(
                HttpHeaders headers,
                IResponseBodySource body,
                CacheLookupResult lookup,
                DateTime responseTimeUtc,
                RequestContext context)
            {
                // The caller's lifecycle starts with the original (unconditional) request.
                Interlocked.Exchange(ref _innerRequestStarted, 1);
                context.UpdateRequest(_request);
                return _owner.CompleteNotModifiedRevalidationAsync(
                    CacheStatusHandler.ForNotModified(_inner),
                    _request,
                    Volatile.Read(ref _effectiveRequest),
                    context,
                    headers,
                    body,
                    _baseKey,
                    lookup,
                    _requestTimeUtc,
                    responseTimeUtc,
                    _cancellationToken);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Volatile.Write(ref _callerErrored, 1);
                context.UpdateRequest(_request);
                if (Volatile.Read(ref _transportRequestStarted) != 0 &&
                    Interlocked.Exchange(ref _innerRequestStarted, 1) == 0)
                {
                    _inner.OnRequestStart(_request, context);
                }

                _inner.OnResponseError(error, context);
            }
        }

        /// <summary>
        /// Consumer for background (stale-while-revalidate) revalidation (#464): reads a replacement only while its tee
        /// collects it for the store, and aborts it once it goes over a limit. Every other body (not storable, an answer
        /// that keeps the stored entry, a served entry) is disposed unread: nobody wants it, and the transport's bounded
        /// dispose drain gives the connection back or closes it.
        /// </summary>
        private sealed class BackgroundRevalidationSink : IHttpHandler
        {
            private const int ReadBufferBytes = 16 * 1024;

            private readonly CancellationToken _cancellationToken;

            internal BackgroundRevalidationSink(CancellationToken cancellationToken)
            {
                _cancellationToken = cancellationToken;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                if (body == null)
                    return;

                if (!(body is TeeBodySource tee))
                {
                    await body.DisposeAsync().ConfigureAwait(false);
                    return;
                }

                var completed = false;
                var buffer = ByteArrayPool.Rent(ReadBufferBytes);
                try
                {
                    while (tee.IsCollecting)
                    {
                        var read = await tee.ReadAsync(buffer.AsMemory(0, ReadBufferBytes), _cancellationToken)
                            .ConfigureAwait(false);
                        if (read == 0)
                        {
                            completed = true;
                            break;
                        }
                    }
                }
                catch
                {
                    tee.Abort();
                    throw;
                }
                finally
                {
                    ByteArrayPool.Return(buffer);
                }

                if (completed)
                    await tee.DisposeAsync().ConfigureAwait(false);
                else
                    tee.Abort();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
