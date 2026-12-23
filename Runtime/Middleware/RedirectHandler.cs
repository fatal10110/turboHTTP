using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    /// <summary>
    /// Notified of every redirect response a <see cref="RedirectHandler"/> consumes (the 3xx
    /// response never reaches the handlers above it). Interceptors that sit outside the redirect
    /// interceptor register through <see cref="RedirectHandler.AddResponseObserver"/> before it
    /// runs, so they still see each hop (e.g. Set-Cookie on a 302, RFC 6265 section 5.3). The hop
    /// request callback (<see cref="IRedirectHopRequestObserver.OnRedirectRequest"/>) lives in Core
    /// so modules that do not reference Middleware (Auth, #738) can observe hops too.
    /// </summary>
    internal interface IRedirectResponseObserver : IRedirectHopRequestObserver
    {
        /// <param name="hopRequestUri">Request-uri of the hop that produced the response.</param>
        void OnRedirectResponse(Uri hopRequestUri, HttpHeaders headers, RequestContext context);
    }

    internal sealed class RedirectHandler : IHttpHandler
    {
        internal const string ResponseObserversStateKey = RedirectHopObservers.ObserversStateKey;
        internal const string ActiveScopeDepthStateKey = RedirectHopObservers.ActiveScopeDepthStateKey;

        // Values of _outcome besides the ExceptionDispatchInfo of a failure.
        private static readonly object Succeeded = new object();
        private static readonly object Canceled = new object();

        // The scope depths of a pipeline with up to two redirect interceptors, boxed once (#794).
        private static readonly object[] BoxedDepths = { 0, 1, 2 };

        private readonly IHttpHandler _inner;
        private readonly DispatchFunc _dispatch;
        private readonly RedirectInterceptor.RedirectOptions _options;
        private readonly RequestContext _context;
        private readonly CancellationToken _cancellationToken;
        private readonly TimeSpan _responseDiscardTimeout;
        private readonly TimeSpan _totalTimeoutBudget;

        // The chain's site for cookies (RFC 6265bis section 5.2): the first request's URI. Every hop's
        // RequestMetadataKeys.IsCrossSiteRequest is a site comparison against it (#801).
        private readonly Uri _siteForCookies;

        // Loop keys of the followed hops; null until the first redirect (#794).
        private HashSet<string> _visitedTargets;

        // How the chain ended: null while it runs, then Succeeded, Canceled or the ExceptionDispatchInfo of the
        // failure. The first outcome wins (compare-exchange): a callback may run on another thread than the chain.
        // It is read only after the dispatch that could set it has returned, so nothing has to wait for it (#794).
        private object _outcome;

        // Hop observers registered outside this redirect interceptor; those that are also
        // IRedirectResponseObserver get the hop responses too.
        private readonly IRedirectHopRequestObserver[] _responseObservers;
        private UHttpRequest _currentRequest;

        // Next hop recorded by OnResponseStartAsync, dispatched by RunPendingHopsAsync. Written in
        // the hop's response callback and read after that hop's dispatch task completed (the await
        // orders the accesses); hops of one request run sequentially.
        private UHttpRequest _pendingHop;
        private int _redirectCount;
        private bool _sawInnerRequestStart;

        // A final response reached the handlers above, so its hop is UHttpResponse.Request. Written in the hop's
        // response callback, read after its dispatch task completed, like _pendingHop.
        private bool _deliveredResponse;

        internal RedirectHandler(
            IHttpHandler inner,
            DispatchFunc dispatch,
            UHttpRequest initialRequest,
            RedirectInterceptor.RedirectOptions options,
            RequestContext context,
            CancellationToken cancellationToken,
            TimeSpan responseDiscardTimeout)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
            _currentRequest = initialRequest ?? throw new ArgumentNullException(nameof(initialRequest));
            _options = options;
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _cancellationToken = cancellationToken;
            if (responseDiscardTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(responseDiscardTimeout));

            _responseDiscardTimeout = responseDiscardTimeout;
            // Timeout.InfiniteTimeSpan means no total budget (ApplyTotalRedirectTimeoutBudget, #1420).
            _totalTimeoutBudget = context.GetEffectiveTimeout(initialRequest);
            _siteForCookies = initialRequest.Uri;

            // Snapshot: only observers registered by interceptors outside this redirect interceptor
            // (they ran first). Interceptors inside it see every hop response themselves.
            _responseObservers = RedirectHopObservers.Snapshot(context);
        }

        /// <summary>
        /// Registers <paramref name="observer"/> for the redirect responses of every redirect
        /// interceptor that runs later on <paramref name="context"/>. Idempotent per observer.
        /// A no-op while a redirect interceptor is active on the context: the caller then runs
        /// inside it and sees every hop response itself.
        /// The array is copied on write; the hops of one request run sequentially.
        /// </summary>
        internal static void AddResponseObserver(RequestContext context, IRedirectResponseObserver observer)
        {
            RedirectHopObservers.Add(context, observer);
        }

        /// <summary>Marks a redirect interceptor as running on <paramref name="context"/>.</summary>
        internal static void EnterRedirectScope(RequestContext context)
        {
            SetScopeDepth(context, context.GetState(ActiveScopeDepthStateKey, 0) + 1);
        }

        /// <summary>Ends the scope opened by <see cref="EnterRedirectScope"/>.</summary>
        internal static void ExitRedirectScope(RequestContext context)
        {
            var depth = context.GetState(ActiveScopeDepthStateKey, 0);
            SetScopeDepth(context, depth > 0 ? depth - 1 : 0);
        }

        private static void SetScopeDepth(RequestContext context, int depth)
        {
            context.SetState(ActiveScopeDepthStateKey, depth < BoxedDepths.Length ? BoxedDepths[depth] : depth);
        }

        /// <summary>True once the chain has an outcome: a delivered response, a failure or a cancellation.</summary>
        internal bool IsCompleted => Volatile.Read(ref _outcome) != null;

        /// <summary>
        /// Throws the failure or the cancellation the chain ended with. An error already reported through
        /// <see cref="IHttpHandler.OnResponseError"/> is not thrown again.
        /// </summary>
        internal void ThrowIfFailed()
        {
            var outcome = Volatile.Read(ref _outcome);
            if (outcome is ExceptionDispatchInfo failure)
                failure.Throw();
            if (ReferenceEquals(outcome, Canceled))
                throw new TaskCanceledException();
        }

        private void TryComplete(object outcome)
        {
            Interlocked.CompareExchange(ref _outcome, outcome, null);
        }

        private void TryFail(Exception exception)
        {
            TryComplete(ExceptionDispatchInfo.Capture(exception));
        }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            _sawInnerRequestStart = true;
            _inner.OnRequestStart(request, context);
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            // The next hop until it is recorded for dispatch: disposed here when anything before that fails.
            UHttpRequest unrecordedHop = null;
            try
            {
                Uri targetUri;
                try
                {
                    if (!RedirectInterceptor.TryResolveRedirectTarget(_currentRequest.Uri, statusCode, headers, out targetUri))
                    {
                        try
                        {
                            await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
                            _deliveredResponse = true;
                            TryComplete(Succeeded);
                        }
                        catch (Exception ex)
                        {
                            TryFail(ex);
                            throw;
                        }

                        return;
                    }
                }
                catch (UHttpException ex)
                {
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                    CompleteWithError(ex, context);
                    return;
                }

                NotifyResponseObservers(headers, context);

                if (_redirectCount >= _options.MaxRedirects)
                {
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                    CompleteWithError(
                        RedirectInterceptor.CreateRedirectRefusal(
                            RedirectRefusalReason.HopLimitExceeded,
                            $"Redirect limit exceeded ({_options.MaxRedirects})."),
                        context);
                    return;
                }

                if (RedirectInterceptor.IsHttpsToHttpDowngrade(_currentRequest.Uri, targetUri) &&
                         !_options.AllowHttpsToHttpDowngrade)
                {
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                    CompleteWithError(
                        RedirectInterceptor.CreateRedirectRefusal(
                            RedirectRefusalReason.HttpsDowngrade,
                            $"Blocked insecure redirect downgrade from '{UrlRedaction.Origin(_currentRequest.Uri)}' to '{UrlRedaction.Origin(targetUri)}'."),
                        context);
                    return;
                }

                var loopKey = RedirectInterceptor.BuildLoopKey(
                    RedirectInterceptor.ResolveFollowUpMethod(_currentRequest.Method, (HttpStatusCode)statusCode),
                    targetUri);
                _visitedTargets ??= new HashSet<string>(StringComparer.Ordinal);
                if (!_visitedTargets.Add(loopKey))
                {
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                    CompleteWithError(
                        RedirectInterceptor.CreateRedirectRefusal(
                            RedirectRefusalReason.LoopDetected,
                            $"Redirect loop detected for target '{UrlRedaction.Origin(targetUri)}'."),
                        context);
                    return;
                }

                var crossOrigin = RedirectInterceptor.IsCrossOrigin(_currentRequest.Uri, targetUri);
                UHttpRequest newRequest;
                try
                {
                    newRequest = RedirectInterceptor.BuildRedirectRequest(
                        _currentRequest,
                        targetUri,
                        (HttpStatusCode)statusCode,
                        crossOrigin,
                        _options.CrossOriginStrippedHeaders,
                        _siteForCookies);
                    unrecordedHop = newRequest;

                    if (_options.EnforceRedirectTotalTimeout)
                        newRequest = RedirectInterceptor.ApplyTotalRedirectTimeoutBudget(newRequest, context, _totalTimeoutBudget);

                    NotifyRequestObservers(newRequest, context);
                }
                catch (UHttpException ex)
                {
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                    CompleteWithError(ex, context);
                    return;
                }

                await DiscardBodyAsync(body).ConfigureAwait(false);

                _redirectCount++;
                // The hop list is the "Redirect" timeline events; they never carry user-info or
                // query values (#795). No context state duplicates them (#796).
                _context.RecordEvent("Redirect", new Dictionary<string, object>
                {
                    { "from", UrlRedaction.RedactUrl(_currentRequest.Uri.AbsoluteUri) },
                    { "to", UrlRedaction.RedactUrl(targetUri.AbsoluteUri) },
                    { "status", statusCode },
                    { "hop", _redirectCount }
                });
                _context.UpdateRequest(newRequest);
                _currentRequest = newRequest;

                // Do not dispatch the next hop from inside this callback: the interceptors inside
                // the redirect interceptor (e.g. ConcurrencyInterceptor's permit) still hold this
                // hop's resources until its dispatch returns. RunPendingHopsAsync dispatches it
                // after that (#797).
                _pendingHop = newRequest;
                unrecordedHop = null;
            }
            catch (OperationCanceledException)
            {
                TryComplete(Canceled);
            }
            catch (UHttpException ex)
            {
                CompleteWithError(ex, context);
            }
            finally
            {
                unrecordedHop?.Dispose();
            }
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            CompleteWithError(error, context);
        }

        /// <summary>
        /// Dispatches the hop recorded by the previous hop's redirect response, one at a time,
        /// after the previous hop's dispatch has returned, so every hop releases what the
        /// interceptors inside the redirect interceptor hold before the next hop starts. Called by
        /// <see cref="RedirectInterceptor"/> once its first <c>next</c> call has returned.
        /// A dispatch (the first one included) that returns with neither a terminal callback nor a
        /// recorded hop fails the chain (#799); the chain always has an outcome when the task ends.
        /// A hop is disposed once its dispatch has returned (its upload may outlive its response). The hop whose
        /// response was delivered is <see cref="UHttpResponse.Request"/>: it stays usable and only a body it owns is
        /// released (#1763). The received request and its body are never released here.
        /// </summary>
        internal async Task RunPendingHopsAsync()
        {
            while (true)
            {
                if (IsCompleted)
                    return;

                var hop = _pendingHop;
                if (hop == null)
                {
                    TryFail(new InvalidOperationException(
                        "Redirect pipeline completed without delivering a terminal callback."));
                    return;
                }

                _pendingHop = null;
                try
                {
                    await _dispatch(hop, this, _context, _cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryComplete(Canceled);
                    ReleaseHop(hop);
                    return;
                }
                catch (Exception ex)
                {
                    CompleteWithDispatchException(ex);
                    ReleaseHop(hop);
                    return;
                }

                ReleaseHop(hop);
            }
        }

        // Called once the dispatch of the hop has returned.
        private void ReleaseHop(UHttpRequest hop)
        {
            if (_deliveredResponse)
            {
                try
                {
                    hop.ReleaseOwnedContent();
                }
                catch (Exception ex)
                {
                    // The response is delivered: a caller's stream or memory owner that fails to dispose must not
                    // fail the send, nor replace the failure the dispatch ended with.
                    TurboDiagnostics.Log("[TurboHTTP][Redirect] Releasing the body of the final hop failed", ex);
                }

                return;
            }

            // A body an inner interceptor put on this hop is sent by the next one too.
            _pendingHop?.TakeSharedContentFrom(hop);
            hop.Dispose();
        }

        /// <summary>Disposes a recorded hop that is not dispatched because the chain ended first.</summary>
        internal void DisposeUndispatchedHop()
        {
            _pendingHop?.Dispose();
            _pendingHop = null;
        }

        private void NotifyResponseObservers(HttpHeaders headers, RequestContext context)
        {
            var observers = _responseObservers;
            if (observers == null)
                return;

            for (int i = 0; i < observers.Length; i++)
            {
                if (observers[i] is IRedirectResponseObserver responseObserver)
                    responseObserver.OnRedirectResponse(_currentRequest.Uri, headers, context);
            }
        }

        private void NotifyRequestObservers(UHttpRequest hopRequest, RequestContext context)
        {
            var observers = _responseObservers;
            if (observers == null)
                return;

            for (int i = 0; i < observers.Length; i++)
                observers[i].OnRedirectRequest(hopRequest, context);
        }

        private void CompleteWithError(UHttpException error, RequestContext context)
        {
            try
            {
                _inner.OnResponseError(error, context);
                TryComplete(Succeeded);
            }
            catch (Exception ex)
            {
                TryFail(ex);
            }
        }

        private void CompleteWithDispatchException(Exception exception)
        {
            if (IsCompleted)
                return;

            if (exception is HandlerCallbackException handlerCallback && handlerCallback.InnerException != null)
                exception = handlerCallback.InnerException;

            var mapped = exception as UHttpException
                ?? new UHttpException(new UHttpError(
                    UHttpErrorType.Unknown,
                    exception?.Message ?? "Redirect dispatch failed.",
                    exception));

            if (_sawInnerRequestStart)
            {
                CompleteWithError(mapped, _context);
                return;
            }

            TryFail(exception ?? mapped);
        }

        // RFC 9110 section 15.4: a redirect's content is informational. Bounded in bytes as well as
        // time (#1494): the transport's self-drain when it has one, else at most
        // 64 KiB are read and a longer body is aborted, which closes its connection.
        private ValueTask DiscardBodyAsync(IResponseBodySource body)
        {
            return _context.DiscardResponseBodyAsync(body, _responseDiscardTimeout, _cancellationToken);
        }
    }
}
