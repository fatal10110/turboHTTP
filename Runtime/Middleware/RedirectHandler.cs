using System;
using System.Collections.Generic;
using System.Net;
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
    /// runs, so they still see each hop (e.g. Set-Cookie on a 302, RFC 6265 section 5.3).
    /// </summary>
    internal interface IRedirectResponseObserver
    {
        /// <param name="hopRequestUri">Request-uri of the hop that produced the response.</param>
        void OnRedirectResponse(Uri hopRequestUri, HttpHeaders headers, RequestContext context);

        /// <summary>
        /// Called with each derived hop request before it is dispatched, after the redirect
        /// interceptor has applied its cross-origin header stripping. The observer may adjust the
        /// request's headers (e.g. compute the Cookie header for the hop's request-uri, RFC 6265
        /// section 5.4).
        /// </summary>
        void OnRedirectRequest(UHttpRequest hopRequest, RequestContext context);
    }

    internal sealed class RedirectHandler : IHttpHandler
    {
        internal const string ResponseObserversStateKey = "TurboHTTP.Middleware.RedirectResponseObservers";
        internal const string ActiveScopeDepthStateKey = "TurboHTTP.Middleware.RedirectActiveDepth";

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
        private readonly HashSet<string> _visitedTargets = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _redirectChain = new List<string>();
        private readonly TaskCompletionSource<object> _completion =
            new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly IRedirectResponseObserver[] _responseObservers;
        private UHttpRequest _currentRequest;

        // Next hop recorded by OnResponseStartAsync, dispatched by RunPendingHopsAsync. Written in
        // the hop's response callback and read after that hop's dispatch task completed (the await
        // orders the accesses); hops of one request run sequentially.
        private UHttpRequest _pendingHop;
        private int _redirectCount;
        private bool _sawInnerRequestStart;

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
            _totalTimeoutBudget = initialRequest.Timeout;
            _siteForCookies = initialRequest.Uri;
            // Hops recorded in context state and timeline events never carry user-info or query values (#795).
            _redirectChain.Add(UrlRedaction.RedactUrl(initialRequest.Uri.AbsoluteUri));

            // Snapshot: only observers registered by interceptors outside this redirect interceptor
            // (they ran first). Interceptors inside it see every hop response themselves.
            _responseObservers = context.GetState<IRedirectResponseObserver[]>(ResponseObserversStateKey);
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
            if (context.GetState(ActiveScopeDepthStateKey, 0) > 0)
                return;

            var existing = context.GetState<IRedirectResponseObserver[]>(ResponseObserversStateKey);
            if (existing == null)
            {
                context.SetState(ResponseObserversStateKey, new[] { observer });
                return;
            }

            for (int i = 0; i < existing.Length; i++)
            {
                if (ReferenceEquals(existing[i], observer))
                    return;
            }

            var updated = new IRedirectResponseObserver[existing.Length + 1];
            Array.Copy(existing, updated, existing.Length);
            updated[existing.Length] = observer;
            context.SetState(ResponseObserversStateKey, updated);
        }

        /// <summary>Marks a redirect interceptor as running on <paramref name="context"/>.</summary>
        internal static void EnterRedirectScope(RequestContext context)
        {
            context.SetState(ActiveScopeDepthStateKey, context.GetState(ActiveScopeDepthStateKey, 0) + 1);
        }

        /// <summary>Ends the scope opened by <see cref="EnterRedirectScope"/>.</summary>
        internal static void ExitRedirectScope(RequestContext context)
        {
            var depth = context.GetState(ActiveScopeDepthStateKey, 0);
            context.SetState(ActiveScopeDepthStateKey, depth > 0 ? depth - 1 : 0);
        }

        internal Task Completion => _completion.Task;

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
                            _completion.TrySetResult(null);
                        }
                        catch (Exception ex)
                        {
                            _completion.TrySetException(ex);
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
                        RedirectInterceptor.CreateRedirectError(
                            UHttpErrorType.InvalidRequest,
                            $"Redirect limit exceeded ({_options.MaxRedirects})."),
                        context);
                    return;
                }

                if (RedirectInterceptor.IsHttpsToHttpDowngrade(_currentRequest.Uri, targetUri) &&
                         !_options.AllowHttpsToHttpDowngrade)
                {
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                    CompleteWithError(
                        RedirectInterceptor.CreateRedirectError(
                            UHttpErrorType.InvalidRequest,
                            $"Blocked insecure redirect downgrade from '{UrlRedaction.Origin(_currentRequest.Uri)}' to '{UrlRedaction.Origin(targetUri)}'."),
                        context);
                    return;
                }

                var loopKey = RedirectInterceptor.BuildLoopKey(
                    RedirectInterceptor.ResolveFollowUpMethod(_currentRequest.Method, (HttpStatusCode)statusCode),
                    targetUri);
                if (!_visitedTargets.Add(loopKey))
                {
                    await DiscardBodyAsync(body).ConfigureAwait(false);
                    CompleteWithError(
                        RedirectInterceptor.CreateRedirectError(
                            UHttpErrorType.InvalidRequest,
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
                _redirectChain.Add(UrlRedaction.RedactUrl(targetUri.AbsoluteUri));
                _context.SetState("RedirectChain", _redirectChain.ToArray());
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
            }
            catch (OperationCanceledException)
            {
                _completion.TrySetCanceled();
            }
            catch (UHttpException ex)
            {
                CompleteWithError(ex, context);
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
        /// recorded hop fails <see cref="Completion"/> instead of leaving it pending (#799).
        /// </summary>
        internal async Task RunPendingHopsAsync()
        {
            while (true)
            {
                if (_completion.Task.IsCompleted)
                    return;

                var hop = _pendingHop;
                if (hop == null)
                {
                    _completion.TrySetException(new InvalidOperationException(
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
                    _completion.TrySetCanceled();
                    return;
                }
                catch (Exception ex)
                {
                    CompleteWithDispatchException(ex);
                    return;
                }
            }
        }

        private void NotifyResponseObservers(HttpHeaders headers, RequestContext context)
        {
            var observers = _responseObservers;
            if (observers == null)
                return;

            for (int i = 0; i < observers.Length; i++)
                observers[i].OnRedirectResponse(_currentRequest.Uri, headers, context);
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
                _completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
            }
        }

        private void CompleteWithDispatchException(Exception exception)
        {
            if (_completion.Task.IsCompleted)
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

            _completion.TrySetException(exception ?? mapped);
        }

        private async ValueTask DiscardBodyAsync(IResponseBodySource body)
        {
            await ResponseBodyDiscardHelper
                .DiscardAsync(body, _cancellationToken, _responseDiscardTimeout)
                .ConfigureAwait(false);
        }
    }
}
