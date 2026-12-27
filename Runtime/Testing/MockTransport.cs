using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Testing
{
    /// <summary>
    /// How much of a request body a mock transport captured (#1241). Read it from a captured request's
    /// <see cref="UHttpRequest.Metadata"/> under <see cref="MockTransport.CapturedBodyMetadataKey"/>; a
    /// captured request without that entry holds its whole body.
    /// </summary>
    public enum MockBodyCapture
    {
        /// <summary>The whole body was captured (or the request had none).</summary>
        Complete = 0,

        /// <summary>The body was longer than <see cref="MockTransport.MaxCapturedBodyBytes"/>; only its first bytes were captured.</summary>
        Truncated = 1,

        /// <summary>
        /// The body was not read: a one-shot (non-seekable) stream body, which the transport leaves for the
        /// response handler, or a body that could not be opened or read.
        /// </summary>
        NotCaptured = 2
    }

    /// <summary>
    /// Mock transport for unit testing interceptor and client behavior.
    /// Returns configurable responses without making real network calls.
    /// Thread-safe for concurrent use.
    /// </summary>
    /// <remarks>
    /// Like the real transport, a dispatch observes the caller's token (a cancelled token surfaces as
    /// <see cref="OperationCanceledException"/>, also when it fires before the response is delivered) and
    /// <see cref="UHttpRequest.Timeout"/> (a deadline that expires during a queued delay, the body read or the
    /// custom handler, or before delivery, is reported as <see cref="UHttpErrorType.Timeout"/>) (#1074).
    /// Differences from the real transport: no wire framing, so no HEAD/204/304 body suppression and no
    /// request validation; response bodies are delivered buffered; a one-shot stream request body is not
    /// read by the transport.
    /// Request capture keeps the last <see cref="CaptureCapacity"/> requests (oldest dropped) with at most
    /// <see cref="MaxCapturedBodyBytes"/> bytes of each stream, factory or file body; set
    /// <see cref="CaptureRequests"/> to false to keep none (#1076).
    /// </remarks>
    public class MockTransport : IHttpTransport
    {
        /// <summary>Default <see cref="CaptureCapacity"/>: captured requests kept before the oldest is dropped.</summary>
        public const int DefaultCaptureCapacity = 256;

        /// <summary>Default <see cref="MaxCapturedBodyBytes"/> (1 MiB).</summary>
        public const int DefaultMaxCapturedBodyBytes = 1024 * 1024;

        /// <summary>
        /// <see cref="UHttpRequest.Metadata"/> key of a captured request whose body was not captured whole; its
        /// value is the <see cref="MockBodyCapture"/> (<see cref="MockBodyCapture.Truncated"/> or
        /// <see cref="MockBodyCapture.NotCaptured"/>).
        /// </summary>
        public const string CapturedBodyMetadataKey = "turbohttp.testing.captured_body";

        private readonly Func<UHttpRequest, RequestContext, CancellationToken, ValueTask<UHttpResponse>> _fallbackHandler;

        // True for the asynchronous custom handlers, which can wait on the dispatch token; the status-code
        // and synchronous handlers cannot, so they get no deadline timer (only the pre-delivery check).
        private readonly bool _fallbackObservesToken;
        private readonly ConcurrentQueue<QueuedResponse> _queuedResponses = new ConcurrentQueue<QueuedResponse>();

        // Guarded by _captureLock; trimmed to _captureCapacity on every capture (#1076).
        private readonly object _captureLock = new object();
        private readonly Queue<UHttpRequest> _capturedRequests = new Queue<UHttpRequest>();
        private int _captureCapacity = DefaultCaptureCapacity;
        private int _maxCapturedBodyBytes = DefaultMaxCapturedBodyBytes;
        private int _captureEnabled = 1;
        private int _requestCount;
        private volatile UHttpRequest _lastRequest;
        private int _disposed;

        private sealed class QueuedResponse
        {
            public readonly HttpStatusCode StatusCode;
            public readonly HttpHeaders Headers;
            public readonly byte[] Body;
            public readonly UHttpError Error;
            public readonly TimeSpan Delay;

            public QueuedResponse(
                HttpStatusCode statusCode,
                HttpHeaders headers,
                byte[] body,
                UHttpError error,
                TimeSpan delay)
            {
                StatusCode = statusCode;
                Headers = headers?.Clone() ?? new HttpHeaders();
                Body = body != null ? (byte[])body.Clone() : null;
                Error = error;
                Delay = delay;
            }
        }

        /// <summary>
        /// Number of requests the transport dispatched (a dispatch whose token was already cancelled is not
        /// counted).
        /// </summary>
        public int RequestCount => Interlocked.CompareExchange(ref _requestCount, 0, 0);

        /// <summary>
        /// Snapshot of the most recent request captured by this transport (not updated while
        /// <see cref="CaptureRequests"/> is false).
        /// </summary>
        public UHttpRequest LastRequest => _lastRequest;

        /// <summary>
        /// Snapshots of the last <see cref="CaptureCapacity"/> captured requests in send order. A stream,
        /// factory or file body is read for the snapshot (at most <see cref="MaxCapturedBodyBytes"/> bytes);
        /// a snapshot whose body is incomplete carries <see cref="CapturedBodyMetadataKey"/>.
        /// </summary>
        public IReadOnlyList<UHttpRequest> CapturedRequests
        {
            get
            {
                lock (_captureLock)
                    return _capturedRequests.ToArray();
            }
        }

        /// <summary>
        /// Whether requests are captured into <see cref="CapturedRequests"/> and <see cref="LastRequest"/>.
        /// Default true; false keeps no request data and reads no body (<see cref="RequestCount"/> still
        /// counts). Requests captured before stay until <see cref="ClearCapturedRequests"/>.
        /// </summary>
        public bool CaptureRequests
        {
            get => Volatile.Read(ref _captureEnabled) != 0;
            set => Volatile.Write(ref _captureEnabled, value ? 1 : 0);
        }

        /// <summary>
        /// Most requests <see cref="CapturedRequests"/> keeps; the oldest is dropped first. Default
        /// <see cref="DefaultCaptureCapacity"/>. Lowering it drops the oldest captured requests at once.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
        public int CaptureCapacity
        {
            get
            {
                lock (_captureLock)
                    return _captureCapacity;
            }
            set
            {
                if (value <= 0)
                    throw new ArgumentOutOfRangeException(nameof(value), "Capture capacity must be > 0.");

                lock (_captureLock)
                {
                    _captureCapacity = value;
                    TrimCapturedRequests(value);
                }
            }
        }

        /// <summary>
        /// Most bytes of a stream, factory or file request body read into a captured request; a longer body
        /// is captured truncated (<see cref="MockBodyCapture.Truncated"/>). Buffered bodies are captured
        /// whole. Default <see cref="DefaultMaxCapturedBodyBytes"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public int MaxCapturedBodyBytes
        {
            get => Volatile.Read(ref _maxCapturedBodyBytes);
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), "Max captured body bytes must be >= 0.");
                Volatile.Write(ref _maxCapturedBodyBytes, value);
            }
        }

        /// <summary>
        /// Create a MockTransport that returns the specified status code with
        /// optional headers, body, and error.
        /// </summary>
        public MockTransport(
            HttpStatusCode statusCode = HttpStatusCode.OK,
            HttpHeaders headers = null,
            byte[] body = null,
            UHttpError error = null)
        {
            _fallbackHandler = (req, ctx, ct) => new ValueTask<UHttpResponse>(
                CreateResponse(statusCode, headers, body, error, req, ctx));
        }

        /// <summary>
        /// Create a MockTransport with the default 200 OK fallback either enabled or disabled.
        /// When disabled, dispatches with no queued response report a synthetic network error.
        /// </summary>
        public MockTransport(bool useDefaultFallback)
        {
            if (!useDefaultFallback)
                return;

            _fallbackHandler = (req, ctx, ct) => new ValueTask<UHttpResponse>(
                CreateResponse(HttpStatusCode.OK, null, null, null, req, ctx));
        }

        /// <summary>
        /// Create a MockTransport with a custom handler for advanced scenarios
        /// (e.g., fail first N requests, return different responses per request).
        /// </summary>
        public MockTransport(
            Func<UHttpRequest, RequestContext, CancellationToken, ValueTask<UHttpResponse>> handler,
            bool preferValueTaskHandler = true)
        {
            // Keeps Task-returning lambda call-sites from becoming ambiguous with the Task overload.
            _ = preferValueTaskHandler;
            _fallbackHandler = handler ?? throw new ArgumentNullException(nameof(handler));
            _fallbackObservesToken = true;
        }

        /// <summary>
        /// Create a MockTransport with a custom handler for advanced scenarios
        /// (e.g., fail first N requests, return different responses per request).
        /// </summary>
        public MockTransport(
            Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _fallbackHandler = (req, ctx, ct) => new ValueTask<UHttpResponse>(handler(req, ctx, ct));
            _fallbackObservesToken = true;
        }

        /// <summary>
        /// Create a MockTransport with a simplified custom handler (sync, no context).
        /// </summary>
        public MockTransport(Func<UHttpRequest, UHttpResponse> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _fallbackHandler = (req, ctx, ct) => new ValueTask<UHttpResponse>(handler(req));
        }

        /// <summary>
        /// Queue a deterministic response fixture.
        /// </summary>
        public void EnqueueResponse(
            HttpStatusCode statusCode = HttpStatusCode.OK,
            HttpHeaders headers = null,
            byte[] body = null,
            UHttpError error = null,
            TimeSpan? delay = null)
        {
            var effectiveDelay = delay ?? TimeSpan.Zero;
            if (effectiveDelay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delay), "Delay must be >= 0.");

            _queuedResponses.Enqueue(new QueuedResponse(
                statusCode,
                headers,
                body,
                error,
                effectiveDelay));
        }

        /// <summary>
        /// Queue a JSON response fixture using the project JSON facade.
        /// </summary>
        public void EnqueueJsonResponse<T>(
            T payload,
            HttpStatusCode statusCode = HttpStatusCode.OK,
            TimeSpan? delay = null)
        {
            var json = SerializeViaProjectJson(payload, typeof(T));
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "application/json");
            EnqueueResponse(
                statusCode,
                headers,
                Encoding.UTF8.GetBytes(json),
                error: null,
                delay: delay);
        }

        /// <summary>
        /// Queue a transport error fixture for deterministic failure-path tests.
        /// </summary>
        public void EnqueueError(
            UHttpError error,
            HttpStatusCode statusCode = HttpStatusCode.InternalServerError,
            HttpHeaders headers = null,
            byte[] body = null,
            TimeSpan? delay = null)
        {
            if (error == null) throw new ArgumentNullException(nameof(error));
            EnqueueResponse(statusCode, headers, body, error, delay);
        }

        /// <summary>
        /// Clear all queued response fixtures.
        /// </summary>
        public void ClearQueuedResponses()
        {
            while (_queuedResponses.TryDequeue(out _))
            {
            }
        }

        /// <summary>
        /// Clear captured request history.
        /// </summary>
        public void ClearCapturedRequests()
        {
            lock (_captureLock)
                _capturedRequests.Clear();
        }

        public async Task DispatchAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (context == null) throw new ArgumentNullException(nameof(context));
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();

            context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);
            var safeHandler = HandlerCallbackSafetyWrapper.Wrap(handler, context);

            // #1074: the request deadline, as the real transport enforces it (RawSocketTransport.DispatchAsync).
            var deadline = new DispatchDeadline(request, context, cancellationToken);
            try
            {
                Interlocked.Increment(ref _requestCount);
                if (CaptureRequests)
                {
                    if (HasStreamedBody(request))
                        await CaptureStreamedRequestAsync(request, context, deadline.Token()).ConfigureAwait(false);
                    else
                        RecordCapture(SnapshotRequest(request, null, context));
                }

                safeHandler.OnRequestStart(request, context);
                if (StopBeforeDelivery(safeHandler, request, context, deadline.Expired, cancellationToken))
                    return;

                if (_queuedResponses.TryDequeue(out var queued))
                {
                    if (queued.Delay > TimeSpan.Zero)
                    {
                        try
                        {
                            await Task.Delay(queued.Delay, deadline.Token()).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (deadline.Expired)
                        {
                            safeHandler.OnResponseError(RequestTimeoutError.Create(context.GetEffectiveTimeout(request)), context);
                            return;
                        }
                    }

                    if (StopBeforeDelivery(safeHandler, request, context, deadline.Expired, cancellationToken))
                        return;

                    await DriveHandlerAsync(safeHandler, queued, context).ConfigureAwait(false);
                    return;
                }

                if (_fallbackHandler == null)
                {
                    safeHandler.OnResponseError(
                        new UHttpException(new UHttpError(
                            UHttpErrorType.NetworkError,
                            "MockTransport: no queued response")),
                        context);
                    return;
                }

                UHttpResponse response = null;
                try
                {
                    var handlerToken = _fallbackObservesToken ? deadline.Token() : cancellationToken;
                    response = await _fallbackHandler(request, context, handlerToken).ConfigureAwait(false);
                    if (response == null)
                    {
                        safeHandler.OnResponseError(new UHttpException(
                            new UHttpError(
                                UHttpErrorType.Unknown,
                                "MockTransport produced a null response.")),
                            context);
                        return;
                    }

                    if (StopBeforeDelivery(safeHandler, request, context, deadline.Expired, cancellationToken))
                        return;

                    await DriveHandlerAsync(response, safeHandler, context).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) || deadline.Expired)
                {
                    // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                    // caught by a later one, which reported a cancellation as a handler error (#320).
                    if (ex is OperationCanceledException)
                    {
                        // The handler observed the deadline token (#1074).
                        safeHandler.OnResponseError(RequestTimeoutError.Create(context.GetEffectiveTimeout(request)), context);
                    }
                    else if (ex is UHttpException httpError)
                    {
                        if (httpError.HttpError != null && httpError.HttpError.Type == UHttpErrorType.Cancelled)
                            throw new OperationCanceledException(httpError.HttpError.Message, httpError, cancellationToken);

                        safeHandler.OnResponseError(httpError, context);
                    }
                    else
                    {
                        safeHandler.OnResponseError(new UHttpException(
                            new UHttpError(UHttpErrorType.Unknown, ex.Message, ex)), context);
                    }
                }
                finally
                {
                    response?.Dispose();
                }
            }
            finally
            {
                deadline.Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            ClearQueuedResponses();
            ClearCapturedRequests();
        }

        private static bool HasStreamedBody(UHttpRequest request)
        {
            return request?.Content != null && !request.Content.TryGetBufferedData(out _);
        }

        private async ValueTask CaptureStreamedRequestAsync(UHttpRequest request, RequestContext context, CancellationToken ct)
        {
            MockCapturedBody body;
            try
            {
                body = await MockRequestBodyReader.ReadAsync(request, MaxCapturedBodyBytes, readOneShot: false, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A body that fails or is cancelled while being read is not captured; a cancellation or
                // deadline is then reported by StopBeforeDelivery.
                body = new MockCapturedBody(request, null, MockBodyCapture.NotCaptured);
            }

            // MockHttpServer reuses a complete capture instead of reading the body again.
            context.SetState(MockRequestBodyReader.ContextStateKey, body);
            RecordCapture(SnapshotRequest(request, body, context));
        }

        private void RecordCapture(UHttpRequest snapshot)
        {
            _lastRequest = snapshot;
            lock (_captureLock)
            {
                _capturedRequests.Enqueue(snapshot);
                TrimCapturedRequests(_captureCapacity);
            }
        }

        // Caller holds _captureLock.
        private void TrimCapturedRequests(int capacity)
        {
            while (_capturedRequests.Count > capacity)
                _capturedRequests.Dequeue();
        }

        /// <summary>
        /// Checks the caller's token and the deadline before a response is delivered: throws
        /// <see cref="OperationCanceledException"/> for the caller's cancellation, reports
        /// <see cref="UHttpErrorType.Timeout"/> for an expired deadline and returns true (#1074).
        /// </summary>
        private static bool StopBeforeDelivery(
            IHttpHandler handler,
            UHttpRequest request,
            RequestContext context,
            bool deadlineExpired,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!deadlineExpired)
                return false;

            handler.OnResponseError(RequestTimeoutError.Create(context.GetEffectiveTimeout(request)), context);
            return true;
        }

        private static UHttpResponse CreateResponse(
            HttpStatusCode statusCode,
            HttpHeaders headers,
            byte[] body,
            UHttpError error,
            UHttpRequest request,
            RequestContext context)
        {
            return new UHttpResponse(
                statusCode,
                headers?.Clone() ?? new HttpHeaders(),
                body != null ? (byte[])body.Clone() : null,
                context?.Elapsed ?? TimeSpan.Zero,
                request,
                error != null ? WithStatusCode(error, statusCode) : null);
        }

        private static ValueTask DriveHandlerAsync(
            IHttpHandler handler,
            QueuedResponse response,
            RequestContext context)
        {
            if (response == null)
                throw new InvalidOperationException("MockTransport produced a null queued response.");

            if (response.Error != null)
            {
                handler.OnResponseError(new UHttpException(WithStatusCode(response.Error, response.StatusCode)), context);
                return default;
            }

            return handler.OnResponseStartAsync(
                (int)response.StatusCode,
                response.Headers,
                new BufferedResponseBodySource(response.Body ?? Array.Empty<byte>(), HttpHeaders.Empty),
                context);
        }

        private static ValueTask DriveHandlerAsync(
            UHttpResponse response,
            IHttpHandler handler,
            RequestContext context)
        {
            if (response == null)
                throw new InvalidOperationException("MockTransport produced a null response.");

            if (response.Error != null)
            {
                handler.OnResponseError(new UHttpException(response.Error), context);
                return default;
            }

            var headers = response.Headers?.Clone() ?? new HttpHeaders();
            var body = response.Body.IsEmpty
                ? ReadOnlyMemory<byte>.Empty
                : new ReadOnlyMemory<byte>(response.Body.ToArray());

            return handler.OnResponseStartAsync(
                (int)response.StatusCode,
                headers,
                new BufferedResponseBodySource(body, HttpHeaders.Empty),
                context);
        }

        private static UHttpError WithStatusCode(UHttpError error, HttpStatusCode statusCode)
        {
            if (error == null || error.StatusCode.HasValue)
                return error;

            return new UHttpError(error.Type, error.Message, error.InnerException, statusCode);
        }

        private static UHttpRequest SnapshotRequest(
            UHttpRequest request,
            MockCapturedBody body,
            RequestContext context)
        {
            if (request == null)
                return null;

            byte[] bodyCopy;
            if (body != null)
                bodyCopy = body.Bytes != null && body.Bytes.Length > 0 ? body.Bytes : null;
            else
                bodyCopy = request.Content.TryGetBufferedData(out var buffered) && !buffered.IsEmpty ? buffered.ToArray() : null;

            IReadOnlyDictionary<string, object> metadata = request.Metadata;
            if (body != null && body.State != MockBodyCapture.Complete)
            {
                var marked = new Dictionary<string, object>(StringComparer.Ordinal);
                if (metadata != null)
                {
                    foreach (var entry in metadata)
                        marked[entry.Key] = entry.Value;
                }

                marked[CapturedBodyMetadataKey] = body.State;
                metadata = marked;
            }

            return new UHttpRequest(
                request.Method,
                request.Uri,
                request.Headers,
                bodyCopy,
                context.GetEffectiveTimeout(request),
                metadata);
        }

        /// <summary>
        /// The request deadline of one dispatch (#1074). The timer (a CancellationTokenSource linked to the
        /// caller's token) is created only when the dispatch awaits something that can observe it; the
        /// pre-delivery check also compares the elapsed time, so a synchronous handler that overruns the
        /// deadline is reported as a timeout without a timer. Infinite timeouts and values beyond the timer
        /// range arm nothing, as RequestPreflight.IsTimerTimeout in the real transport.
        /// </summary>
        private struct DispatchDeadline
        {
            private readonly TimeSpan _timeout;
            private readonly long _startTimestamp;
            private readonly CancellationToken _callerToken;
            private CancellationTokenSource _timer;

            internal DispatchDeadline(UHttpRequest request, RequestContext context, CancellationToken callerToken)
            {
                var timeout = request != null ? context.GetEffectiveTimeout(request) : Timeout.InfiniteTimeSpan;
                _timeout = timeout > TimeSpan.Zero && timeout.TotalMilliseconds <= int.MaxValue
                    ? timeout
                    : TimeSpan.Zero;
                _startTimestamp = _timeout > TimeSpan.Zero ? Stopwatch.GetTimestamp() : 0;
                _callerToken = callerToken;
                _timer = null;
            }

            /// <summary>True when the deadline passed and the caller did not cancel.</summary>
            internal bool Expired =>
                _timeout > TimeSpan.Zero &&
                !_callerToken.IsCancellationRequested &&
                ((_timer != null && _timer.IsCancellationRequested) || Elapsed >= _timeout);

            private TimeSpan Elapsed => TimeSpan.FromTicks(
                (long)((Stopwatch.GetTimestamp() - _startTimestamp) * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));

            /// <summary>The caller's token, linked with the deadline when one is armed.</summary>
            internal CancellationToken Token()
            {
                if (_timeout <= TimeSpan.Zero)
                    return _callerToken;

                if (_timer == null)
                {
                    _timer = CancellationTokenSource.CreateLinkedTokenSource(_callerToken);
                    var remaining = _timeout - Elapsed;
                    if (remaining > TimeSpan.Zero)
                        _timer.CancelAfter(remaining);
                    else
                        _timer.Cancel();
                }

                return _timer.Token;
            }

            internal void Dispose()
            {
                _timer?.Dispose();
            }
        }

        private static string SerializeViaProjectJson(object payload, Type payloadType)
        {
            return ProjectJsonBridge.Serialize(
                payload,
                payloadType,
                requiredBy: "MockTransport.EnqueueJsonResponse(...)");
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(MockTransport));
        }
    }

    /// <summary>The bytes of a request body a mock read, and how much of it (#1241).</summary>
    internal sealed class MockCapturedBody
    {
        internal MockCapturedBody(UHttpRequest request, byte[] bytes, MockBodyCapture state)
        {
            Request = request;
            Bytes = bytes;
            State = state;
        }

        /// <summary>The request whose body was read; a shared capture is reused only for the same request.</summary>
        internal UHttpRequest Request { get; }

        /// <summary>The captured bytes (a prefix when truncated); null when not captured.</summary>
        internal byte[] Bytes { get; }

        internal MockBodyCapture State { get; }
    }

    /// <summary>Reads a request body for MockTransport capture and MockHttpServer matching (#1241).</summary>
    internal static class MockRequestBodyReader
    {
        /// <summary>RequestContext state key under which MockTransport shares the body it captured.</summary>
        internal const string ContextStateKey = "TurboHTTP.Testing.CapturedRequestBody";

        private const int ChunkSize = 16 * 1024;

        /// <summary>
        /// Copies a buffered body whole; reads a stream, factory or file body through its read session, at
        /// most <paramref name="maxBytes"/> bytes (the rest is not read). A one-shot body is read only when
        /// <paramref name="readOneShot"/>, since reading it consumes it. A body that cannot be opened or read
        /// is <see cref="MockBodyCapture.NotCaptured"/>; a failure while <paramref name="ct"/> is cancelled
        /// propagates.
        /// </summary>
        internal static async ValueTask<MockCapturedBody> ReadAsync(
            UHttpRequest request,
            int maxBytes,
            bool readOneShot,
            CancellationToken ct)
        {
            var content = request.Content;
            if (content == null)
                return new MockCapturedBody(request, Array.Empty<byte>(), MockBodyCapture.Complete);

            if (content.TryGetBufferedData(out var buffered))
            {
                return new MockCapturedBody(
                    request,
                    buffered.IsEmpty ? Array.Empty<byte>() : buffered.ToArray(),
                    MockBodyCapture.Complete);
            }

            if (!readOneShot && content.Replayability == RequestBodyReplayability.NonReplayable)
                return new MockCapturedBody(request, null, MockBodyCapture.NotCaptured);

            try
            {
                using (var session = await content.OpenReadSessionAsync(ct).ConfigureAwait(false))
                    return await ReadSessionAsync(request, session, maxBytes, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Disposed body, a second concurrent session, a one-shot body already consumed, or a
                // faulting stream: the body is reported as not captured.
                return new MockCapturedBody(request, null, MockBodyCapture.NotCaptured);
            }
        }

        private static async ValueTask<MockCapturedBody> ReadSessionAsync(
            UHttpRequest request,
            RequestBodyReadSession session,
            int maxBytes,
            CancellationToken ct)
        {
            // One byte past the limit tells a body of exactly maxBytes from a longer one.
            long limit = (long)maxBytes + 1;
            var chunk = ArrayPool<byte>.Shared.Rent((int)Math.Min(ChunkSize, limit));
            try
            {
                var initialCapacity = session.ContentLength.HasValue && session.ContentLength.Value <= maxBytes
                    ? (int)session.ContentLength.Value
                    : 0;
                using (var output = new MemoryStream(initialCapacity))
                {
                    while (true)
                    {
                        var toRead = (int)Math.Min(chunk.Length, limit - output.Length);
                        var read = await session.ReadAsync(new Memory<byte>(chunk, 0, toRead), ct).ConfigureAwait(false);
                        if (read <= 0)
                            return new MockCapturedBody(request, output.ToArray(), MockBodyCapture.Complete);

                        output.Write(chunk, 0, read);
                        if (output.Length > maxBytes)
                        {
                            var prefix = new byte[maxBytes];
                            Buffer.BlockCopy(output.GetBuffer(), 0, prefix, 0, maxBytes);
                            return new MockCapturedBody(request, prefix, MockBodyCapture.Truncated);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }
    }
}
