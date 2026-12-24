#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>Response whose body is read as a stream. The caller owns it and must dispose it to release the connection; disposing also ends any unread body.</summary>
    public sealed class UHttpStreamingResponse : IAsyncDisposable, IDisposable
    {
        private readonly IResponseBodySource _bodySource;
        private readonly ResponseBodyStream _body;
        private readonly UHttpRequest _request;
        // Guards _onDispose, _runningContext and _elapsedTime.
        private readonly object _gate = new object();
        private Action _onDispose;
        // The clock of ElapsedTime while the response is being received; null once _elapsedTime holds the final value.
        private RequestContext _runningContext;
        private TimeSpan _elapsedTime;
        private int _disposed;
#if DEBUG || UNITY_EDITOR
        private static int s_undisposedFinalizedCount;
#endif

        /// <summary>
        /// Creates a streaming response over <paramref name="bodySource"/>; null <paramref name="headers"/> become empty
        /// headers. It belongs to no send: <see cref="Request"/> is null and <see cref="ElapsedTime"/> is zero.
        /// </summary>
        public UHttpStreamingResponse(
            HttpStatusCode statusCode,
            HttpHeaders headers,
            IResponseBodySource bodySource)
        {
            StatusCode = statusCode;
            Headers = headers ?? new HttpHeaders();
            _bodySource = bodySource ?? throw new ArgumentNullException(nameof(bodySource));
            _body = new ResponseBodyStream(this);
        }

        /// <summary>
        /// Creates the response of a send: <paramref name="request"/> is the request that produced it, and the clock of
        /// <paramref name="context"/> gives <see cref="ElapsedTime"/>. A response without content is complete at its
        /// headers, so its time is final here: no caller has a reason to read a body that cannot exist.
        /// </summary>
        internal UHttpStreamingResponse(
            HttpStatusCode statusCode,
            HttpHeaders headers,
            IResponseBodySource bodySource,
            UHttpRequest request,
            RequestContext context)
            : this(statusCode, headers, bodySource)
        {
            _request = request ?? throw new ArgumentNullException(nameof(request));
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            // The status and method come first: HTTP/2 reports the content-length field as the length, which for a HEAD
            // or 304 response is the length of the GET body.
            if (NeverHasContent(request.Method, (int)statusCode) || bodySource.Length == 0)
                _elapsedTime = context.Elapsed;
            else
                _runningContext = context;
        }

        /// <summary>The HTTP status code.</summary>
        public HttpStatusCode StatusCode { get; }

        /// <summary>The response header fields.</summary>
        public HttpHeaders Headers { get; }

        /// <summary>The body stream; it is closed when the response is disposed.</summary>
        public ResponseBodyStream Body => _body;

        /// <summary>
        /// The time from the start of the request until the response was received, body included, as for
        /// <see cref="UHttpResponse.ElapsedTime"/>.
        /// </summary>
        /// <remarks>
        /// The response is returned before its body has arrived, so the value grows until the body has been read to its
        /// end, or until <see cref="Body"/> or the response is disposed before that; from then on it stays the same. Read
        /// it right after the send for the time to the response headers. A response without content (to a HEAD request,
        /// with a 1xx, 204 or 304 status, or with a declared length of 0) is complete at its headers, so its value never
        /// grows. The value can be read from any thread and after the response is disposed. It is
        /// <see cref="TimeSpan.Zero"/> for a response created with the public constructor.
        /// </remarks>
        public TimeSpan ElapsedTime
        {
            get
            {
                // Read under the gate, so no caller sees a later time than the final value.
                lock (_gate)
                    return _runningContext != null ? _runningContext.Elapsed : _elapsedTime;
            }
        }

        /// <summary>
        /// The request that generated this response, or null for a response created with the public constructor.
        /// </summary>
        /// <remarks>
        /// Same contract as <see cref="UHttpResponse.Request"/>: treat it as read-only context, do not mutate or re-send
        /// it. After a followed redirect it is the request of the last hop, whose body may already be released. The
        /// property is only usable while the response is alive.
        /// </remarks>
        /// <exception cref="ObjectDisposedException">The response has been disposed.</exception>
        public UHttpRequest Request
        {
            get
            {
                ThrowIfDisposed();
                return _request;
            }
        }

        /// <summary>
        /// Returns true if the status code is in the 2xx range.
        /// </summary>
        public bool IsSuccessStatusCode =>
            (int)StatusCode >= 200 && (int)StatusCode < 300;

        /// <summary>
        /// Throws an exception if the status code is not in the 2xx range, with the same error as
        /// <see cref="UHttpResponse.EnsureSuccessStatusCode"/>.
        /// </summary>
        /// <remarks>
        /// The body is neither read nor disposed, and the error carries only the status code. The caller still owns the
        /// response after the exception: it can read the error body, and must dispose the response.
        /// </remarks>
        /// <exception cref="UHttpException">The status code is not in the 2xx range
        /// (<see cref="UHttpErrorType.HttpError"/>).</exception>
        public void EnsureSuccessStatusCode()
        {
            if (IsSuccessStatusCode)
                return;

            throw new UHttpException(new UHttpError(
                UHttpErrorType.HttpError,
                $"HTTP request failed with status {(int)StatusCode} {StatusCode}",
                statusCode: StatusCode));
        }

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal long? BodyLength => _bodySource.Length;

        internal IResponseBodySource BodySourceForTesting => _bodySource;

        /// <summary>
        /// Number of responses whose finalizer ran without a prior dispose since start-up (debug,
        /// editor and development builds only; always 0 otherwise). Lets tests attribute a dropped
        /// response to the test that dropped it (#366).
        /// </summary>
        internal static int UndisposedFinalizedCountForTesting
        {
            get
            {
#if DEBUG || UNITY_EDITOR
                return Volatile.Read(ref s_undisposedFinalizedCount);
#else
                return 0;
#endif
            }
        }

        internal ValueTask<int> ReadBodyAsync(Memory<byte> destination, CancellationToken ct)
        {
            return _bodySource.ReadAsync(destination, ct);
        }

        /// <summary>
        /// Returns HTTP trailers after the response body has reached completion.
        /// Calling this before EOF may wait for the remaining body to be consumed or for transport
        /// cleanup to complete; on HTTP/1.1 responses without trailer support this returns
        /// <see cref="HttpHeaders.Empty"/>.
        /// </summary>
        public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();
            return _bodySource.GetTrailersAsync(ct);
        }

        /// <summary>
        /// Backstop for a response dropped without <see cref="Dispose"/> or <see cref="DisposeAsync"/>
        /// (both suppress finalization): its body source is aborted so the transport releases what the
        /// body holds (#583), for example the HTTP/1.1 connection lease and its per-host permit.
        /// </summary>
        /// <remarks>
        /// <see cref="IResponseBodySource.Abort"/> is not called here: a finalizer never runs transport or
        /// pool callbacks (deadlock risk on the finalizer thread). It queues a static thread-pool work item
        /// that captures only the body source. The dispose callbacks (request hold, request context) are
        /// not run; what they release is left to the garbage collector, as for a dropped
        /// <see cref="UHttpResponse"/>.
        /// </remarks>
        ~UHttpStreamingResponse()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

