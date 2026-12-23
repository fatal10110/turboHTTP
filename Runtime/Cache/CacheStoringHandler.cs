using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Cache
{
    internal sealed class CacheStoringHandler : IHttpHandler
    {
        private readonly IHttpHandler _inner;
        private readonly CacheInterceptor _owner;
        // Snapshot of the request the cache looked up (method, target and headers at lookup time).
        private readonly HttpMethod _requestMethod;
        private readonly Uri _requestUri;
        private readonly HttpHeaders _requestHeaders;
        private readonly string _baseKey;
        private readonly long _maxCacheableResponseBodyBytes;
        // The storage's own body limit when it is the smaller one, else long.MaxValue (#1725).
        private readonly long _maxStorageBodyBytes;
        // RFC 9111 section 4.2.3 request_time: when the request that elicits the response was sent (#306).
        private readonly DateTime _requestTimeUtc;

        // The effective request: what the interceptors inside the cache actually sent (#494, #495). Written by
        // OnRequestStart (once per attempt or redirect hop dispatched inside the cache) and read by
        // OnResponseStartAsync of the same dispatch, which the transport calls after OnRequestStart; Volatile for
        // the ARM64 and 32-bit IL2CPP memory models. _effectiveHeaders stays null when OnRequestStart never ran.
        private HttpHeaders _effectiveHeaders;
        // 1 once any request sent inside the cache had another method or target URI than the looked-up one
        // (a redirect hop, a URI rewrite): the response is not the looked-up resource's and is never stored.
        private int _targetChanged;

        /// <param name="requestTimeUtc">
        /// When the request was sent. Null means now: the handler is created right before the request is dispatched.
        /// A handler created after the response arrived (200 after revalidation) passes the time captured before
        /// the conditional request was sent.
        /// </param>
        internal CacheStoringHandler(
            IHttpHandler inner,
            CacheInterceptor owner,
            UHttpRequest request,
            string baseKey,
            DateTime? requestTimeUtc = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            _requestMethod = request.Method;
            _requestUri = request.Uri;
            _requestHeaders = request.Headers.Clone();
            _baseKey = baseKey ?? throw new ArgumentNullException(nameof(baseKey));
            _maxCacheableResponseBodyBytes = owner.MaxCacheableResponseBodyBytes;
            _maxStorageBodyBytes = owner.MaxStorageBodyBytes;
            _requestTimeUtc = requestTimeUtc ?? owner.GetUtcNow();
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            CaptureEffectiveRequest(request);
            _inner.OnRequestStart(request, context);
        }

        /// <summary>
        /// Records the request as it left the pipeline. Interceptors inside the cache may copy and change the
        /// request (add credentials, follow a redirect), so the storage guards and the Vary key must use this
        /// request rather than the one the cache looked up (RFC 9111 sections 3, 3.5 and 4.1; #494, #495).
        /// </summary>
        internal void CaptureEffectiveRequest(UHttpRequest request)
        {
            if (request == null)
                return;

            if (!IsSameTarget(request, _requestMethod, _requestUri))
                MarkTargetChanged();

            // Cloned: the request may be mutated or returned to a pool once this hop completes.
            Volatile.Write(ref _effectiveHeaders, request.Headers.Clone());
        }

        /// <summary>A request sent inside the cache had another target than the looked-up one (#494).</summary>
        internal void MarkTargetChanged()
        {
            Volatile.Write(ref _targetChanged, 1);
        }

        /// <summary>True when <paramref name="request"/> has the looked-up method and target URI.</summary>
        internal static bool IsSameTarget(UHttpRequest request, HttpMethod method, Uri uri)
        {
            if (request.Method != method)
                return false;

            var effective = request.Uri;
            if (ReferenceEquals(effective, uri))
                return true;

            return effective != null && uri != null &&
                   string.Equals(effective.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal);
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            // The consumer owns the received headers, as without a cache; only a response to store is copied (#488).
            headers = headers ?? new HttpHeaders();
            // #494: a response to another target (a redirect followed inside the cache) is not the looked-up
            // resource's response, so it is delivered but never stored under the looked-up key.
            if (Volatile.Read(ref _targetChanged) != 0 ||
                !CacheInterceptor.ShouldConsiderForStorage(_requestMethod, statusCode))
            {
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            if (body == null)
            {
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            if (body.Length.HasValue && body.Length.Value > _maxCacheableResponseBodyBytes)
            {
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            // RFC 9111 section 4.2.3 response_time: the headers have arrived.
            var responseTimeUtc = _owner.GetUtcNow();
            // #495: the storage guards and the Vary key use the effective request; the lookup-time headers go along
            // so the store is refused when a Vary-nominated header differs between the two.
            var effectiveHeaders = Volatile.Read(ref _effectiveHeaders);
            var storeRequestHeaders = effectiveHeaders ?? _requestHeaders;
            var lookupRequestHeaders = effectiveHeaders != null ? _requestHeaders : null;
            // #492: a response its header fields rule out keeps its own body: no tee, no copy, no background store.
            if (!FieldsAllowStorage(statusCode, headers, storeRequestHeaders, lookupRequestHeaders, responseTimeUtc))
            {
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            var isBuffered = body.TryGetBufferedData(out var buffered);
            var bodyLength = isBuffered ? buffered.Length : GetContentLength(_requestMethod, statusCode, body);
            if (bodyLength.HasValue && bodyLength.Value > _maxStorageBodyBytes)
            {
                // #1725: the storage would drop this entry, so the body is not collected. What the response supersedes
                // leaves the storage all the same: it must not be served after this newer response (RFC 9111 section 4).
                _owner.QueueSupersededRemoval(
                    _requestMethod,
                    _requestUri,
                    storeRequestHeaders,
                    _baseKey,
                    statusCode,
                    headers.Clone(),
                    responseTimeUtc,
                    _requestTimeUtc,
                    lookupRequestHeaders);
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                return;
            }

            if (isBuffered)
            {
                if ((long)buffered.Length > _maxCacheableResponseBodyBytes)
                {
                    await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                    return;
                }

                // A fully buffered body has its trailers already (#155). Read them before the consumer can
                // consume or dispose the body; when they cannot be read the response is delivered but not stored.
                HttpHeaders trailersToStore;
                CacheStoreBody bodyToStore;
                try
                {
                    var trailers = await body.GetTrailersAsync(CancellationToken.None).ConfigureAwait(false);
                    trailersToStore = trailers == null || trailers.Count == 0 ? null : trailers.Clone();
                    // The entry's own array (#492), copied before the consumer can return the buffered memory to a pool.
                    bodyToStore = CacheStoreBody.FromOwnedArray(buffered.ToArray());
                }
                catch (Exception ex)
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Response not stored: body or trailers unavailable", ex);
                    await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                    return;
                }

                // The consumer owns headers (UHttpResponse.Headers) and may mutate them while the background
                // store runs; the store gets its own copy, taken before the consumer sees the headers (#61).
                var headersToStore = headers.Clone();
                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);

                try
                {
                    _owner.QueueStoreResponse(
                        _requestMethod,
                        _requestUri,
                        storeRequestHeaders,
                        _baseKey,
                        statusCode,
                        headersToStore,
                        bodyToStore,
                        trailersToStore,
                        responseTimeUtc,
                        _requestTimeUtc,
                        lookupRequestHeaders);
                }
                catch (Exception ex)
                {
                    TurboDiagnostics.Log("[TurboHTTP][Cache] Failed to queue cache store", ex);
                }

                return;
            }

            // The tee keeps its own copy of the response headers, taken before the consumer sees them (#61). The request
            // headers are this handler's snapshots, which nothing changes.
            var tee = new TeeBodySource(
                body,
                _owner,
                _requestMethod,
                _requestUri,
                storeRequestHeaders,
                _baseKey,
                statusCode,
                headers.Clone(),
                responseTimeUtc,
                _requestTimeUtc,
                _maxCacheableResponseBodyBytes,
                lookupRequestHeaders,
                _maxStorageBodyBytes);

            await _inner.OnResponseStartAsync(statusCode, headers, tee, context).ConfigureAwait(false);
        }

        // The announced length of the content, or null when it is unknown. RFC 9110 sections 9.3.2, 15.3.5, 15.4.5: HEAD,
        // 204 and 304 responses have no content whatever Content-Length says.
        internal static long? GetContentLength(HttpMethod requestMethod, int statusCode, IResponseBodySource body)
        {
            return requestMethod == HttpMethod.HEAD || statusCode == 204 || statusCode == 304 ? null : body.Length;
        }

        private bool FieldsAllowStorage(
            int statusCode,
            HttpHeaders responseHeaders,
            HttpHeaders requestHeaders,
            HttpHeaders lookupRequestHeaders,
            DateTime responseTimeUtc)
        {
            try
            {
                return _owner.FieldsAllowStorage(
                    requestHeaders,
                    lookupRequestHeaders,
                    statusCode,
                    responseHeaders,
                    responseTimeUtc,
                    _requestTimeUtc);
            }
            catch (Exception ex)
            {
                // A failed evaluation costs the store, never the response, as when it ran in the background store.
                TurboDiagnostics.Log("[TurboHTTP][Cache] Response not stored: header evaluation failed", ex);
                return false;
            }
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            _inner.OnResponseError(error, context);
        }
    }

    internal sealed class TeeBodySource : IResponseBodySource
    {
        private static readonly TimeSpan TrailerLoadTimeout = TimeSpan.FromSeconds(2);

        private readonly IResponseBodySource _inner;
        private readonly CacheInterceptor _owner;
        private readonly HttpMethod _requestMethod;
        private readonly Uri _requestUri;
        private readonly HttpHeaders _requestHeaders;
        // Lookup-time request headers when they may differ from _requestHeaders (the effective request), else null (#495).
        private readonly HttpHeaders _lookupRequestHeaders;
        private readonly string _baseKey;
        private readonly int _statusCode;
        private readonly HttpHeaders _responseHeaders;
        private readonly DateTime _responseTimeUtc;
        private readonly DateTime _requestTimeUtc;
        private readonly long _maxCacheableResponseBodyBytes;
        // As CacheStoringHandler._maxStorageBodyBytes: reached only by a body of unknown length.
        private readonly long _maxStorageBodyBytes;
        // Body length the inner source announced (Content-Length), or null when unknown or when the response has
        // no content by definition. A naturally ended body of another length is not stored (#496).
        private readonly long? _expectedBodyLength;

        // Single owner (#497): the field holds the accumulator only while no Write is in flight. Accumulate takes it
        // out of the field for the Write and publishes it back afterwards; Abort, DisposeAsync and the store detach
        // set _accumulatorDetached and dispose only what they take out of the field. Whoever takes it out disposes
        // (or detaches) it exactly once, so pooled segments are never returned while a Write copies into them.
        private IStreamingCacheAccumulator _accumulator;
        private int _accumulatorDetached;
        // Written by the reader only (Accumulate); Volatile for the 64-bit field on 32-bit IL2CPP.
        private long _accumulatedBytes;
        private HttpHeaders _trailers;
        // Copy for the store, taken before the consumer receives _trailers (#61/#155); null when there are none.
        private HttpHeaders _trailersToStore;
        private int _trailersLoaded;
        private int _completedNaturally;
        private int _aborted;
        private int _disposed;

        /// <remarks>The header collections are handed over: the caller must not change them again (#488).</remarks>
        internal TeeBodySource(
            IResponseBodySource inner,
            CacheInterceptor owner,
            HttpMethod requestMethod,
            Uri requestUri,
            HttpHeaders requestHeaders,
            string baseKey,
            int statusCode,
            HttpHeaders responseHeaders,
            DateTime responseTimeUtc,
            DateTime requestTimeUtc,
            long maxCacheableResponseBodyBytes,
            HttpHeaders lookupRequestHeaders = null,
            long maxStorageBodyBytes = long.MaxValue)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _requestMethod = requestMethod;
            _requestUri = requestUri ?? throw new ArgumentNullException(nameof(requestUri));
            _requestHeaders = requestHeaders ?? new HttpHeaders();
            _lookupRequestHeaders = lookupRequestHeaders;
            _baseKey = baseKey ?? throw new ArgumentNullException(nameof(baseKey));
            _statusCode = statusCode;
            _responseHeaders = responseHeaders ?? new HttpHeaders();
            _responseTimeUtc = responseTimeUtc;
            _requestTimeUtc = requestTimeUtc;
            if (maxCacheableResponseBodyBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxCacheableResponseBodyBytes));

            _maxCacheableResponseBodyBytes = maxCacheableResponseBodyBytes;
            _maxStorageBodyBytes = maxStorageBodyBytes;
            _expectedBodyLength = CacheStoringHandler.GetContentLength(requestMethod, statusCode, inner);
            _accumulator = owner.CreateStreamingAccumulator(_expectedBodyLength);
        }

        public long? Length => _inner.Length;

        /// <summary>False once nothing can be stored any more: the body went over a limit or past its announced length,
        /// or was aborted. Read between reads, by the reader: a read in flight may hold the accumulator.</summary>
        internal bool IsCollecting => Volatile.Read(ref _accumulator) != null;

        public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = default;
            return false;
        }

        public bool TryDetachBufferedBody(out DetachedBufferedBody body)
        {
            body = default;
            return false;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            ThrowIfDisposed();

            try
            {
                var read = await _inner.ReadAsync(destination, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    // A read into an empty destination returns 0 without reaching the end of the body (#496).
                    if (!destination.IsEmpty)
                        Volatile.Write(ref _completedNaturally, 1);

                    return 0;
                }

                Accumulate(destination.Slice(0, read).Span);
                return read;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Abort();
                throw;
            }
        }

        public async ValueTask DrainAsync(CancellationToken ct)
        {
            ThrowIfDisposed();

            byte[] rented = null;
            try
            {
                rented = ByteArrayPool.Rent(16 * 1024);
                while (await ReadAsync(rented, ct).ConfigureAwait(false) != 0)
                {
                }
            }
            finally
            {
                if (rented != null)
                    ByteArrayPool.Return(rented);
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) != 0)
                return;

            DetachAccumulator();
            _inner.Abort();
        }

        public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
        {
            ThrowIfDisposed();

            if (Volatile.Read(ref _trailersLoaded) != 0)
                return _trailers ?? HttpHeaders.Empty;

            // Before the end of the body the inner source drains the unread rest itself, past this tee, so the
            // accumulated bytes would be a prefix of the body. RFC 9111 section 3.3: an incomplete response is not
            // stored as a complete one, so the accumulator is dropped (#496). A body already read to its announced
            // length has nothing left to drain and stays cacheable.
            if (Volatile.Read(ref _completedNaturally) == 0 &&
                !(_expectedBodyLength.HasValue && Volatile.Read(ref _accumulatedBytes) == _expectedBodyLength.Value))
            {
                DetachAccumulator();
            }

            try
            {
                SetLoadedTrailers(await _inner.GetTrailersAsync(ct).ConfigureAwait(false));
                return _trailers ?? HttpHeaders.Empty;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Abort();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                if (Volatile.Read(ref _aborted) == 0 &&
                    Volatile.Read(ref _completedNaturally) != 0 &&
                    Volatile.Read(ref _accumulator) != null &&
                    BodyMatchesAnnouncedLength() &&
                    await EnsureTrailersLoadedForStoreAsync().ConfigureAwait(false))
                {
                    if (!TryDetachAccumulatorForStore(out var bodyToStore))
                        return;

                    var queued = false;
                    try
                    {
                        _owner.QueueStoreResponse(
                            _requestMethod,
                            _requestUri,
                            _requestHeaders,
                            _baseKey,
                            _statusCode,
                            _responseHeaders,
                            bodyToStore,
                            _trailersToStore,
                            _responseTimeUtc,
                            _requestTimeUtc,
                            _lookupRequestHeaders);
                        queued = true;
                    }
                    catch (Exception ex)
                    {
                        TurboDiagnostics.Log("[TurboHTTP][Cache] Failed to queue cache store", ex);
                    }
                    finally
                    {
                        if (!queued)
                            bodyToStore.Dispose();
                    }
                }
            }
            finally
            {
                DetachAccumulator();
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
        }

        private void Accumulate(ReadOnlySpan<byte> chunk)
        {
            if (chunk.IsEmpty)
                return;

            // Take the accumulator out of the field for the Write: a concurrent Abort/DisposeAsync then finds the
            // field empty and leaves the dispose to this thread (#497).
            var accumulator = Interlocked.Exchange(ref _accumulator, null);
            if (accumulator == null)
                return;

            var accumulatedBytes = _accumulatedBytes;
            // #1725: the storage would drop the entry; only what the response supersedes is still removed. A known length
            // was checked before this tee was built. Runs once: the accumulator is gone afterwards. First, because this limit
            // is the smaller one: a chunk may cross both.
            if (!_expectedBodyLength.HasValue && accumulatedBytes > _maxStorageBodyBytes - chunk.Length)
            {
                Interlocked.Exchange(ref _accumulatorDetached, 1);
                accumulator.Dispose();
                _owner.QueueSupersededRemoval(
                    _requestMethod,
                    _requestUri,
                    _requestHeaders,
                    _baseKey,
                    _statusCode,
                    _responseHeaders,
                    _responseTimeUtc,
                    _requestTimeUtc,
                    _lookupRequestHeaders);
                return;
            }

            if (accumulatedBytes > _maxCacheableResponseBodyBytes - chunk.Length)
            {
                Interlocked.Exchange(ref _accumulatorDetached, 1);
                accumulator.Dispose();
                return;
            }

            // Past the announced length the body can no longer match it (#496), and an exact-size accumulator has no
            // room for the rest (#492).
            if (_expectedBodyLength.HasValue && accumulatedBytes > _expectedBodyLength.Value - chunk.Length)
            {
                Interlocked.Exchange(ref _accumulatorDetached, 1);
                accumulator.Dispose();
                LogLengthMismatch();
                return;
            }

            Exception writeError = null;
            try
            {
                accumulator.Write(chunk);
            }
            catch (Exception ex)
            {
                writeError = ex;
            }

            if (writeError != null)
            {
                TurboDiagnostics.Log("[TurboHTTP][Cache] Tee accumulator detached after write failure", writeError);
                Interlocked.Exchange(ref _accumulatorDetached, 1);
                accumulator.Dispose();
                return;
            }

            Volatile.Write(ref _accumulatedBytes, accumulatedBytes + chunk.Length);

            // Publish it back, then re-check: a detach that ran during the Write found the field empty. Both sides
            // use full fences (Interlocked), so at least one of them sees the other and exactly one disposes.
            Interlocked.Exchange(ref _accumulator, accumulator);
            if (Volatile.Read(ref _accumulatorDetached) != 0)
                Interlocked.Exchange(ref _accumulator, null)?.Dispose();
        }

        private bool BodyMatchesAnnouncedLength()
        {
            if (!_expectedBodyLength.HasValue || Volatile.Read(ref _accumulatedBytes) == _expectedBodyLength.Value)
                return true;

            LogLengthMismatch();
            return false;
        }

        private static void LogLengthMismatch()
        {
            TurboDiagnostics.Log("[TurboHTTP][Cache] Response not stored: body length differs from Content-Length");
        }

        private async ValueTask<bool> EnsureTrailersLoadedForStoreAsync()
        {
            if (Volatile.Read(ref _trailersLoaded) != 0)
                return true;

            CancellationTokenSource timeoutCts = null;
            try
            {
                timeoutCts = new CancellationTokenSource();
                var loading = _inner.GetTrailersAsync(timeoutCts.Token);
                // The body has ended, so the trailers are normally there: only a source still waiting for them needs
                // the timer (#488).
                if (!loading.IsCompleted)
                    timeoutCts.CancelAfter(TrailerLoadTimeout);

                SetLoadedTrailers(await loading.ConfigureAwait(false));
                return true;
            }
            catch
            {
                Abort();
                return false;
            }
            finally
            {
                timeoutCts?.Dispose();
            }
        }

        private void SetLoadedTrailers(HttpHeaders trailers)
        {
            _trailers = trailers;
            _trailersToStore = trailers == null || trailers.Count == 0 ? null : trailers.Clone();
            Volatile.Write(ref _trailersLoaded, 1);
        }

        private void DetachAccumulator()
        {
            // The flag first: a Write in flight holds the accumulator and disposes it when it sees the flag.
            Interlocked.Exchange(ref _accumulatorDetached, 1);
            Interlocked.Exchange(ref _accumulator, null)?.Dispose();
        }

        private bool TryDetachAccumulatorForStore(out CacheStoreBody body)
        {
            body = default;
            Interlocked.Exchange(ref _accumulatorDetached, 1);
            var accumulator = Interlocked.Exchange(ref _accumulator, null);
            if (accumulator == null)
                return false;

            try
            {
                body = accumulator.DetachBuffer();
                return true;
            }
            finally
            {
                accumulator.Dispose();
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(TeeBodySource));
        }
    }
}
