using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Unity.Mobile
{
    /// <summary>
    /// Holds a platform background-execution scope while each request runs and, when the platform
    /// expires that scope, copies a replayable request into a bounded in-memory replay queue.
    /// </summary>
    /// <remarks>
    /// <para>The library does not replay the queue by itself. A queued request fails with
    /// <see cref="BackgroundRequestQueuedException"/> and raises <see cref="RequestQueued"/>; the app
    /// drains the queue when it is back in the foreground: <see cref="TryDequeueReplayable"/> hands
    /// over the oldest queued copy, the app sends it (for example with
    /// <see cref="UHttpClient.SendBufferedAsync(UHttpRequest, CancellationToken)"/>), calls
    /// <see cref="CompleteReplay"/> once the replay has a final outcome, and disposes the copy.</para>
    /// <para>Only a request that is safe to send again is queued: an idempotent method (RFC 9110
    /// section 9.2.2), or another method marked with
    /// <see cref="BackgroundRequestBuilderExtensions.WithNonIdempotentBackgroundReplay"/>, with a body
    /// that can be read twice. The expired original may have reached the server
    /// (<see cref="BackgroundRequestBuilderExtensions.BackgroundReplayMayHaveReachedServer"/>).</para>
    /// <para>Every queued copy owns a detached copy of the request body. <see cref="Dispose"/>
    /// disposes the copies still queued. A client disposes this interceptor only when
    /// <see cref="UHttpClientOptions.DisposeInterceptors"/> is <see langword="true"/>; otherwise the
    /// code that created it (or called
    /// <see cref="MobileNetworkingOptionsExtensions.UseBackgroundNetworking"/>) disposes it after the
    /// last client that uses it.</para>
    /// </remarks>
    public sealed class BackgroundNetworkingInterceptor : IHttpInterceptor, IDisposable
    {
        private const string DefaultReplayKeyPrefix = "sha256:";

        private readonly BackgroundNetworkingPolicy _policy;
        private readonly IBackgroundExecutionBridge _bridge;
        private readonly BoundedRequestQueue _queue;
        private int _replayed;
        private int _expired;
        private int _dropped;
        private int _disposed;

        /// <summary>
        /// Raised after an expired request was copied into the replay queue, just before the request
        /// fails with <see cref="BackgroundRequestQueuedException"/>.
        /// </summary>
        /// <remarks>
        /// Raised on the thread that completed the request (usually a thread-pool thread, not the
        /// Unity main thread); marshal to the main thread before touching Unity objects. An exception
        /// thrown by a handler is logged without the request details and does not change the
        /// request's outcome. Use it to schedule a drain with <see cref="TryDequeueReplayable"/>.
        /// </remarks>
        public event EventHandler<BackgroundRequestQueuedEventArgs> RequestQueued;

        /// <summary>
        /// Creates the interceptor.
        /// </summary>
        /// <param name="policy">Policy to apply; it is used as is, not copied.</param>
        /// <param name="bridge">Platform bridge that provides background-execution scopes, or
        /// <see langword="null"/> for none (requests then keep foreground semantics).</param>
        /// <exception cref="ArgumentNullException"><paramref name="policy"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="BackgroundNetworkingPolicy.MaxQueuedRequests"/>
        /// is not positive.</exception>
        public BackgroundNetworkingInterceptor(
            BackgroundNetworkingPolicy policy,
            IBackgroundExecutionBridge bridge = null)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            if (_policy.MaxQueuedRequests <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(policy),
                    "MaxQueuedRequests must be > 0.");

            _bridge = bridge;
            _queue = new BoundedRequestQueue(_policy.MaxQueuedRequests);
        }

        /// <summary>Number of requests currently in the replay queue.</summary>
        public int Queued => _queue.Count;

        /// <summary>Number of <see cref="CompleteReplay"/> calls: replays the app reported as finished.</summary>
        public int Replayed => Volatile.Read(ref _replayed);

        /// <summary>Number of requests the background expiry ended while queueing was allowed.</summary>
        public int Expired => Volatile.Read(ref _expired);

        /// <summary>Number of expired requests that were not queued (not replayable, queue full, or
        /// the interceptor disposed).</summary>
        public int Dropped => Volatile.Read(ref _dropped);

        /// <inheritdoc />
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return (request, handler, context, cancellationToken) =>
            {
                if (!_policy.Enable)
                    return next(request, handler, context, cancellationToken);

                return InvokeWithBackgroundPolicyAsync(next, request, handler, context, cancellationToken);
            };
        }

        /// <summary>
        /// Removes the oldest request from the replay queue and hands it to the caller.
        /// </summary>
        /// <remarks>
        /// The caller owns the returned request: send it, call <see cref="CompleteReplay"/> once the
        /// replay has a final outcome, and dispose it on every path. Dequeuing does not release the
        /// request's deferred background work (the Android WorkManager job); <see cref="CompleteReplay"/>
        /// does.
        /// </remarks>
        /// <param name="request">The dequeued request, or <see langword="null"/>.</param>
        /// <returns><see langword="false"/> when the queue is empty or the interceptor is disposed.</returns>
        public bool TryDequeueReplayable(out UHttpRequest request)
        {
            return _queue.TryDequeue(out request);
        }

        /// <summary>
        /// Reports that the replay of a request returned by <see cref="TryDequeueReplayable"/> has a
        /// final outcome (a response, or a failure the app will not retry). Counts it in
        /// <see cref="Replayed"/> and, when the bridge implements
        /// <see cref="IDeferredBackgroundWorkBridge"/>, releases its deferred background work through
        /// <see cref="IDeferredBackgroundWorkBridge.TryMarkReplayComplete"/>.
        /// </summary>
        /// <remarks>
        /// Call it once per dequeued request, before disposing the request. Do not call it when the
        /// replay itself failed with <see cref="BackgroundRequestQueuedException"/>: the request was
        /// queued again and the new entry keeps the deferred work; still dispose the dequeued request.
        /// Deferred work is keyed by the replay dedupe key, so queued requests that share a key share
        /// one deferred job.
        /// </remarks>
        /// <param name="request">The dequeued request.</param>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        public void CompleteReplay(UHttpRequest request)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (_bridge is IDeferredBackgroundWorkBridge deferredBridge)
            {
                var replayKey = GetReplayDedupeKey(request);
                if (!string.IsNullOrWhiteSpace(replayKey))
                    deferredBridge.TryMarkReplayComplete(replayKey);
            }

            Interlocked.Increment(ref _replayed);
        }

        /// <summary>
        /// Disposes every request still in the replay queue and releases their deferred background
        /// work. Afterwards nothing is queued: an expired request fails as an unqueued expiry. Requests
        /// already dequeued stay with their caller. Calling it more than once is a no-op.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            var discarded = _queue.Close();
            var deferredBridge = _bridge as IDeferredBackgroundWorkBridge;
            for (int i = 0; i < discarded.Length; i++)
            {
                var request = discarded[i];
                if (deferredBridge != null)
                {
                    try
                    {
                        var replayKey = GetReplayDedupeKey(request);
                        if (!string.IsNullOrWhiteSpace(replayKey))
                            deferredBridge.TryMarkReplayComplete(replayKey);
                    }
                    catch (Exception ex)
                    {
                        TurboDiagnostics.Log("[TurboHTTP] Background replay: releasing deferred work failed", ex);
                    }
                }

                try
                {
                    request.Dispose();
                }
                catch (Exception ex)
                {
                    TurboDiagnostics.Log("[TurboHTTP] Background replay: disposing a queued request failed", ex);
                }
            }
        }

        private async Task InvokeWithBackgroundPolicyAsync(
            DispatchFunc next,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            IBackgroundExecutionScope scope = null;
            CancellationTokenSource linkedCts = null;
            var effectiveToken = cancellationToken;

            if (_bridge != null)
            {
                scope = await AcquireScopeSafelyAsync(context, cancellationToken).ConfigureAwait(false);
                if (scope != null)
                {
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        scope.ExpirationToken);
                    effectiveToken = linkedCts.Token;
                }
            }

            try
            {
                await next(request, handler, context, effectiveToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                if (!_policy.QueueOnAppPause
                    || !ShouldQueueOnCancellation(scope, cancellationToken, _policy.GracePeriodBeforeQueue))
                {
                    if (IsExpiryCancellation(scope, cancellationToken))
                        throw CreateExpiredNotQueuedException(ex);

                    throw;
                }

                Interlocked.Increment(ref _expired);
                context.RecordEvent("mobile.bg.expired");

                if (!IsReplayable(request))
                {
                    Interlocked.Increment(ref _dropped);
                    throw CreateExpiredNotQueuedException(ex);
                }

                // A body that cannot be copied leaves nothing to queue: the request is dropped, and the
                // copy failure never replaces the expiry the caller is told about (#987).
                UHttpRequest clone;
                try
                {
                    clone = request.Clone();
                }
                catch (Exception cloneFailure)
                {
                    TurboDiagnostics.Log("[TurboHTTP] Background replay: copying an expired request failed", cloneFailure);
                    Interlocked.Increment(ref _dropped);
                    throw CreateExpiredNotQueuedException(ex);
                }

                // The original ran and was cancelled mid-flight; the transport does not report whether
                // any request byte was written, so the server may have received it (#986).
                clone.WithMetadata(BackgroundRequestBuilderExtensions.MayHaveReachedServerMetadataKey, true);

                // The queue owns the clone once it is enqueued; a refused clone is disposed here.
                if (!_queue.TryEnqueue(clone))
                {
                    clone.Dispose();
                    Interlocked.Increment(ref _dropped);
                    throw CreateExpiredNotQueuedException(ex);
                }

                var replayKey = GetReplayDedupeKey(request);
                if (_bridge is IDeferredBackgroundWorkBridge deferredBridge &&
                    !string.IsNullOrWhiteSpace(replayKey) &&
                    deferredBridge.TryEnqueueDeferredWork(replayKey))
                {
                    context.RecordEvent("mobile.bg.deferred.enqueued");
                }

                RaiseRequestQueued(replayKey, scope?.ScopeId);

                throw new BackgroundRequestQueuedException(
                    replayKey,
                    scope?.ScopeId,
                    effectiveToken);
            }
            finally
            {
                linkedCts?.Dispose();
                if (scope != null)
                {
                    context.RecordEvent("mobile.bg.release");
                    await scope.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private void RaiseRequestQueued(string replayKey, string scopeId)
        {
            var handler = RequestQueued;
            if (handler == null)
                return;

            try
            {
                handler(this, new BackgroundRequestQueuedEventArgs(replayKey, scopeId));
            }
            catch (Exception ex)
            {
                // The replay key may carry the request URI (query secrets): it is not logged.
                TurboDiagnostics.Log("[TurboHTTP] Background replay: a RequestQueued handler threw", ex);
            }
        }

        private async Task<IBackgroundExecutionScope> AcquireScopeSafelyAsync(
            RequestContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                context.RecordEvent("mobile.bg.acquire.start");
                var scope = await _bridge.AcquireAsync(context, cancellationToken).ConfigureAwait(false);
                if (scope != null)
                    context.RecordEvent("mobile.bg.acquire.success");

                return scope;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsReplayable(UHttpRequest request)
        {
            if (request == null)
                return false;

            // RFC 9110 section 9.2.2: a request cancelled in flight may already have been applied, so
            // a non-idempotent one is replayed only when the caller said its replay is safe (#986).
            if (!request.Method.IsIdempotent()
                && !BackgroundRequestBuilderExtensions.IsNonIdempotentBackgroundReplayAllowed(request))
            {
                return false;
            }

            // A non-replayable body cannot be copied into the queue, whatever
            // BackgroundNetworkingPolicy.RequireReplayableBodyForQueue says (#987).
            return request.Content.Replayability != RequestBodyReplayability.NonReplayable;
        }

        // The platform ended background execution, not the caller: the cancellation is the scope's.
        private static bool IsExpiryCancellation(IBackgroundExecutionScope scope, CancellationToken requestToken)
        {
            return scope != null
                && !requestToken.IsCancellationRequested
                && scope.ExpirationToken.IsCancellationRequested;
        }

        // A request the caller did not cancel fails as a fault, not as an OperationCanceledException
        // (#985), so callers that drop cancellations silently (the buffered bridge, SendCoroutine)
        // still report it. Cancelled, not NetworkError: the retry policy must not re-send while the
        // platform has ended background execution.
        private static UHttpException CreateExpiredNotQueuedException(OperationCanceledException cancellation)
        {
            return new UHttpException(new UHttpError(
                UHttpErrorType.Cancelled,
                "Background execution time expired before the request completed, and the request was not queued for replay.",
                cancellation));
        }

        private static bool ShouldQueueOnCancellation(
            IBackgroundExecutionScope scope,
            CancellationToken requestToken,
            TimeSpan gracePeriodBeforeQueue)
        {
            if (scope == null)
                return false;

            if (requestToken.IsCancellationRequested || !scope.ExpirationToken.IsCancellationRequested)
                return false;

            if (gracePeriodBeforeQueue < TimeSpan.Zero)
                gracePeriodBeforeQueue = TimeSpan.Zero;

            try
            {
                var remainingBudget = scope.RemainingBudget;
                if (remainingBudget < TimeSpan.Zero)
                    remainingBudget = TimeSpan.Zero;

                return remainingBudget <= gracePeriodBeforeQueue;
            }
            catch
            {
                return true;
            }
        }

        private static string GetReplayDedupeKey(UHttpRequest request)
        {
            if (request == null)
                return null;

            if (request.Metadata != null &&
                request.Metadata.TryGetValue(RequestMetadataKeys.BackgroundReplayDedupeKey, out var value) &&
                value is string configured &&
                !string.IsNullOrWhiteSpace(configured))
            {
                return configured;
            }

            return ComputeDefaultReplayDedupeKey(request.Method, request.Uri);
        }

        /// <summary>
        /// The default replay dedupe key: <c>"sha256:"</c> followed by the lowercase hex SHA-256 of
        /// the UTF-8 bytes of the upper-case method, a line feed and the absolute URI. The key is
        /// handed to deferred background work (WorkManager input data and unique work name on
        /// Android) and exposed on <see cref="BackgroundRequestQueuedException"/> and
        /// <see cref="BackgroundRequestQueuedEventArgs"/>, so it must not carry the URL itself
        /// (query values and userinfo can be secrets). Identical method and URL give the same key,
        /// which keeps deduplication of deferred work.
        /// </summary>
        internal static string ComputeDefaultReplayDedupeKey(HttpMethod method, Uri uri)
        {
            string target;
            if (uri == null)
                target = string.Empty;
            else if (uri.IsAbsoluteUri)
                target = uri.AbsoluteUri;
            else
                target = uri.OriginalString;

            var input = Encoding.UTF8.GetBytes(method.ToUpperString() + "\n" + target);
            byte[] hash;
            using (var sha256 = SHA256.Create())
                hash = sha256.ComputeHash(input);

            const string Alphabet = "0123456789abcdef";
            var chars = new char[DefaultReplayKeyPrefix.Length + (hash.Length * 2)];
            DefaultReplayKeyPrefix.CopyTo(0, chars, 0, DefaultReplayKeyPrefix.Length);
            var offset = DefaultReplayKeyPrefix.Length;
            for (var i = 0; i < hash.Length; i++)
            {
                chars[offset + (i * 2)] = Alphabet[hash[i] >> 4];
                chars[offset + (i * 2) + 1] = Alphabet[hash[i] & 0xF];
            }

            return new string(chars);
        }

        private sealed class BoundedRequestQueue
        {
            private readonly int _capacity;
            private readonly object _gate = new object();
            private readonly Queue<UHttpRequest> _inner = new Queue<UHttpRequest>();
            private bool _closed;

            internal BoundedRequestQueue(int capacity)
            {
                if (capacity <= 0)
                    throw new ArgumentOutOfRangeException(nameof(capacity), "Must be > 0.");
                _capacity = capacity;
            }

            internal int Count
            {
                get
                {
                    lock (_gate)
                    {
                        return _inner.Count;
                    }
                }
            }

            internal bool TryEnqueue(UHttpRequest request)
            {
                lock (_gate)
                {
                    if (_closed || _inner.Count >= _capacity)
                        return false;

                    _inner.Enqueue(request);
                    return true;
                }
            }

            internal bool TryDequeue(out UHttpRequest request)
            {
                lock (_gate)
                {
                    if (_inner.Count == 0)
                    {
                        request = null;
                        return false;
                    }

                    request = _inner.Dequeue();
                    return true;
                }
            }

            // Refuses every later enqueue and hands the queued requests to the caller, who disposes them.
            internal UHttpRequest[] Close()
            {
                lock (_gate)
                {
                    _closed = true;
                    var drained = _inner.ToArray();
                    _inner.Clear();
                    return drained;
                }
            }
        }
    }
}
