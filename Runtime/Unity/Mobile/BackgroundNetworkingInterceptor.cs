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
        private readonly TimeSpan _budgetPollIntervalOverride;

        // The grace-period watch (#988): the in-flight requests it may cancel early and whether its one
        // budget poll loop runs. Both owned by _graceGate.
        private readonly object _graceGate = new object();
        private readonly List<GraceWatchEntry> _graceEntries = new List<GraceWatchEntry>();
        private bool _graceLoopRunning;

        private static readonly TimeSpan MinBudgetPollInterval = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan MaxBudgetPollInterval = TimeSpan.FromSeconds(1);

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

        // Tests: a fixed budget poll interval instead of the one derived from the grace period.
        internal BackgroundNetworkingInterceptor(
            BackgroundNetworkingPolicy policy,
            IBackgroundExecutionBridge bridge,
            TimeSpan budgetPollInterval)
            : this(policy, bridge)
        {
            _budgetPollIntervalOverride = budgetPollInterval;
        }

        /// <summary>Number of requests currently in the replay queue.</summary>
        public int Queued => _queue.Count;

        /// <summary>Number of <see cref="CompleteReplay"/> calls: replays the app reported as finished.</summary>
        public int Replayed => Volatile.Read(ref _replayed);

        /// <summary>Number of requests the background expiry (or the
        /// <see cref="BackgroundNetworkingPolicy.GracePeriodBeforeQueue"/> window) ended while queueing
        /// was allowed.</summary>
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
            GraceWatchEntry graceWatch = null;
            var effectiveToken = cancellationToken;

            if (_bridge != null)
            {
                scope = await AcquireScopeSafelyAsync(context, cancellationToken).ConfigureAwait(false);
                if (scope != null)
                {
                    // GracePeriodBeforeQueue (#988): only a policy that queues can cancel early, and only
                    // a request it can queue; a non-replayable one would be dropped, so it keeps running
                    // until the platform expiry. A zero or negative grace period leaves the expiry token
                    // as the only trigger.
                    if (_policy.QueueOnAppPause
                        && _policy.GracePeriodBeforeQueue > TimeSpan.Zero
                        && IsReplayable(request))
                    {
                        graceWatch = new GraceWatchEntry(scope);
                        linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken,
                            scope.ExpirationToken,
                            graceWatch.Token);
                    }
                    else
                    {
                        linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken,
                            scope.ExpirationToken);
                    }

                    effectiveToken = linkedCts.Token;
                }
            }

            try
            {
                if (graceWatch != null)
                    Watch(graceWatch);

                await next(request, handler, context, effectiveToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                // The platform ended background execution, or its budget fell inside the grace period:
                // the request is treated as expired whatever a later budget read says (#989).
                var expired = IsExpiryCancellation(scope, cancellationToken, graceWatch);
                if (!_policy.QueueOnAppPause || !expired)
                {
                    if (expired)
                        throw CreateExpiredNotQueuedException(ex);

                    throw;
                }

                Interlocked.Increment(ref _expired);
                context.RecordEvent("mobile.bg.expired");
                if (graceWatch != null && graceWatch.Triggered && !scope.ExpirationToken.IsCancellationRequested)
                    context.RecordEvent("mobile.bg.grace");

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
                // The request never waits for a budget read: the iOS read waits for the main thread, and
                // a main thread that waits for this request would deadlock. The poll loop may still be
                // reading this scope's budget after the scope is released; it ignores the result for a
                // request that left.
                linkedCts?.Dispose();
                if (graceWatch != null)
                    Unwatch(graceWatch);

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

        // The platform ended background execution (or its budget fell inside the grace period), not
        // the caller: the cancellation is the scope's. No budget is read here: a cancelled expiry token
        // is an expiry even when a later read reports budget again, as Android does after resume (#989).
        private static bool IsExpiryCancellation(
            IBackgroundExecutionScope scope,
            CancellationToken requestToken,
            GraceWatchEntry graceWatch)
        {
            return scope != null
                && !requestToken.IsCancellationRequested
                && (scope.ExpirationToken.IsCancellationRequested
                    || (graceWatch != null && graceWatch.Triggered));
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

        private TimeSpan GetBudgetPollInterval(TimeSpan gracePeriod)
        {
            if (_budgetPollIntervalOverride > TimeSpan.Zero)
                return _budgetPollIntervalOverride;

            // Half the grace period, so a budget counting down is read at least once inside the
            // window. Bounded: the iOS read hops to the main thread, so it is not polled tightly.
            var interval = TimeSpan.FromTicks(gracePeriod.Ticks / 2);
            if (interval < MinBudgetPollInterval)
                return MinBudgetPollInterval;

            return interval > MaxBudgetPollInterval ? MaxBudgetPollInterval : interval;
        }

        // Starts watching a request that the grace period may cancel early. One poll loop serves every
        // watched request of this interceptor; it starts with the first one and ends once none is left.
        private void Watch(GraceWatchEntry entry)
        {
            bool start;
            lock (_graceGate)
            {
                _graceEntries.Add(entry);
                start = !_graceLoopRunning;
                _graceLoopRunning = true;
            }

            // The loop owns itself: it catches every failure and clears _graceLoopRunning when it ends.
            if (start)
                _ = Task.Run(RunGraceLoopAsync);
        }

        // Ends the watch of a request that finished, without waiting for a budget read in flight.
        private void Unwatch(GraceWatchEntry entry)
        {
            lock (_graceGate)
            {
                _graceEntries.Remove(entry);
            }

            entry.Release();
        }

        // Reads the budget at once, then every poll interval, while a request is watched. One read
        // stands for every watched request: the bundled bridges report one process-wide budget (iOS
        // backgroundTimeRemaining, the Android pause budget). It reads the newest scope the platform
        // has not expired, the one least likely to have ended. The read runs on the thread pool and at
        // most one is in flight: the iOS read waits for the main thread.
        private async Task RunGraceLoopAsync()
        {
            try
            {
                while (true)
                {
                    IBackgroundExecutionScope probe = null;
                    lock (_graceGate)
                    {
                        if (_graceEntries.Count == 0)
                        {
                            _graceLoopRunning = false;
                            return;
                        }

                        for (var i = _graceEntries.Count - 1; i >= 0; i--)
                        {
                            if (!_graceEntries[i].ExpirationToken.IsCancellationRequested)
                            {
                                probe = _graceEntries[i].Scope;
                                break;
                            }
                        }
                    }

                    // The policy is used as is, so it is read again on every round.
                    var gracePeriod = _policy.GracePeriodBeforeQueue;
                    if (probe != null && _policy.QueueOnAppPause && IsInsideGracePeriod(probe, gracePeriod))
                        FireWatchedRequests();

                    await Task.Delay(GetBudgetPollInterval(gracePeriod)).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Fail open: without the loop only the platform expiry queues a request. The next
                // watched request starts a new loop.
                TurboDiagnostics.Log("[TurboHTTP] Background grace period: the budget poll failed", ex);
                lock (_graceGate)
                {
                    _graceLoopRunning = false;
                }
            }
        }

        // The budget is inside the grace period: every watched request is cancelled and queued.
        private void FireWatchedRequests()
        {
            GraceWatchEntry[] fired;
            lock (_graceGate)
            {
                fired = _graceEntries.ToArray();
                _graceEntries.Clear();
            }

            for (var i = 0; i < fired.Length; i++)
                fired[i].Fire();
        }

        // Above zero and below the grace period. An unknown budget (TimeSpan.MaxValue, the iOS and
        // Android foreground reading) or a failed read is never inside it (fail open, #87).
        private static bool IsInsideGracePeriod(IBackgroundExecutionScope scope, TimeSpan gracePeriod)
        {
            TimeSpan remaining;
            try
            {
                remaining = scope.RemainingBudget;
            }
            catch (Exception)
            {
                return false;
            }

            return remaining > TimeSpan.Zero
                && remaining < gracePeriod
                && remaining != TimeSpan.MaxValue;
        }

        /// <summary>
        /// One request the grace period may cancel early (#988): its scope, and the source the poll
        /// loop cancels, linked into the request's token.
        /// </summary>
        /// <remarks>
        /// The trigger source has one owner at a time. The request releases it when it finishes
        /// (<see cref="Release"/>); when the loop is cancelling it at that moment (<see cref="Fire"/>),
        /// the loop disposes it once the cancellation returns. The request disposes its linked source
        /// before it releases the entry.
        /// </remarks>
        private sealed class GraceWatchEntry
        {
            private const int Watching = 0;
            private const int Firing = 1;
            private const int Fired = 2;
            private const int Released = 3;

            private readonly CancellationTokenSource _trigger = new CancellationTokenSource();
            private int _state;

            internal GraceWatchEntry(IBackgroundExecutionScope scope)
            {
                Scope = scope;
                ExpirationToken = scope.ExpirationToken;
                Token = _trigger.Token;
            }

            internal IBackgroundExecutionScope Scope { get; }

            internal CancellationToken ExpirationToken { get; }

            // Captured: the token stays readable after the source is disposed.
            internal CancellationToken Token { get; }

            internal bool Triggered => Token.IsCancellationRequested;

            // Poll loop only.
            internal void Fire()
            {
                if (Interlocked.CompareExchange(ref _state, Firing, Watching) != Watching)
                    return;

                try
                {
                    _trigger.Cancel();
                }
                catch (AggregateException ex)
                {
                    // A registration threw; the token is cancelled regardless.
                    TurboDiagnostics.Log("[TurboHTTP] Background grace period: a cancellation callback threw", ex);
                }

                // The request left while the cancellation ran: it handed the disposal to the loop.
                if (Interlocked.CompareExchange(ref _state, Fired, Firing) != Firing)
                    _trigger.Dispose();
            }

            // The request, once, after its linked source was disposed.
            internal void Release()
            {
                if (Interlocked.Exchange(ref _state, Released) != Firing)
                    _trigger.Dispose();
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
