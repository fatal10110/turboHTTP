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
            for (int i = 0; i < invalidationTargets.Count; i++)
                await InvalidateUriAsync(invalidationTargets[i], partitionToken, cancellationToken).ConfigureAwait(false);

            context.RecordEvent("CacheInvalidated", new Dictionary<string, object>
            {
                { "uri", UrlRedaction.RedactUrl(NormalizeUri(requestUri)) },
                { "count", invalidationTargets.Count }
            });
        }

        private async ValueTask CompleteNotModifiedRevalidationAsync(
            IHttpHandler handler,
            UHttpRequest request,
            RequestContext context,
            HttpHeaders notModifiedHeaders,
            IResponseBodySource body,
            string baseKey,
            CacheLookupResult lookup,
            DateTime requestTimeUtc,
            CancellationToken cancellationToken)
        {
            // RFC 9111 section 4.2.3 response_time: the 304's header fields have arrived.
            var responseTimeUtc = GetUtcNow();

            // A 304 has no content (RFC 9110 section 15.4.5): release the transport body before touching storage.
            if (body != null)
                await body.DisposeAsync().ConfigureAwait(false);

            context.RecordEvent("CacheRevalidateNotModified");

            // RFC 9111 section 4.3.4: freshen the stored response with the 304's header fields.
            var merged = MergeNotModifiedEntry(
                request,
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
                    if (!string.Equals(lookup.StorageKey, merged.Entry.Key, StringComparison.Ordinal))
                        await ReplaceStoredEntryAsync(baseKey, merged, lookup.StorageKey, cancellationToken).ConfigureAwait(false);
                    else
                        await StorePreparedEntryQueuedAsync(baseKey, merged, cancellationToken).ConfigureAwait(false);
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
                await RemoveStoredEntryAsync(baseKey, lookup.StorageKey, cancellationToken).ConfigureAwait(false);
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
            context.RecordEvent("CacheRevalidateModified");

            try
            {
                // RFC 9111 section 4.3.3: the new response is authoritative and the stored one is no longer
                // valid. The replacement (when storable) is stored by CacheStoringHandler after its body
                // completes; storage is keyed by baseKey, so the queued removal runs before that store.
                await RemoveStoredEntryAsync(baseKey, lookup.StorageKey, cancellationToken).ConfigureAwait(false);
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
            var storingHandler = new CacheStoringHandler(handler, this, request, baseKey, context, requestTimeUtc);
            storingHandler.OnRequestStart(request, context);
            // The caller's lifecycle starts with the original request; the storage guards use the conditional
            // request as it was sent (#495) and nothing is stored when it went to another target (#494).
            if (effectiveRequest != null)
                storingHandler.CaptureEffectiveRequest(effectiveRequest);
            if (effectiveTargetChanged)
                storingHandler.MarkTargetChanged();
            await storingHandler.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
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
        /// stored entry is served. Any other status: the stored entry is removed and the response streams to
        /// the caller through <see cref="CacheStoringHandler"/>, which tees it into the store when storable.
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

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                // Both branches start the caller's lifecycle with the original (unconditional) request.
                Interlocked.Exchange(ref _innerRequestStarted, 1);
                context.UpdateRequest(_request);

                if (statusCode == 304)
                {
                    return _owner.CompleteNotModifiedRevalidationAsync(
                        _inner,
                        _request,
                        context,
                        headers,
                        body,
                        _baseKey,
                        _lookup,
                        _requestTimeUtc,
                        _cancellationToken);
                }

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

            public void OnResponseError(UHttpException error, RequestContext context)
            {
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
        /// Consumer for background (stale-while-revalidate) revalidation: reads a streamed replacement to its
        /// natural end so the tee stores it, bounded by the cacheable body size; anything larger is aborted.
        /// </summary>
        private sealed class BackgroundRevalidationSink : IHttpHandler
        {
            private const int ReadBufferBytes = 16 * 1024;

            private readonly long _maxBodyBytes;
            private readonly CancellationToken _cancellationToken;

            internal BackgroundRevalidationSink(long maxBodyBytes, CancellationToken cancellationToken)
            {
                _maxBodyBytes = maxBodyBytes;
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

                if (body.TryGetBufferedData(out _))
                {
                    await body.DisposeAsync().ConfigureAwait(false);
                    return;
                }

                var completed = false;
                var buffer = ByteArrayPool.Rent(ReadBufferBytes);
                try
                {
                    long total = 0;
                    while (true)
                    {
                        var read = await body.ReadAsync(buffer.AsMemory(0, ReadBufferBytes), _cancellationToken)
                            .ConfigureAwait(false);
                        if (read == 0)
                        {
                            completed = true;
                            break;
                        }

                        total += read;
                        if (total > _maxBodyBytes)
                            break;
                    }
                }
                catch
                {
                    body.Abort();
                    throw;
                }
                finally
                {
                    ByteArrayPool.Return(buffer);
                }

                if (completed)
                    await body.DisposeAsync().ConfigureAwait(false);
                else
                    body.Abort();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