#if DEBUG || UNITY_EDITOR
            Interlocked.Increment(ref s_undisposedFinalizedCount);
            TurboDiagnostics.Log(
                "[TurboHTTP] UHttpStreamingResponse was not disposed. Response bodies must be disposed to release transport resources.");
#endif

            QueueDroppedBodyAbort(_bodySource);
        }

        private static readonly WaitCallback s_abortDroppedBody = AbortDroppedBody;

        private static void QueueDroppedBodyAbort(IResponseBodySource bodySource)
        {
            // During domain unload or process exit the transport is going away with everything else.
            if (bodySource == null || Environment.HasShutdownStarted)
                return;

            try
            {
                ThreadPool.UnsafeQueueUserWorkItem(s_abortDroppedBody, bodySource);
            }
            catch (Exception)
            {
                // A finalizer must not throw; with no thread pool left the process is shutting down.
            }
        }

        private static void AbortDroppedBody(object state)
        {
            try
            {
                ((IResponseBodySource)state).Abort();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log("[TurboHTTP] Aborting the body of an undisposed UHttpStreamingResponse threw.", ex);
            }
        }

        /// <summary>
        /// Disposes the response and its body; never blocks on a pending body dispose. Idempotent.
        /// An unread body gets the same dispose as <see cref="DisposeAsync"/> (#584): the transport may
        /// drain a small remainder in the background to keep the connection for reuse, and the
        /// request is released once that dispose finishes.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            GC.SuppressFinalize(this);
            StopElapsedTime();

            Task pendingBodyDispose = null;
            try
            {
                pendingBodyDispose = StartBodyDispose();
            }
            finally
            {
                if (pendingBodyDispose == null)
                    InvokeDisposeCallbacks();
            }

            if (pendingBodyDispose != null)
                CompleteDisposeWhenBodyDisposed(pendingBodyDispose);
        }

        /// <summary>Disposes the response and its body, completing when the transport released them. Idempotent.</summary>
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return default;

            GC.SuppressFinalize(this);
            StopElapsedTime();
            return DisposeAsyncCore();
        }

        internal void AttachRequestRelease(Action releaseAction)
        {
            if (releaseAction == null)
                return;

            var releaseImmediately = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    releaseImmediately = true;
                }
                else
                {
                    _onDispose = (Action)Delegate.Combine(_onDispose, releaseAction);
                }
            }

            if (releaseImmediately)
                releaseAction();
        }

        internal void AbortBody()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            StopElapsedTime();
            _bodySource.Abort();
        }

        /// <summary>RFC 9110 section 6.4.1: these responses do not include content, whatever their Content-Length says.</summary>
        private static bool NeverHasContent(HttpMethod method, int statusCode)
        {
            return method == HttpMethod.HEAD || statusCode == 204 || statusCode == 304 ||
                   (statusCode >= 100 && statusCode < 200);
        }

        /// <summary>
        /// Fixes <see cref="ElapsedTime"/> at the current time; later calls do nothing. The context itself keeps running
        /// for its other readers until the response is disposed (#70).
        /// </summary>
        internal void StopElapsedTime()
        {
            lock (_gate)
            {
                if (_runningContext == null)
                    return;

                _elapsedTime = _runningContext.Elapsed;
                _runningContext = null;
            }
        }

        /// <summary>
        /// Starts the dispose of the body source without waiting for it, read to the end or not: the
        /// source decides whether to drain a small remainder for reuse or to close (#584), as it does
        /// for <see cref="DisposeAsync"/>. Returns <c>null</c> when the source is finished (disposed,
        /// or failed and aborted), or its still-running dispose. Abort stays the failure path.
        /// </summary>
        private Task StartBodyDispose()
        {
            Task disposeTask;
            try
            {
                // AsTask consumes the ValueTask; on an already completed one it does not allocate.
                disposeTask = _bodySource.DisposeAsync().AsTask();
            }
            catch
            {
                _bodySource.Abort();
                return null;
            }

            if (!disposeTask.IsCompleted)
                return disposeTask;

            if (disposeTask.Status != TaskStatus.RanToCompletion)
                AbortAfterFailedBodyDispose(disposeTask);
            return null;
        }

        /// <summary>
        /// Sync <see cref="Dispose"/> never blocks its caller (often Unity's main thread) on a body
        /// dispose that is still running (#181). This continuation owns the rest of the dispose: it
        /// aborts the source if the dispose failed, then releases the request, the same order
        /// <see cref="DisposeAsync"/> uses after its await.
        /// </summary>
        private void CompleteDisposeWhenBodyDisposed(Task bodyDispose)
        {
            _ = bodyDispose.ContinueWith(
                static (task, state) =>
                {
                    var response = (UHttpStreamingResponse)state;
                    try
                    {
                        if (task.Status != TaskStatus.RanToCompletion)
                            response.AbortAfterFailedBodyDispose(task);
                    }
                    catch (Exception ex)
                    {
                        TurboDiagnostics.Log("[TurboHTTP] Aborting a response body after its dispose failed threw.", ex);
                    }

                    try
                    {
                        response.InvokeDisposeCallbacks();
                    }
                    catch (Exception ex)
                    {
                        TurboDiagnostics.Log("[TurboHTTP] A response dispose callback threw.", ex);
                    }
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void AbortAfterFailedBodyDispose(Task failedDispose)
        {
            // Reading Exception marks the fault observed, so it never reaches UnobservedTaskException.
            _ = failedDispose.Exception;
            _bodySource.Abort();
        }

        private async ValueTask DisposeAsyncCore()
        {
            try
            {
                await _bodySource.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                InvokeDisposeCallbacks();
            }
        }

        private void InvokeDisposeCallbacks()
        {
            Action callbacks;
            lock (_gate)
            {
                callbacks = _onDispose;
                _onDispose = null;
            }

            callbacks?.Invoke();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UHttpStreamingResponse));
        }
    }
}
