#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Represents a single HTTP/2 request/response exchange on a multiplexed connection. One pooled object per
    /// exchange (<see cref="Http2StreamPool"/>), with its response body state (<see cref="Http2ExchangeBody"/>). It is
    /// returned once, when the last lifetime reference is released, and <see cref="RentalGeneration"/> tells one
    /// rental from the next (#732).
    /// </summary>
    internal sealed class Http2Stream : IValueTaskSource
    {
        private struct VoidResult
        {
        }

        // _closeFlags bits (RFC 9113 Section 5.1). Set with CompareExchange so exactly one side observes
        // the transition to fully closed and removes the stream from the connection's active map.
        private const int LocalClosedFlag = 1;
        private const int RemoteClosedFlag = 2;
        private const int AbandonPendingFlag = 4;

        // The attempt's first outcome (#728): claimed once, by TryStartResponse or by Fail/Cancel.
        private const int OutcomePending = 0;
        private const int OutcomeResponseStarted = 1;
        private const int OutcomeFailed = 2;

        // Runs the response-start handler chain on the thread pool (#29). Static, so queueing a response
        // start allocates no delegate; the state is the stream itself.
        private static readonly WaitCallback s_invokeResponseStart = RunQueuedResponseStart;

        // Runs OnResponseError for a stream that failed before its response started on the thread pool
        // (#29), for the same reason; the failure travels in _pendingResponseError.
        private static readonly WaitCallback s_invokeResponseError = RunQueuedResponseError;

        private int _streamId;
        private UHttpRequest _request;
        private RequestContext _context;
        // The deadline of this request, read once in Initialize: a body read can fail after the dispatch, when a
        // timeout override is no longer on the context (#979).
        private TimeSpan _requestTimeout;
        private IHttpHandler _handler;
        private Http2Connection _connection;
        private int _statusCode;
        private HttpHeaders _headers;
        private int _disposed;
        private int _sendWindowSize;
        private int _recvWindowSize;
        // Receive credit of consumed DATA not yet advertised, and whether a WINDOW_UPDATE that will carry it is
        // queued (#725). Guarded by the connection's control-frame queue lock.
        private int _consumedRecvBytes;
        private bool _windowUpdateQueued;
        /// <summary>
        /// <see cref="OutcomePending"/>, <see cref="OutcomeResponseStarted"/> or <see cref="OutcomeFailed"/>;
        /// moved off pending only by CompareExchange, so a handler never gets both OnResponseStart and
        /// OnResponseError for one attempt (#728).
        /// </summary>
        private int _outcome;
        private int _completionSignaled;
        private int _lifetimeRefCount;
        // Incremented by every Initialize, before the first lifetime reference is published. A response body handle
        // takes a lease only for its own rental (#732), and a completion signal raised for one rental is dropped
        // when the object was recycled and rented again meanwhile (#731), a second line of defence behind the
        // lifetime references.
        private int _rentalGeneration;
        private int _responseErrorQueued;
        private UHttpException _pendingResponseError;
        private Http2RetryableRequestException _peerRefusal;
        private long _responseBodyLength;
        private long _expectedResponseBodyLength = -1;
        private int _closeFlags;
        private int _requestBodyAborted;
        private readonly object _registrationGate = new object();
        private CancellationTokenRegistration _cancellationRegistration;
        private bool _cancellationRegistrationReleased;
        private Http2ResponseBodySource _responseBodySource;
        private CancellationToken _requestCancellationToken;
        private CancellationToken _callerCancellationToken;
        private CancellationToken _lifetimeCancellationToken;
        private TaskCompletionSource<bool> _expectContinueSource;
        // Set with the wait, before HEADERS are written; read by the read loop after it read the source.
        private bool _signalExpectationFailedRetry;
        private ManualResetValueTaskSourceCore<VoidResult> _completionSource;

        internal Http2Stream()
        {
            _handler = TurboHTTP.Transport.NullHandler.Instance;
            Body = new Http2ExchangeBody(this);
            _completionSource = new ManualResetValueTaskSourceCore<VoidResult>
            {
                RunContinuationsAsynchronously = true
            };
            _completionSource.Reset();
            _disposed = 1;
        }

        public int StreamId => _streamId;

        /// <summary>Identifies this rental of the pooled object; the caller holds a lifetime reference.</summary>
        internal int RentalGeneration => Volatile.Read(ref _rentalGeneration);

        /// <summary>
        /// The pooled state of the response body. Open for the current response only while
        /// <see cref="ResponseBodySource"/> is set, and used only under a lifetime reference.
        /// </summary>
        internal Http2ExchangeBody Body { get; }

        public UHttpRequest Request => _request;
        public RequestContext Context => _context;
        public long ResponseBodyLength => Interlocked.Read(ref _responseBodyLength);

        public bool HeadersReceived { get; set; }

        /// <summary>
        /// Interim (1xx) responses received on this stream; written only by the connection read loop
        /// and bounded by <c>Http11ResponseParser.Max1xxResponses</c>.
        /// </summary>
        public int InterimResponseCount { get; set; }
        public bool ResponseStarted => Volatile.Read(ref _outcome) == OutcomeResponseStarted;
        /// <summary>
        /// True once the request body must not be sent any further: the peer reset the stream, the stream
        /// failed or was cancelled, the handler faulted, the response body was abandoned or faulted, or the
        /// upload was abandoned (<see cref="MarkLocalAbandoned"/>). A response that merely started or
        /// completed does NOT stop the upload while the peer grants window (RFC 9113 Section 8.1); a sender
        /// blocked on flow control after a complete response abandons it (#710).
        /// </summary>
        public bool IsRequestBodyAborted
        {
            get
            {
                if (Volatile.Read(ref _requestBodyAborted) != 0)
                    return true;

                var responseBodySource = Volatile.Read(ref _responseBodySource);
                return responseBodySource != null && responseBodySource.IsAborted;
            }
        }

        /// <summary>
        /// Why the peer refused this stream (GOAWAY or RST_STREAM), or null. The read loop writes it, under a
        /// lease, before the stream leaves the active map: the connection may close as soon as the map is
        /// empty, and an upload that fails on the closed connection still reports the refusal (#707).
        /// </summary>
        public Http2RetryableRequestException PeerRefusal
        {
            get => Volatile.Read(ref _peerRefusal);
            set => Volatile.Write(ref _peerRefusal, value);
        }

        /// <summary>END_STREAM was sent, or the request body was abandoned (RFC 9113 Section 5.1).</summary>
        public bool IsLocalClosed => (Volatile.Read(ref _closeFlags) & LocalClosedFlag) != 0;

        /// <summary>The peer's END_STREAM was received (RFC 9113 Section 5.1).</summary>
        public bool IsRemoteClosed => (Volatile.Read(ref _closeFlags) & RemoteClosedFlag) != 0;

        /// <summary>
        /// The response content-length that the DATA payload must match (RFC 9113 Section 8.1.1): 0 when
        /// the response has no content by definition (HEAD, 204, 304), -1 when there is no content-length.
        /// </summary>
        public long ExpectedResponseBodyLength => Interlocked.Read(ref _expectedResponseBodyLength);

        public bool IsStreamingResponseRequested =>
            _context != null &&
            _context.GetState(TransportBehaviorFlags.StreamingResponseRequested, false);

        /// <summary>The handle of the response body that was handed out; null before the response started.</summary>
        public Http2ResponseBodySource ResponseBodySource
        {
            get => Volatile.Read(ref _responseBodySource);
            private set => Volatile.Write(ref _responseBodySource, value);
        }

        public int SendWindowSize
        {
            get => Interlocked.CompareExchange(ref _sendWindowSize, 0, 0);
            set => Interlocked.Exchange(ref _sendWindowSize, value);
        }

        public int RecvWindowSize
        {
            get => Interlocked.CompareExchange(ref _recvWindowSize, 0, 0);
            set => Interlocked.Exchange(ref _recvWindowSize, value);
        }

        public int AdjustSendWindowSize(int delta) => Interlocked.Add(ref _sendWindowSize, delta);

        public int AdjustRecvWindowSize(int delta) => Interlocked.Add(ref _recvWindowSize, delta);

        /// <summary>
        /// Adds consumed flow-controlled bytes to the unadvertised credit. Returns true when it reached
        /// <paramref name="threshold"/> and no WINDOW_UPDATE is queued yet: the caller queues one, in the same
        /// hold of the connection's control-frame queue lock.
        /// </summary>
        public bool AddConsumedRecvBytes(int count, int threshold)
        {
            _consumedRecvBytes += count;
            if (_windowUpdateQueued || _consumedRecvBytes < threshold)
                return false;

            _windowUpdateQueued = true;
            return true;
        }

        /// <summary>
        /// Takes the whole unadvertised credit for the queued WINDOW_UPDATE that is about to be written. The
        /// caller holds the connection's control-frame queue lock.
        /// </summary>
        public int TakeConsumedRecvBytes()
        {
            int credit = _consumedRecvBytes;
            _consumedRecvBytes = 0;
            _windowUpdateQueued = false;
            return credit;
        }

        public ValueTask CompletionTask => new ValueTask(this, _completionSource.Version);

        public void Initialize(
            int streamId,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            int initialSendWindowSize,
            int initialRecvWindowSize,
            Http2Connection connection)
        {
            // First: the count is still zero, so no stale body handle can take a lease that sees the new state.
            Interlocked.Increment(ref _rentalGeneration);
            _streamId = streamId;
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _requestTimeout = context.GetEffectiveTimeout(request);
            _connection = connection;
            _statusCode = 0;
            _headers = null;
            Interlocked.Exchange(ref _expectedResponseBodyLength, -1);
            Interlocked.Exchange(ref _closeFlags, 0);
            Interlocked.Exchange(ref _requestBodyAborted, 0);
            ResponseBodySource = null;
            HeadersReceived = false;
            InterimResponseCount = 0;
            _requestCancellationToken = default;
            _callerCancellationToken = default;
            _lifetimeCancellationToken = default;
            _sendWindowSize = initialSendWindowSize;
            _recvWindowSize = initialRecvWindowSize;
            _consumedRecvBytes = 0;
            _windowUpdateQueued = false;
            _expectContinueSource = null;
            _signalExpectationFailedRetry = false;
            lock (_registrationGate)
            {
                _cancellationRegistration = default;
                _cancellationRegistrationReleased = false;
            }
            Interlocked.Exchange(ref _outcome, OutcomePending);
            Interlocked.Exchange(ref _completionSignaled, 0);
            Interlocked.Exchange(ref _responseErrorQueued, 0);
            _pendingResponseError = null;
            Volatile.Write(ref _peerRefusal, null);
            Interlocked.Exchange(ref _responseBodyLength, 0);
            // A signal that reached the pooled object after PrepareForPool must not complete this
            // rental's CompletionTask (#731).
            _completionSource.Reset();
            Volatile.Write(ref _disposed, 0);
            // Last: a positive count publishes the new rental to TryAcquireLease.
            Interlocked.Exchange(ref _lifetimeRefCount, 1);
        }

        public void PrepareForPool()
        {
            Volatile.Write(ref _disposed, 1);
            ReleaseCancellationRegistration();
            Body.Reset();
            lock (_registrationGate)
                _cancellationRegistrationReleased = false;
            _streamId = 0;
            _request = null;
            _context = null;
            _handler = TurboHTTP.Transport.NullHandler.Instance;
            _connection = null;
            _statusCode = 0;
            _headers = null;
            Interlocked.Exchange(ref _expectedResponseBodyLength, -1);
            Interlocked.Exchange(ref _closeFlags, 0);
            Interlocked.Exchange(ref _requestBodyAborted, 0);
            ResponseBodySource = null;
            HeadersReceived = false;
            InterimResponseCount = 0;
            _requestCancellationToken = default;
            _callerCancellationToken = default;
            _lifetimeCancellationToken = default;
            _sendWindowSize = 0;
            _recvWindowSize = 0;
            _consumedRecvBytes = 0;
            _windowUpdateQueued = false;
            TryCancelExpectContinueWait();
            _signalExpectationFailedRetry = false;
            Interlocked.Exchange(ref _outcome, OutcomePending);
            Interlocked.Exchange(ref _completionSignaled, 0);
            Interlocked.Exchange(ref _responseErrorQueued, 0);
            _pendingResponseError = null;
            Volatile.Write(ref _peerRefusal, null);
            Interlocked.Exchange(ref _lifetimeRefCount, 0);
            Interlocked.Exchange(ref _responseBodyLength, 0);
            _completionSource.Reset();
        }

        public void AddResponseBodyBytes(int count)
        {
            if (count <= 0)
                return;

            Interlocked.Add(ref _responseBodyLength, count);
        }

        /// <summary>
        /// Publishes the response body source and queues OnResponseStart, unless Fail or Cancel already
        /// claimed this attempt's outcome: then nothing is queued and false is returned (#728).
        /// </summary>
        public bool TryStartResponse(
            int statusCode,
            HttpHeaders headers,
            long? contentLength,
            bool endStream)
        {
            ThrowIfDisposed();

            if (ResponseBodySource != null)
                throw new InvalidOperationException("Response body source already created.");

            HeadersReceived = true;
            _statusCode = statusCode;
            _headers = headers ?? new HttpHeaders();
            // RFC 9110 Section 6.4.1, RFC 9113 Section 8.1.1 (#729): a HEAD, 204 or 304 response has no
            // content whatever its content-length says, so any DATA byte makes it malformed.
            Interlocked.Exchange(
                ref _expectedResponseBodyLength,
                IsNoContentResponse(_request.Method, statusCode) ? 0 : contentLength ?? -1);
            var bodySource = new Http2ResponseBodySource(_connection, this, contentLength, endStream);

            // Published before the outcome is claimed (#728): a Fail or Cancel that loses the claim
            // faults this body source, so it must already be visible to it.
            ResponseBodySource = bodySource;
            if (Interlocked.CompareExchange(ref _outcome, OutcomeResponseStarted, OutcomePending) != OutcomePending)
            {
                // Fail, Cancel or the failed dispatch (TryClaimUnreportedFailure) already took this attempt's
                // outcome, after the stream left the active map: the handler must not also get
                // OnResponseStart. The body source was never handed out and holds no buffers or lifetime
                // references, so it is just dropped; the body state is reset with the stream.
                Interlocked.CompareExchange(ref _responseBodySource, null, bodySource);
                return false;
            }

            Interlocked.Increment(ref _lifetimeRefCount);

            // Request cancellation stays active while the upload may still be running (RFC 9113
            // Section 8.1); a streamed body is handed off to its reader once both are done.
            ReleaseCancellationIfStreamingHandedOff();

            // The handler chain (decompression, cache, redirect, user handlers) runs synchronously up to
            // its first real await, so it must not run on the read loop: a blocking handler would stall
            // WINDOW_UPDATE, PING and every other stream's frames on this connection (#29). The queued
            // work item owns one lifetime reference until the handler's outcome is signalled (it replaces
            // the read loop's lease), so it never reads or signals a stream that went back to the pool
            // (#731).
            // Body DATA and trailers only enter the body source, which the handler pulls from, so
            // response start still precedes body delivery for this stream.
            Interlocked.Increment(ref _lifetimeRefCount);
            ThreadPool.QueueUserWorkItem(s_invokeResponseStart, this);
            return true;
        }

        /// <summary>
        /// RFC 9110 Section 6.4.1: responses to HEAD and 204/304 responses have no content, so their
        /// content-length is not compared with the DATA payload; any DATA byte is malformed instead
        /// (RFC 9113 Section 8.1.1).
        /// </summary>
        internal static bool IsNoContentResponse(HttpMethod method, int statusCode)
        {
            return method == HttpMethod.HEAD || statusCode == 204 || statusCode == 304 ||
                   (statusCode >= 100 && statusCode < 200);
        }

        /// <summary>Records that END_STREAM was sent. Returns true when this closed both directions.</summary>
        public bool MarkLocalClosed()
        {
            int previous = OrCloseFlags(LocalClosedFlag);
            return (previous & LocalClosedFlag) == 0 && (previous & RemoteClosedFlag) != 0;
        }

        /// <summary>
        /// Abandons the request body after an early final response (RFC 9113 Section 8.1, RFC 9110
        /// Section 10.1.1). The stream is ended with RST_STREAM(NO_ERROR) once the response is complete,
        /// because an earlier reset would also stop the response. Returns true when the response is
        /// already complete, so the caller sends that reset now; otherwise the read loop sends it when
        /// the peer's END_STREAM arrives.
        /// </summary>
        public bool MarkLocalAbandoned()
        {
            AbortRequestBody();
            int previous = OrCloseFlags(LocalClosedFlag | AbandonPendingFlag);
            return (previous & LocalClosedFlag) == 0 && (previous & RemoteClosedFlag) != 0;
        }

        /// <summary>
        /// Records that the peer's END_STREAM was received. Returns true when this closed both
        /// directions; <paramref name="resetNoError"/> is then true when the request body was abandoned
        /// and the stream must be ended with RST_STREAM(NO_ERROR). When the request side is still open,
        /// a sender blocked on flow control is woken: the response is complete, so it abandons the rest
        /// of the body (RFC 9113 Section 8.1, #710).
        /// </summary>
        public bool MarkRemoteClosed(out bool resetNoError)
        {
            int previous = OrCloseFlags(RemoteClosedFlag);
            bool closedBoth = (previous & RemoteClosedFlag) == 0 && (previous & LocalClosedFlag) != 0;
            resetNoError = closedBoth && (previous & AbandonPendingFlag) != 0;

            // After the flag is published (OrCloseFlags is a full fence): pairs with the IsRemoteClosed
            // read in Http2Connection.WaitForSendWindowAsync, which takes the signal first.
            if ((previous & (RemoteClosedFlag | LocalClosedFlag)) == 0)
                _connection?.WakeSendWindowWaiters();
            return closedBoth;
        }

        /// <summary>Stops the upload: no DATA or trailers are sent for this stream any more.</summary>
        public void AbortRequestBody()
        {
            if (Interlocked.Exchange(ref _requestBodyAborted, 1) == 0)
                _connection?.WakeSendWindowWaiters();
        }

        /// <summary>
        /// Takes a temporary lifetime reference for code that found this stream through a lookup (the
        /// read loop, connection-wide scans). Fails when the stream was already returned to the pool or
        /// was re-rented for another (connection, stream id), so a recycled object is never mutated.
        /// The caller releases it with <see cref="ReleaseLease"/>.
        /// </summary>
        /// <remarks>Lookups go through <see cref="Http2StreamLease"/>, which calls this (#732).</remarks>
        public bool TryAcquireLease(int expectedStreamId, Http2Connection expectedConnection)
        {
            if (!TryAddLifetimeReference())
                return false;

            // Read after the increment: a re-rented stream has its new identity published before its
            // reference count became positive again (Initialize).
            if (Volatile.Read(ref _streamId) == expectedStreamId &&
                ReferenceEquals(Volatile.Read(ref _connection), expectedConnection))
            {
                return true;
            }

            ReleaseLifetime();
            return false;
        }

        /// <summary>
        /// The same for a response body handle: fails once the exchange of <paramref name="rentalGeneration"/> was
        /// returned to the pool, whether or not the object was rented again (#732).
        /// </summary>
        public bool TryAcquireLease(int rentalGeneration)
        {
            if (Volatile.Read(ref _rentalGeneration) != rentalGeneration || !TryAddLifetimeReference())
                return false;

            // Read after the increment, as above: the object may have been returned and rented in between. Then the
            // reference taken here only delays the return of that rental and is released at once.
            if (Volatile.Read(ref _rentalGeneration) == rentalGeneration)
                return true;

            ReleaseLifetime();
            return false;
        }

        // Never revives an exchange: a count of zero means that it is being returned or idle in the pool.
        private bool TryAddLifetimeReference()
        {
            while (true)
            {
                int current = Volatile.Read(ref _lifetimeRefCount);
                if (current <= 0)
                    return false;

                if (Interlocked.CompareExchange(ref _lifetimeRefCount, current + 1, current) == current)
                    return true;
            }
        }

        public void ReleaseLease()
        {
            ReleaseLifetime();
        }

        /// <summary>
        /// Stores the request-token registration (made once HEADERS are on the wire). Disposed at once
        /// when the registration was already released (a streamed response was handed off first).
        /// </summary>
        public void SetCancellationRegistration(CancellationTokenRegistration registration)
        {
            lock (_registrationGate)
            {
                if (!_cancellationRegistrationReleased)
                {
                    _cancellationRegistration = registration;
                    return;
                }
            }

            registration.Dispose();
        }

        /// <summary>Disposes the request-token registration once; later registrations are disposed at once.</summary>
        public void ReleaseCancellationRegistration()
        {
            CancellationTokenRegistration registration;
            lock (_registrationGate)
            {
                if (_cancellationRegistrationReleased)
                    return;

                _cancellationRegistrationReleased = true;
                registration = _cancellationRegistration;
                _cancellationRegistration = default;
            }

            registration.Dispose();
        }

        /// <summary>
        /// A streamed response belongs to its reader once it has started and the request side is done
        /// (END_STREAM sent or body abandoned): request cancellation no longer aborts it. Called by both
        /// sides (response start, upload end); each publishes its own flag first, so one of them sees both.
        /// </summary>
        public void ReleaseCancellationIfStreamingHandedOff()
        {
            if (IsStreamingResponseRequested && ResponseStarted && IsLocalClosed)
                ReleaseCancellationRegistration();
        }

        /// <summary>
        /// Arms the 100-continue wait. <paramref name="signalExpectationFailedRetry"/>: an early 417 ends the
        /// dispatch with <see cref="ExpectationFailedRetrySignal"/> instead of reaching the handler (#391).
        /// </summary>
        public void EnableExpectContinueWait(bool signalExpectationFailedRetry = false)
        {
            ThrowIfDisposed();

            // Published by the CompareExchange below.
            _signalExpectationFailedRetry = signalExpectationFailedRetry;
            var source = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _expectContinueSource, source, null) != null)
                throw new InvalidOperationException("Expect-continue wait is already active.");
        }

        public Task<bool> WaitForExpectContinueAsync()
        {
            var source = Volatile.Read(ref _expectContinueSource);
            return source != null ? source.Task : Task.FromResult(true);
        }

        // Both signals leave the completed source in place, first one wins: the read loop may process the
        // response before the dispatch, still returning from its HEADERS write, starts the wait, which must
        // then see the outcome (a final response means no body, RFC 9110 Section 10.1.1). PrepareForPool
        // clears it.
        public void SignalExpectContinueContinue()
        {
            Volatile.Read(ref _expectContinueSource)?.TrySetResult(true);
        }

        public void SignalExpectContinueFinalResponse()
        {
            Volatile.Read(ref _expectContinueSource)?.TrySetResult(false);
        }

        /// <summary>
        /// Read loop, on a 417: true when the request is to be repeated without <c>Expect</c> (#391). The
        /// expect-continue source is the one arbiter of "no DATA was sent" (RFC 9110 Section 10.1.1): the
        /// body goes out only after it completed with true (a 100 or the wait timeout), so winning it here
        /// means no DATA frame was or will be sent. The caller then takes the stream off the connection and
        /// calls <see cref="CompleteWithExpectationFailedRetry"/>.
        /// </summary>
        public bool TryClaimExpectationFailedRetry()
        {
            var source = Volatile.Read(ref _expectContinueSource);
            return source != null && _signalExpectationFailedRetry && source.TrySetResult(false);
        }

        /// <summary>
        /// Ends the dispatch with <see cref="ExpectationFailedRetrySignal"/>. No response body source exists
        /// and the handler is not called. A request cancellation or failure that already took the outcome
        /// (#728) keeps it.
        /// </summary>
        public void CompleteWithExpectationFailedRetry()
        {
            AbortRequestBody();
            if (Interlocked.CompareExchange(ref _outcome, OutcomeFailed, OutcomePending) == OutcomePending)
                TrySetException(new ExpectationFailedRetrySignal());
        }

        public void AppendTrailers(HttpHeaders trailers)
        {
            ResponseBodySource?.SetTrailers(trailers ?? HttpHeaders.Empty);
        }

        /// <summary>
        /// Stores the request token (<paramref name="cancellationToken"/>, which may also carry the request
        /// deadline and the transport lifetime), the caller's own token and the transport lifetime token, so a
        /// cancellation after the response started can tell the caller's cancellation and a transport dispose
        /// from the deadline. Written before the token registration publishes them.
        /// </summary>
        internal void SetRequestCancellationToken(
            CancellationToken cancellationToken,
            CancellationToken callerToken,
            CancellationToken lifetimeToken = default)
        {
            _requestCancellationToken = cancellationToken;
            _callerCancellationToken = callerToken;
            _lifetimeCancellationToken = lifetimeToken;
        }

        internal void HandleRequestCancellation()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _connection?.HandleRequestCancellation(this, _requestCancellationToken);
        }

        public Http2ResponseBodyEnqueueResult TryAppendResponseData(
            byte[] source,
            int offset,
            int length,
            int flowControlledLength,
            Http2FrameReadLease sourceLease)
        {
            if (length <= 0)
                return Http2ResponseBodyEnqueueResult.Accepted;

            var bodySource = ResponseBodySource;
            if (bodySource == null)
                throw new InvalidOperationException("Response body source is not ready.");

            return bodySource.TryEnqueueData(source, offset, length, flowControlledLength, sourceLease);
        }

        public void CompleteResponseBody()
        {
            ResponseBodySource?.Complete();
        }

        public void FaultResponseBody(Exception error)
        {
            AbortRequestBody();
            ResponseBodySource?.Fault(error);
        }

        public void ReleaseDispatchLifetime()
        {
            ReleaseLifetime();
        }

        public void ReleaseBodySourceLifetime()
        {
            ReleaseLifetime();
        }

        public bool IsStalled(long nowTick, long stallTimeoutMs)
        {
            var bodySource = ResponseBodySource;
            if (bodySource == null)
                return false;

            return bodySource.IsStalled(nowTick, stallTimeoutMs);
        }

        public void Cancel(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            AbortRequestBody();
            TryCancelExpectContinueWait(cancellationToken);

            // Once the response started, its body is read outside the transport's failure mapping, so the
            // cause is resolved here: the caller's cancellation keeps its cancellation shape, the request
            // deadline is a Timeout, as in every earlier phase of the request. Losing the outcome claim to
            // TryStartResponse means its body source is already published (#728).
            if (Interlocked.CompareExchange(ref _outcome, OutcomeFailed, OutcomePending) == OutcomeResponseStarted)
            {
                ResponseBodySource?.Fault(CreateResponseBodyCancellation(cancellationToken));
                return;
            }

            TrySetException(new OperationCanceledException(cancellationToken));
        }

        /// <summary>
        /// The request token fired while the caller's did not: a cancelled transport lifetime token means the
        /// transport was disposed (a <see cref="UHttpErrorType.NetworkError"/>, as on HTTP/1.1, #1338), else
        /// only the request deadline cancels it. A dispatch whose caller token is the request token itself
        /// always reports a cancellation.
        /// </summary>
        private Exception CreateResponseBodyCancellation(CancellationToken cancellationToken)
        {
            var callerToken = _callerCancellationToken;
            if (callerToken.IsCancellationRequested)
                return new OperationCanceledException(callerToken);

            if (_lifetimeCancellationToken.IsCancellationRequested)
            {
                return TransportFailure.TransportDisposed(new OperationCanceledException(cancellationToken));
            }

            if (cancellationToken.IsCancellationRequested && _request != null)
            {
                return RequestTimeoutError.Create(
                    _requestTimeout,
                    new OperationCanceledException(cancellationToken));
            }

            return new OperationCanceledException(cancellationToken);
        }

        public void Fail(Exception exception)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            AbortRequestBody();
            var normalizedException = TransportFailure.Map(
                exception ?? new InvalidOperationException("HTTP/2 stream failed."));

            // Transport/protocol failures stay fault-shaped even after response start so
            // middleware and callers continue to observe them as network errors. Losing the outcome claim
            // to TryStartResponse means its body source is already published (#728); winning it means
            // no OnResponseStart can follow.
            int previousOutcome = Interlocked.CompareExchange(ref _outcome, OutcomeFailed, OutcomePending);
            if (previousOutcome == OutcomeResponseStarted)
                ResponseBodySource?.Fault(normalizedException);
            else if (previousOutcome == OutcomePending)
                ReportFailure(normalizedException);

            // OutcomeFailed: an earlier Fail or Cancel completes the dispatch, and the first one decides
            // whether the request is replayed.

            // Last, so a dispatch resumed by it finds the failure already queued or signalled (#1688).
            TryFailExpectContinueWait(normalizedException);
        }

        // Runs once per attempt, on the thread that moved _outcome from pending to failed.
        private void ReportFailure(UHttpException failure)
        {
            // A replayable failure before the response started is not delivered to the handler: the
            // dispatch rethrows it, and RawSocketTransport either replays the request or reports it
            // through OnResponseError itself, so the handler sees exactly one outcome.
            if (failure is Http2RetryableRequestException)
            {
                TrySetException(failure);
                return;
            }

            // OnResponseError runs the handler chain too, and most callers are on the read loop
            // (RST_STREAM before HEADERS, malformed responses, flow-control errors), so it is queued like
            // the response start (#29). Nothing is queued once the dispatch claimed the report.
            // The work item owns one lifetime reference; every caller holds a lease or the dispatch's
            // reference, so the count is positive here.
            if (Interlocked.Exchange(ref _responseErrorQueued, 1) != 0)
                return;

            _pendingResponseError = failure;
            Interlocked.Increment(ref _lifetimeRefCount);
            ThreadPool.QueueUserWorkItem(s_invokeResponseError, this);
        }

        /// <summary>
        /// Called by the dispatch before it leaves with a failure or a cancellation, which the transport
        /// answers with a replay or reports. Returns false when the dispatch must neither report nor replay,
        /// and <see cref="CompletionTask"/> carries the handler's outcome: the response started (a later
        /// failure belongs to its body), or <see cref="Fail"/> already queued OnResponseError. Otherwise the
        /// claim stands: no OnResponseStart can follow (#728), and a later <see cref="Fail"/> reports nothing.
        /// The caller took the stream out of the active map first, as for every move to a failed outcome.
        /// </summary>
        public bool TryClaimUnreportedFailure() =>
            Interlocked.CompareExchange(ref _outcome, OutcomeFailed, OutcomePending) != OutcomeResponseStarted &&
            Interlocked.Exchange(ref _responseErrorQueued, 1) == 0;

        void IValueTaskSource.GetResult(short token) => _completionSource.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _completionSource.GetStatus(token);

        void IValueTaskSource.OnCompleted(
            Action<object> continuation,
            object state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) =>
            _completionSource.OnCompleted(continuation, state, token, flags);

        private static void RunQueuedResponseStart(object state)
        {
            // The returned task is owned here: InvokeResponseStartAsync catches every handler failure and
            // reports it through the stream's completion source, which the dispatch awaits, so the task
            // never faults.
            _ = ((Http2Stream)state).InvokeResponseStartAsync();
        }

        private async Task InvokeResponseStartAsync()
        {
            // Holds the lifetime reference TryStartResponse took for this work item until the outcome is
            // signalled (#731): the dispatch may already have released its reference (an upload that
            // failed or was cancelled after response start), and the handler or the abort below may drop
            // the body source's, so without it the signal could land on a pooled or re-rented stream.
            int generation = Volatile.Read(ref _rentalGeneration);
            Http2ResponseBodySource bodySource = ResponseBodySource;
            try
            {
                await _handler.OnResponseStartAsync(
                        _statusCode,
                        _headers ?? new HttpHeaders(),
                        bodySource,
                        _context)
                    .ConfigureAwait(false);

                TrySetResult(generation);
            }
            catch (Exception ex)
            {
                AbortRequestBody();

                // Signalled before the body source is aborted; the reference held here keeps the stream
                // out of the pool while both run. A HandlerCallbackException comes from a safety-wrapped
                // handler whose own OnResponseError threw while reporting this fault: the handler had its
                // terminal callback, so the fault keeps its type up to RawSocketTransport.DispatchAsync,
                // which surfaces it without calling the handler again (#1465, #668). Any other fault was
                // not reported to the handler: the dispatch unwraps it for its caller to report once.
                TrySetException(
                    ex is HandlerCallbackException ? ex : new ResponseStartFaultException(ex),
                    generation);
                try
                {
                    bodySource?.Abort();
                }
                catch
                {
                }
            }
            finally
            {
                ReleaseLifetime();
            }
        }

        private static void RunQueuedResponseError(object state)
        {
            ((Http2Stream)state).CompleteWithResponseStartFailure();
        }

        private void CompleteWithResponseStartFailure()
        {
            // Holds the lifetime reference Fail took for this work item; released after the outcome is
            // signaled, so the fields read here never belong to a pooled or re-rented stream.
            try
            {
                var exception = _pendingResponseError;
                _pendingResponseError = null;

                // Claim the outcome before calling the handler: while this work item was queued, Cancel
                // (request token, timeout) may already have completed the dispatch, which then reports
                // that outcome itself (RawSocketTransport maps a timeout to OnResponseError). The handler
                // must not get a second one.
                if (Interlocked.CompareExchange(ref _completionSignaled, 1, 0) != 0)
                    return;

                Exception callbackFailure = null;
                try
                {
                    _handler.OnResponseError(exception, _context);
                }
                catch (Exception errorCallbackException)
                {
                    callbackFailure = new HandlerCallbackException(errorCallbackException);
                }

                _connection?.WakeSendWindowWaiters();
                try
                {
                    if (callbackFailure == null)
                        _completionSource.SetResult(default);
                    else
                        _completionSource.SetException(callbackFailure);
                }
                catch (InvalidOperationException)
                {
                }
            }
            finally
            {
                ReleaseLifetime();
            }
        }

        private void TrySetResult(int generation)
        {
            if (Volatile.Read(ref _rentalGeneration) != generation ||
                Interlocked.Exchange(ref _completionSignaled, 1) != 0)
            {
                return;
            }

            // Wake an uploader blocked on the send window so it re-checks its state: a response body the
            // reader abandoned publishes no wake-up of its own and completes the stream here, and that
            // waiter then stops (IsRequestBodyAborted). Completion alone does not stop the upload; the
            // peer's END_STREAM does once the uploader has no window left: it abandons the rest of the
            // body with RST_STREAM(NO_ERROR) (RFC 9113 Section 8.1, #710, MarkRemoteClosed wakes it).
            // Any other waiter re-checks its window and waits again.
            _connection?.WakeSendWindowWaiters();

            try
            {
                _completionSource.SetResult(default);
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void TrySetException(Exception exception) =>
            TrySetException(exception, Volatile.Read(ref _rentalGeneration));

        private void TrySetException(Exception exception, int generation)
        {
            if (Volatile.Read(ref _rentalGeneration) != generation ||
                Interlocked.Exchange(ref _completionSignaled, 1) != 0)
            {
                return;
            }

            _connection?.WakeSendWindowWaiters();

            try
            {
                _completionSource.SetException(exception);
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void ReleaseLifetime()
        {
            if (Interlocked.Decrement(ref _lifetimeRefCount) != 0)
                return;

            // Never leave a pooled object reachable through the connection's active map.
            _connection?.RemoveActiveStream(_streamId, this);
            Http2StreamPool.Return(this);
        }

        private int OrCloseFlags(int flags)
        {
            while (true)
            {
                int current = Volatile.Read(ref _closeFlags);
                if (Interlocked.CompareExchange(ref _closeFlags, current | flags, current) == current)
                    return current;
            }
        }

        private void TryFailExpectContinueWait(Exception exception)
        {
            var source = Interlocked.Exchange(ref _expectContinueSource, null);
            source?.TrySetException(exception ?? new InvalidOperationException("HTTP/2 expect-continue wait failed."));
        }

        private void TryCancelExpectContinueWait(CancellationToken cancellationToken = default)
        {
            var source = Interlocked.Exchange(ref _expectContinueSource, null);
            if (source == null)
                return;

            if (cancellationToken.CanBeCanceled)
            {
                source.TrySetCanceled(cancellationToken);
            }
            else
            {
                source.TrySetCanceled();
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(Http2Stream));
        }

        /// <summary>
        /// A fault of the handler's <see cref="IHttpHandler.OnResponseStartAsync"/> that the handler was not
        /// told about. <see cref="Http2Connection"/> unwraps it, so the dispatch surfaces the handler's own
        /// exception and its caller reports it once; unlike <see cref="HandlerCallbackException"/> (the
        /// handler's own <see cref="IHttpHandler.OnResponseError"/> threw), it never reaches
        /// <see cref="RawSocketTransport"/> (#1465).
        /// </summary>
        internal sealed class ResponseStartFaultException : Exception
        {
            public ResponseStartFaultException(Exception innerException)
                : base(innerException?.Message ?? "Handler response start failed.", innerException)
            {
            }
        }
    }
}
