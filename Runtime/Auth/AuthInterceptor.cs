#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// Interceptor that adds authentication headers to requests.
    /// Supports Bearer tokens (default), Basic auth, and custom schemes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Target scope: with <see cref="AuthInterceptorOptions.AllowedOrigins"/> set, the token is
    /// attached only to requests whose origin (scheme, host, port) is in that list (RFC 6750
    /// section 5.3, RFC 9110 section 11.6.2). Without it the token is attached for every origin the
    /// client is used with, so use a dedicated client per authenticated origin or set the list.
    /// </para>
    /// <para>
    /// Cleartext guard: by default the token is attached only to <c>https</c> requests and to
    /// loopback hosts (<c>localhost</c>, <c>127.0.0.0/8</c>, <c>::1</c>); any other request, such as
    /// a plain <c>http://</c> URL, passes through without an <c>Authorization</c> header from the
    /// interceptor and the token provider is not asked (RFC 6750 section 5.3, RFC 7617 section 4).
    /// This holds for every scheme (Bearer, Basic, custom) and also for allowed origins that use
    /// <c>http</c>. Set <see cref="AuthInterceptorOptions.AllowCleartext"/> to send the credential
    /// over cleartext anyway.
    /// </para>
    /// <para>
    /// A request that already carries an <c>Authorization</c> header (for example one set with
    /// <see cref="AuthBuilderExtensions.WithBearerToken"/>) is sent unchanged unless
    /// <see cref="AuthInterceptorOptions.OverrideExistingAuthorization"/> is set.
    /// </para>
    /// <para>
    /// A request with <see cref="RequestMetadataKeys.SkipAuth"/> set to <c>true</c> passes through without a
    /// credential from the interceptor, and the token provider is not asked. A token provider that calls its
    /// token endpoint through the same client must set it on that request, or the request asks the provider
    /// again; <see cref="OAuthClient"/> sets it on its token and discovery requests.
    /// </para>
    /// <para>
    /// Redirect guard: the credential is also bound to the origin of the first request this
    /// interceptor sees for a given <see cref="RequestContext"/>. When the interceptor runs inside a
    /// <c>RedirectInterceptor</c> and a redirect hop targets a different origin, no
    /// <c>Authorization</c> header is attached to that hop (RFC 9110 section 15.4), even when the
    /// other origin is allowed, so the interceptor order does not decide whether a token leaks.
    /// </para>
    /// <para>
    /// Return hops (A to B to A) carry the credential again in either order (#738). Inside a
    /// <c>RedirectInterceptor</c> (redirect outer, auth inner) the interceptor sees every hop and
    /// attaches the credential to the hop back to the original origin. Outside it, the interceptor
    /// sees only the first request; the redirect interceptor removes <c>Authorization</c> on the hop
    /// to the other origin, so the interceptor observes the redirect hops and puts back the
    /// <c>Authorization</c> value it attached on a hop to the original origin that carries none (still
    /// subject to the allowed origins and the cleartext guard). A credential the caller set on the
    /// request is not restored. Neither order sends the interceptor's credential to the other origin.
    /// </para>
    /// <para>
    /// Token provider waits (<see cref="IAuthTokenProvider.GetTokenAsync"/> and, for
    /// <see cref="AuthInterceptorOptions.RetryOnUnauthorized"/>,
    /// <see cref="IAuthTokenInvalidator.InvalidateTokenAsync"/>) are bounded by the request's
    /// <see cref="UHttpRequest.Timeout"/>; a provider that does not answer in time fails the request
    /// with <see cref="UHttpErrorType.Timeout"/>.
    /// </para>
    /// </remarks>
    public sealed class AuthInterceptor : IHttpInterceptor, IInterceptorRole, IRedirectHopRequestObserver
    {
        // Pipeline ordering role, checked by UHttpClient (#55).
        InterceptorRole IInterceptorRole.Role => InterceptorRole.Auth;

        private static int s_nextInstanceId;

        // Bound for draining the body of a 401 that is retried (same bound as the retry interceptor).
        private static readonly TimeSpan RejectedResponseDiscardTimeout = TimeSpan.FromSeconds(2);

        private readonly IAuthTokenProvider _tokenProvider;

        // Set only with AuthInterceptorOptions.RetryOnUnauthorized; null disables the 401 retry.
        private readonly IAuthTokenInvalidator _invalidator;
        private readonly string _scheme;
        private readonly string _originStateKey;

        // Context state: the Authorization value this interceptor attached while running outside a
        // redirect interceptor, put back on a return hop to the bound origin (#738).
        private readonly string _returnHopStateKey;

        // Immutable snapshot of AuthInterceptorOptions.AllowedOrigins; empty = every origin.
        private readonly Uri[] _allowedOrigins;
        private readonly bool _overrideExistingAuthorization;

        // AuthInterceptorOptions.AllowCleartext; false = credential only over https or loopback (#739).
        private readonly bool _allowCleartext;

        // The last token and its Authorization value (#756); null = none kept. One instance serves concurrent
        // requests: the pair is immutable, published through Volatile, and used only when its token equals the one
        // the provider returned for this request. Which request may carry the value is decided per request before.
        private AuthorizationValue _lastAuthorization;

        /// <summary>
        /// Creates an interceptor that attaches the token to <c>https</c> and loopback requests for
        /// every origin and leaves a request that already carries an <c>Authorization</c> header
        /// unchanged. Use
        /// <see cref="AuthInterceptor(IAuthTokenProvider, AuthInterceptorOptions)"/> to restrict the
        /// origins.
        /// </summary>
        /// <param name="tokenProvider">Provider that supplies auth tokens</param>
        /// <param name="scheme">Auth scheme (e.g., "Bearer", "Basic"). Default: "Bearer"</param>
        public AuthInterceptor(IAuthTokenProvider tokenProvider, string scheme = "Bearer")
            : this(
                tokenProvider,
                scheme,
                Array.Empty<Uri>(),
                overrideExistingAuthorization: false,
                retryOnUnauthorized: false,
                allowCleartext: false)
        {
        }

        /// <summary>
        /// Creates an interceptor configured by <paramref name="options"/>: the scheme, the origins
        /// the token may be sent to, whether an existing <c>Authorization</c> header is replaced, and
        /// whether the token may be sent over cleartext <c>http</c>. The options are copied; later changes to them have no effect on this interceptor.
        /// </summary>
        /// <param name="tokenProvider">Provider that supplies auth tokens</param>
        /// <param name="options">Scheme, allowed origins and override setting</param>
        /// <exception cref="ArgumentNullException"><paramref name="tokenProvider"/> or
        /// <paramref name="options"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">The scheme contains CR or LF, an allowed origin is
        /// <c>null</c>, not an absolute <c>http</c>/<c>https</c> URI, or has user info, a path, a
        /// query or a fragment, or <see cref="AuthInterceptorOptions.RetryOnUnauthorized"/> is set and
        /// <paramref name="tokenProvider"/> does not implement <see cref="IAuthTokenInvalidator"/>.</exception>
        public AuthInterceptor(IAuthTokenProvider tokenProvider, AuthInterceptorOptions options)
            : this(
                tokenProvider,
                (options ?? throw new ArgumentNullException(nameof(options))).Scheme,
                SnapshotOrigins(options),
                options.OverrideExistingAuthorization,
                options.RetryOnUnauthorized,
                options.AllowCleartext)
        {
        }

        private AuthInterceptor(
            IAuthTokenProvider tokenProvider,
            string scheme,
            Uri[] allowedOrigins,
            bool overrideExistingAuthorization,
            bool retryOnUnauthorized,
            bool allowCleartext)
        {
            _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
            if (retryOnUnauthorized)
            {
                _invalidator = tokenProvider as IAuthTokenInvalidator ?? throw new ArgumentException(
                    "RetryOnUnauthorized requires a token provider that implements IAuthTokenInvalidator.",
                    "options");
            }

            if (scheme != null && (scheme.Contains('\r') || scheme.Contains('\n')))
                throw new ArgumentException("Auth scheme must not contain CR or LF characters", nameof(scheme));
            _scheme = scheme;
            _allowedOrigins = allowedOrigins;
            _overrideExistingAuthorization = overrideExistingAuthorization;
            _allowCleartext = allowCleartext;
            var instanceId = Interlocked.Increment(ref s_nextInstanceId).ToString(CultureInfo.InvariantCulture);
            _originStateKey = "TurboHTTP.Auth.AuthInterceptor.Origin." + instanceId;
            _returnHopStateKey = "TurboHTTP.Auth.AuthInterceptor.ReturnHop." + instanceId;
        }

        /// <summary>Adds the token of the configured provider to requests as an <c>Authorization</c> header, only for the origins the interceptor allows (see the class remarks). Thread-safe.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            DispatchFunc self = null;
            self = async (request, handler, context, cancellationToken) =>
            {
                // A copy the interceptor before this one made for us is changed in place (#785).
                var ownsRequest = request.TryTakeHandOff(self);

                // Bind the redirect guard first, even for a request that is passed through: a skipped
                // first hop (e.g. caller-set Authorization) must still pin the origin, or a later
                // cross-origin redirect hop would bind to the other host and receive the token.
                var boundOrigin = IsBoundOrigin(request, context);
                if (!boundOrigin ||
                    IsSkipRequested(request) ||
                    (!_overrideExistingAuthorization && request.Headers.Contains("Authorization")) ||
                    !IsAllowedOrigin(request.Uri) ||
                    !IsProtectedTarget(request.Uri))
                {
                    if (ownsRequest)
                        request.HandOffTo(next);
                    await next(request, handler, context, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var token = await GetProviderTokenAsync(request, context, rejectedToken: null, cancellationToken)
                    .ConfigureAwait(false);

                if (_invalidator == null || string.IsNullOrEmpty(token) ||
                    request.Content.Replayability == RequestBodyReplayability.NonReplayable)
                {
                    await DispatchWithTokenAsync(
                        next, request, ownsRequest, token, handler, context, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                // RFC 6750 section 3.1 / RFC 9110 section 15.5.2: a 401 to a request that carried the
                // token refuses that token. Replace it once and resend; the second answer is final.
                // Each attempt sends its own copy, also of a request that was handed over: the second attempt
                // needs the request as it was received, without the first attempt's token and cookies.
                var detector = new UnauthorizedRetryHandler(handler, request.Uri, cancellationToken);
                await DispatchWithTokenAsync(
                    next, request, ownsRequest: false, token, detector, context, cancellationToken)
                    .ConfigureAwait(false);
                if (!detector.Rejected)
                    return;

                DropAuthorizationValue(token);
                var replacement = await GetProviderTokenAsync(request, context, token, cancellationToken)
                    .ConfigureAwait(false);
                detector.BeginFinalAttempt();
                await DispatchWithTokenAsync(
                    next, request, ownsRequest: false, replacement, detector, context, cancellationToken)
                    .ConfigureAwait(false);
            };
            return self;
        }

        private async Task DispatchWithTokenAsync(
            DispatchFunc next,
            UHttpRequest request,
            bool ownsRequest,
            string token,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            var requestForNext = request;
            string authorization = null;

            if (!string.IsNullOrEmpty(token))
            {
                if (token.Contains('\r') || token.Contains('\n'))
                    throw new ArgumentException("Auth token must not contain CR or LF characters");

                authorization = GetAuthorizationValue(token);
                if (!ownsRequest)
                    requestForNext = request.CreateDerived();
                try
                {
                    requestForNext.WithHeader("Authorization", authorization);
                }
                catch
                {
                    // A handed-over request is disposed by the interceptor that made it.
                    if (!ownsRequest)
                        requestForNext.Dispose();
                    throw;
                }
            }
            else
            {
                // The provider has no token any more: do not keep the last one.
                Volatile.Write(ref _lastAuthorization, null);
            }

            // Outside a redirect interceptor this interceptor never sees the hops: remember the value it
            // attached (null clears a value from an earlier attempt) and observe the hops, so a hop
            // back to the bound origin gets it again after a cross-origin hop stripped it (#738).
            // Registration happens before next() runs, where the redirect handler snapshots observers.
            if (context != null && !RedirectHopObservers.IsRedirectScopeActive(context))
            {
                context.SetState(_returnHopStateKey, authorization);
                if (authorization != null)
                    RedirectHopObservers.Add(context, this);
            }

            if (ownsRequest || !ReferenceEquals(requestForNext, request))
                requestForNext.HandOffTo(next);

            // Copy on the context while it is dispatched, caller's request restored after (also
            // before a 401 retry), copy disposed when next() fails (#758).
            await context.DispatchDerivedAsync(next, request, requestForNext, handler, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Redirect hop observer (#738): runs only when this interceptor sits outside the redirect
        /// interceptor and attached its credential to the first request. A hop to the bound origin that
        /// lost <c>Authorization</c> (a cross-origin hop before it stripped it) gets the attached value
        /// again; hops to any other origin, hops the guards reject and hops that already carry an
        /// <c>Authorization</c> header are left unchanged. Called by the redirect handler for one hop at
        /// a time.
        /// </summary>
        void IRedirectHopRequestObserver.OnRedirectRequest(UHttpRequest hopRequest, RequestContext context)
        {
            var uri = hopRequest?.Uri;
            if (context == null || uri == null || !uri.IsAbsoluteUri)
                return;

            var authorization = context.GetState<string>(_returnHopStateKey);
            var bound = context.GetState<Uri>(_originStateKey);
            if (authorization == null || bound == null ||
                !HttpOrigin.IsSameOrigin(bound, uri) ||
                !IsAllowedOrigin(uri) ||
                !IsProtectedTarget(uri) ||
                IsSkipRequested(hopRequest) ||
                hopRequest.Headers.Contains("Authorization"))
                return;

            hopRequest.WithHeader("Authorization", authorization);
        }

        /// <summary>
        /// Asks the provider for the token (or, with <paramref name="rejectedToken"/>, for its
        /// replacement) and waits at most the request's timeout (#744). The transport timeout starts
        /// only once the request is dispatched, so a hung provider would otherwise hang the request.
        /// The provider gets the caller's token; the bound ends only this wait (a refresh shared with
        /// other requests keeps running). No timer is created when the provider answers synchronously.
        /// </summary>
        private async ValueTask<string> GetProviderTokenAsync(
            UHttpRequest request,
            RequestContext context,
            string rejectedToken,
            CancellationToken cancellationToken)
        {
            var providerTask = CallProviderAsync(rejectedToken, cancellationToken);
            var timeout = context.GetEffectiveTimeout(request);
            if (providerTask.IsCompleted || timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
                return await providerTask.ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await AuthTaskWait.WaitAsync(providerTask, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                // One clause (IL2CPP, #320): the caller's cancellation and a provider's own
                // cancellation propagate unchanged; only the expired request budget becomes a timeout.
                if (cancellationToken.IsCancellationRequested || !timeoutCts.IsCancellationRequested ||
                    providerTask.IsCompleted)
                    throw;

                throw new UHttpException(new UHttpError(
                    UHttpErrorType.Timeout,
                    "The auth token provider did not return a token within the request timeout (" +
                    timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s).",
                    ex));
            }
        }

        private Task<string> CallProviderAsync(string rejectedToken, CancellationToken cancellationToken)
        {
            return rejectedToken == null
                ? _tokenProvider.GetTokenAsync(cancellationToken)
                : _invalidator.InvalidateTokenAsync(rejectedToken, cancellationToken);
        }

        private static bool IsSkipRequested(UHttpRequest request)
        {
            var metadata = request.MetadataView;
            return metadata != null &&
                   metadata.TryGetValue(RequestMetadataKeys.SkipAuth, out var raw) &&
                   raw is bool skip &&
                   skip;
        }

        // RFC 6750 section 5.3 / RFC 7617 section 4: credentials only over TLS, unless the request
        // stays on this machine (loopback) or the caller opted into cleartext (#739).
        private bool IsProtectedTarget(Uri uri)
        {
            if (_allowCleartext)
                return true;

            if (uri == null || !uri.IsAbsoluteUri)
                return false;

            return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                   OAuthConfig.IsLocalhostUri(uri);
        }

        private bool IsAllowedOrigin(Uri uri)
        {
            var allowed = _allowedOrigins;
            if (allowed.Length == 0)
                return true;

            if (uri == null || !uri.IsAbsoluteUri)
                return false;

            for (int i = 0; i < allowed.Length; i++)
            {
                if (HttpOrigin.IsSameOrigin(allowed[i], uri))
                    return true;
            }

            return false;
        }

        private static Uri[] SnapshotOrigins(AuthInterceptorOptions options)
        {
            var origins = options.AllowedOrigins;
            if (origins == null || origins.Count == 0)
                return Array.Empty<Uri>();

            var snapshot = new Uri[origins.Count];
            for (int i = 0; i < snapshot.Length; i++)
            {
                var origin = origins[i];
                if (origin == null || !origin.IsAbsoluteUri)
                    throw new ArgumentException("Allowed origins must be absolute URIs.", nameof(options));
                if (!string.Equals(origin.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(origin.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Allowed origins must use the http or https scheme.", nameof(options));
                if (origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" ||
                    origin.Query.Length != 0 || origin.Fragment.Length != 0)
                    throw new ArgumentException(
                        "Allowed origins are scheme, host and port only (no user info, path, query or fragment).",
                        nameof(options));
                snapshot[i] = origin;
            }

            return snapshot;
        }

        /// <summary>
        /// Records the origin of the first request seen for <paramref name="context"/> and reports
        /// whether <paramref name="request"/> targets that origin (scheme, host, port). Hops of one
        /// request run sequentially, so the context state is never raced for one key.
        /// </summary>
        private bool IsBoundOrigin(UHttpRequest request, RequestContext context)
        {
            var uri = request.Uri;
            if (context == null || uri == null || !uri.IsAbsoluteUri)
                return true;

            var bound = context.GetState<Uri>(_originStateKey);
            if (bound == null)
            {
                context.SetState(_originStateKey, uri);
                return true;
            }

            return HttpOrigin.IsSameOrigin(bound, uri);
        }

        private string GetAuthorizationValue(string token)
        {
            if (string.IsNullOrEmpty(_scheme))
                return token;

            var last = Volatile.Read(ref _lastAuthorization);
            if (last != null && string.Equals(last.Token, token, StringComparison.Ordinal))
                return last.Value;

            var value = _scheme + " " + token;
            Volatile.Write(ref _lastAuthorization, new AuthorizationValue(token, value));
            return value;
        }

        // The server rejected the token (401). A pair that another request stored for a newer token stays.
        private void DropAuthorizationValue(string rejectedToken)
        {
            var last = Volatile.Read(ref _lastAuthorization);
            if (last != null && string.Equals(last.Token, rejectedToken, StringComparison.Ordinal))
                Interlocked.CompareExchange(ref _lastAuthorization, null, last);
        }

        // Holds a credential: never log it.
        private sealed class AuthorizationValue
        {
            internal readonly string Token;
            internal readonly string Value;

            internal AuthorizationValue(string token, string value)
            {
                Token = token;
                Value = value;
            }
        }

        /// <summary>
        /// Handler for the <see cref="AuthInterceptorOptions.RetryOnUnauthorized"/> path. On the first
        /// attempt it swallows a 401 from the origin the token was attached for (discarding its body)
        /// and records it; the final attempt forwards everything. <c>OnRequestStart</c> reaches the
        /// caller's handler once. Used by one dispatch at a time, so it needs no synchronization.
        /// </summary>
        private sealed class UnauthorizedRetryHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly Uri _tokenOrigin;
            private readonly CancellationToken _dispatchCancellationToken;
            private bool _requestStartForwarded;
            private bool _finalAttempt;

            internal UnauthorizedRetryHandler(
                IHttpHandler inner,
                Uri tokenOrigin,
                CancellationToken dispatchCancellationToken)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _tokenOrigin = tokenOrigin;
                _dispatchCancellationToken = dispatchCancellationToken;
            }

            internal bool Rejected { get; private set; }

            internal void BeginFinalAttempt()
            {
                _finalAttempt = true;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                if (_requestStartForwarded)
                    return;

                _requestStartForwarded = true;
                _inner.OnRequestStart(request, context);
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                if (!_finalAttempt && statusCode == 401 && IsTokenOrigin(context))
                {
                    Rejected = true;
                    // RFC 9110 section 11.6.1: the challenge's content is not the caller's. Bounded
                    // in bytes as well as time (#1494).
                    await context
                        .DiscardResponseBodyAsync(body, RejectedResponseDiscardTimeout, _dispatchCancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                await _inner.OnResponseStartAsync(statusCode, headers, body, context).ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                _inner.OnResponseError(error, context);
            }

            // A 401 from a redirect hop to another origin is about that origin's credentials, which
            // this interceptor did not send (the hop carries no token from it): deliver it.
            private bool IsTokenOrigin(RequestContext context)
            {
                var responseUri = context?.Request?.Uri;
                if (responseUri == null || _tokenOrigin == null ||
                    !responseUri.IsAbsoluteUri || !_tokenOrigin.IsAbsoluteUri)
                    return true;

                return HttpOrigin.IsSameOrigin(_tokenOrigin, responseUri);
            }
        }
    }
}
