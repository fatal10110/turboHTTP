using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    /// <summary>
    /// Handles RFC-compliant redirect following for 301/302/303/307/308 responses.
    /// </summary>
    public sealed class RedirectInterceptor : IHttpInterceptor, IInterceptorRole
    {
        // Pipeline ordering role, checked by UHttpClient (#55).
        InterceptorRole IInterceptorRole.Role => InterceptorRole.Redirect;

        private static readonly TimeSpan ResponseDiscardTimeout = TimeSpan.FromSeconds(2);
        private readonly bool _defaultFollowRedirects;
        private readonly int _defaultMaxRedirects;
        private readonly bool _defaultAllowHttpsToHttpDowngrade;
        private readonly bool _defaultEnforceRedirectTotalTimeout;

        /// <summary>Creates the interceptor. The four arguments are defaults; a request overrides each through <see cref="RequestMetadataKeys"/> (<c>FollowRedirects</c>, <c>MaxRedirects</c>, <c>AllowHttpsToHttpDowngrade</c>, <c>EnforceRedirectTotalTimeout</c>), which <see cref="UHttpClient"/> fills only from the <see cref="UHttpClientOptions"/> values that were assigned explicitly (<see cref="UHttpClientOptions.FollowRedirects"/>, <see cref="UHttpClientOptions.MaxRedirects"/>), so for an option left unset these arguments apply.</summary>
        /// <param name="defaultFollowRedirects">Whether redirects are followed.</param>
        /// <param name="defaultMaxRedirects">Most hops followed before the request fails; 0 follows none.</param>
        /// <param name="defaultAllowHttpsToHttpDowngrade">Whether a redirect from <c>https://</c> to <c>http://</c> is followed; by default it is refused.</param>
        /// <param name="defaultEnforceRedirectTotalTimeout">Whether the request timeout covers the whole chain instead of restarting per hop.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="defaultMaxRedirects"/> is negative.</exception>
        public RedirectInterceptor(
            bool defaultFollowRedirects = true,
            int defaultMaxRedirects = 10,
            bool defaultAllowHttpsToHttpDowngrade = false,
            bool defaultEnforceRedirectTotalTimeout = true)
        {
            if (defaultMaxRedirects < 0)
                throw new ArgumentOutOfRangeException(nameof(defaultMaxRedirects), defaultMaxRedirects, "Must be >= 0.");

            _defaultFollowRedirects = defaultFollowRedirects;
            _defaultMaxRedirects = defaultMaxRedirects;
            _defaultAllowHttpsToHttpDowngrade = defaultAllowHttpsToHttpDowngrade;
            _defaultEnforceRedirectTotalTimeout = defaultEnforceRedirectTotalTimeout;
        }

        /// <summary>Follows redirects for the wrapped pipeline. Thread-safe; each request keeps its own hop state.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return async (request, handler, context, cancellationToken) =>
            {
                if (!ResolveFollowRedirects(request.Metadata, _defaultFollowRedirects))
                {
                    await next(request, handler, context, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var redirectHandler = new RedirectHandler(
                    handler,
                    next,
                    request,
                    ResolveOptions(request.Metadata),
                    context,
                    cancellationToken,
                    ResponseDiscardTimeout);

                // While this redirect interceptor runs, interceptors inside it see every hop
                // themselves and must not register as redirect-response observers (a later dispatch
                // on the same context, e.g. a retry, would otherwise snapshot them as outer ones).
                RedirectHandler.EnterRedirectScope(context);
                try
                {
                    await next(request, redirectHandler, context, cancellationToken).ConfigureAwait(false);

                    // Each hop is dispatched only after the previous hop's dispatch returned, so the
                    // interceptors inside this one release per-hop resources (e.g. concurrency
                    // permits) before the next hop acquires them (#797).
                    await redirectHandler.RunPendingHopsAsync().ConfigureAwait(false);
                    await redirectHandler.Completion.ConfigureAwait(false);
                }
                finally
                {
                    RedirectHandler.ExitRedirectScope(context);
                }
            };
        }

        internal RedirectOptions ResolveOptions(IReadOnlyDictionary<string, object> metadata)
        {
            return new RedirectOptions(
                ResolveMaxRedirects(metadata, _defaultMaxRedirects),
                ResolveAllowHttpsToHttpDowngrade(metadata, _defaultAllowHttpsToHttpDowngrade),
                ResolveEnforceRedirectTotalTimeout(metadata, _defaultEnforceRedirectTotalTimeout));
        }

        internal static UHttpException CreateRedirectError(UHttpErrorType type, string message, Exception inner = null)
        {
            return new UHttpException(new UHttpError(type, message, inner));
        }

        internal static bool TryResolveRedirectTarget(
            Uri currentUri,
            int statusCode,
            HttpHeaders headers,
            out Uri targetUri)
        {
            targetUri = null;
            if (!IsRedirectStatus((HttpStatusCode)statusCode))
                return false;

            var location = headers.Get("Location");
            if (string.IsNullOrWhiteSpace(location))
                return false;

            try
            {
                var trimmedLocation = location.Trim();
                targetUri = new Uri(currentUri, trimmedLocation);
                targetUri = ApplyFragmentInheritance(currentUri, targetUri, trimmedLocation);
                return true;
            }
            catch (UriFormatException ex)
            {
                throw CreateRedirectError(
                    UHttpErrorType.InvalidRequest,
                    // The Location value is peer-controlled and may carry credentials or tokens (#795).
                    $"Invalid redirect Location header in a {statusCode} response from '{UrlRedaction.Origin(currentUri)}'.",
                    ex);
            }
        }

        internal static UHttpRequest BuildRedirectRequest(
            UHttpRequest source,
            Uri targetUri,
            HttpStatusCode statusCode,
            bool crossOrigin)
        {
            var followUp = ResolveFollowUpBehavior(source.Method, statusCode);
            var headers = source.Headers.Clone();

            headers.Remove("Host");

            if (followUp.DropsBody)
                RemoveBodyHeaders(headers);

            if (crossOrigin)
            {
                headers.Remove("Authorization");
                headers.Remove("Proxy-Authorization");
                headers.Remove("Cookie");
            }

            var metadata = CloneMetadata(source.Metadata);
            metadata[RequestMetadataKeys.IsCrossSiteRequest] = crossOrigin;

            var content = CreateRedirectContent(source.Content, source.Method, statusCode, followUp.DropsBody);

            return UHttpRequest.CreateDerived(
                followUp.Method,
                targetUri,
                headers,
                content.Body,
                content.OwnsContent,
                source.Timeout,
                metadata);
        }

        internal static UHttpRequest ApplyTotalRedirectTimeoutBudget(
            UHttpRequest request,
            RequestContext context,
            TimeSpan totalTimeoutBudget)
        {
            var elapsed = context.Elapsed;
            var remaining = totalTimeoutBudget - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw CreateRedirectError(
                    UHttpErrorType.Timeout,
                    $"Redirect chain exceeded total timeout budget ({totalTimeoutBudget.TotalSeconds:F0}s).");
            }

            if (remaining >= request.Timeout)
                return request;

            request.SetTimeoutInternal(remaining);
            return request;
        }

        internal static bool IsCrossOrigin(Uri from, Uri to)
        {
            return !string.Equals(from.Scheme, to.Scheme, StringComparison.OrdinalIgnoreCase)
                   || !string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase)
                   || from.Port != to.Port;
        }

        internal static bool IsHttpsToHttpDowngrade(Uri from, Uri to)
        {
            return string.Equals(from.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                   && string.Equals(to.Scheme, "http", StringComparison.OrdinalIgnoreCase);
        }

        internal static string BuildLoopKey(Uri targetUri)
        {
            var scheme = targetUri.Scheme.ToLowerInvariant();
            var host = targetUri.Host.ToLowerInvariant();
            var port = targetUri.IsDefaultPort
                ? string.Empty
                : ":" + targetUri.Port.ToString(CultureInfo.InvariantCulture);
            var pathAndQuery = targetUri.PathAndQuery;
            if (string.IsNullOrEmpty(pathAndQuery))
                pathAndQuery = "/";

            return scheme + "://" + host + port + pathAndQuery;
        }

        private static void RemoveBodyHeaders(HttpHeaders headers)
        {
            headers.Remove("Content-Length");
            headers.Remove("Content-Type");
            headers.Remove("Transfer-Encoding");
        }

        private static Dictionary<string, object> CloneMetadata(IReadOnlyDictionary<string, object> metadata)
        {
            if (metadata == null || metadata.Count == 0)
                return new Dictionary<string, object>();

            return new Dictionary<string, object>(metadata);
        }

        private static RedirectContent CreateRedirectContent(
            UHttpRequestBody content,
            HttpMethod method,
            HttpStatusCode statusCode,
            bool dropsBody)
        {
            if (content == null || content.IsEmpty || dropsBody)
                return RedirectContent.Owned(new EmptyRequestBody());

            if (content.Replayability == RequestBodyReplayability.NonReplayable)
            {
                throw CreateRedirectError(
                    UHttpErrorType.InvalidRequest,
                    $"Cannot follow {(int)statusCode} redirect for non-replayable {method.ToUpperString()} request bodies because the redirect requires preserving the request body. Use a replayable body or disable automatic redirect following.");
            }

            if (content is StreamRequestBody)
                // Redirect follow-ups reuse the original seekable stream instance; the source request
                // keeps ownership and replay resets the stream position before redispatch.
                return RedirectContent.Shared(content);

            return RedirectContent.Owned(content.CloneDetached());
        }

        private static RedirectFollowUp ResolveFollowUpBehavior(HttpMethod sourceMethod, HttpStatusCode statusCode)
        {
            if ((statusCode == HttpStatusCode.MovedPermanently || statusCode == HttpStatusCode.Found) &&
                sourceMethod == HttpMethod.POST)
            {
                return new RedirectFollowUp(HttpMethod.GET, dropsBody: true);
            }

            if (statusCode == HttpStatusCode.SeeOther && sourceMethod != HttpMethod.HEAD)
                return new RedirectFollowUp(HttpMethod.GET, dropsBody: true);

            return new RedirectFollowUp(sourceMethod, dropsBody: false);
        }

        private static bool IsRedirectStatus(HttpStatusCode statusCode)
        {
            return statusCode == HttpStatusCode.MovedPermanently
                   || statusCode == HttpStatusCode.Found
                   || statusCode == HttpStatusCode.SeeOther
                   || statusCode == HttpStatusCode.TemporaryRedirect
                   || (int)statusCode == 308;
        }

        private static bool ResolveFollowRedirects(IReadOnlyDictionary<string, object> metadata, bool fallback)
        {
            if (metadata == null)
                return fallback;

            return metadata.TryGetValue(RequestMetadataKeys.FollowRedirects, out var raw) && raw is bool boolValue
                ? boolValue
                : fallback;
        }

        private static int ResolveMaxRedirects(IReadOnlyDictionary<string, object> metadata, int fallback)
        {
            if (metadata == null)
                return fallback;

            if (!metadata.TryGetValue(RequestMetadataKeys.MaxRedirects, out var raw))
                return fallback;

            if (raw is int intValue && intValue >= 0)
                return intValue;

            if (raw is long longValue && longValue >= 0 && longValue <= int.MaxValue)
                return (int)longValue;

            return fallback;
        }

        private static bool ResolveAllowHttpsToHttpDowngrade(IReadOnlyDictionary<string, object> metadata, bool fallback)
        {
            if (metadata == null)
                return fallback;

            return metadata.TryGetValue(RequestMetadataKeys.AllowHttpsToHttpDowngrade, out var raw) && raw is bool boolValue
                ? boolValue
                : fallback;
        }

        private static bool ResolveEnforceRedirectTotalTimeout(IReadOnlyDictionary<string, object> metadata, bool fallback)
        {
            if (metadata == null)
                return fallback;

            return metadata.TryGetValue(RequestMetadataKeys.EnforceRedirectTotalTimeout, out var raw) && raw is bool boolValue
                ? boolValue
                : fallback;
        }

        private static Uri ApplyFragmentInheritance(Uri currentUri, Uri targetUri, string rawLocation)
        {
            if (currentUri == null || targetUri == null || string.IsNullOrEmpty(rawLocation))
                return targetUri;

            if (rawLocation.IndexOf('#') >= 0)
                return targetUri;

            if (string.IsNullOrEmpty(currentUri.Fragment) || !string.IsNullOrEmpty(targetUri.Fragment))
                return targetUri;

            var builder = new UriBuilder(targetUri)
            {
                Fragment = currentUri.Fragment.Substring(1)
            };

            return builder.Uri;
        }

        internal readonly struct RedirectOptions
        {
            internal RedirectOptions(
                int maxRedirects,
                bool allowHttpsToHttpDowngrade,
                bool enforceRedirectTotalTimeout)
            {
                MaxRedirects = maxRedirects;
                AllowHttpsToHttpDowngrade = allowHttpsToHttpDowngrade;
                EnforceRedirectTotalTimeout = enforceRedirectTotalTimeout;
            }

            internal int MaxRedirects { get; }
            internal bool AllowHttpsToHttpDowngrade { get; }
            internal bool EnforceRedirectTotalTimeout { get; }
        }

        private readonly struct RedirectFollowUp
        {
            internal RedirectFollowUp(HttpMethod method, bool dropsBody)
            {
                Method = method;
                DropsBody = dropsBody;
            }

            internal HttpMethod Method { get; }
            internal bool DropsBody { get; }
        }

        private readonly struct RedirectContent
        {
            private RedirectContent(UHttpRequestBody body, bool ownsContent)
            {
                Body = body;
                OwnsContent = ownsContent;
            }

            internal UHttpRequestBody Body { get; }
            internal bool OwnsContent { get; }

            internal static RedirectContent Owned(UHttpRequestBody body)
            {
                return new RedirectContent(body, ownsContent: true);
            }

            internal static RedirectContent Shared(UHttpRequestBody body)
            {
                return new RedirectContent(body, ownsContent: false);
            }
        }
    }
}
