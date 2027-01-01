using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Threading;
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

        // IsCrossSiteRequest and CrossOriginStrippedHeaders, set by BuildRedirectRequest.
        private const int HopMetadataEntries = 2;

        private readonly bool _defaultFollowRedirects;
        private readonly int _defaultMaxRedirects;
        private readonly bool _defaultAllowHttpsToHttpDowngrade;
        private readonly bool _defaultEnforceRedirectTotalTimeout;
        private readonly ReadOnlyCollection<string> _crossOriginStrippedHeaders;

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

        /// <summary>Creates the interceptor with extra origin-bound headers. On a hop to another origin it removes <paramref name="crossOriginStrippedHeaders"/> as well as <c>Authorization</c>, <c>Proxy-Authorization</c> and <c>Cookie</c>, from the header fields and from the request trailers, and it lists them under <see cref="RequestMetadataKeys.CrossOriginStrippedHeaders"/> on every hop so a <see cref="DefaultHeadersInterceptor"/> inside this interceptor does not add them as defaults to such a hop. A request can name more through that metadata key. The other arguments are as in <see cref="RedirectInterceptor(bool, int, bool, bool)"/>.</summary>
        /// <param name="crossOriginStrippedHeaders">Names of headers that carry credentials (for example <c>X-Api-Key</c>); matched case-insensitively. The sequence is copied.</param>
        /// <param name="defaultFollowRedirects">Whether redirects are followed.</param>
        /// <param name="defaultMaxRedirects">Most hops followed before the request fails; 0 follows none.</param>
        /// <param name="defaultAllowHttpsToHttpDowngrade">Whether a redirect from <c>https://</c> to <c>http://</c> is followed; by default it is refused.</param>
        /// <param name="defaultEnforceRedirectTotalTimeout">Whether the request timeout covers the whole chain instead of restarting per hop.</param>
        /// <exception cref="ArgumentNullException"><paramref name="crossOriginStrippedHeaders"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="crossOriginStrippedHeaders"/> contains a null, empty or whitespace name.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="defaultMaxRedirects"/> is negative.</exception>
        public RedirectInterceptor(
            IEnumerable<string> crossOriginStrippedHeaders,
            bool defaultFollowRedirects = true,
            int defaultMaxRedirects = 10,
            bool defaultAllowHttpsToHttpDowngrade = false,
            bool defaultEnforceRedirectTotalTimeout = true)
            : this(defaultFollowRedirects, defaultMaxRedirects, defaultAllowHttpsToHttpDowngrade, defaultEnforceRedirectTotalTimeout)
        {
            if (crossOriginStrippedHeaders == null)
                throw new ArgumentNullException(nameof(crossOriginStrippedHeaders));

            var names = new List<string>();
            foreach (var name in crossOriginStrippedHeaders)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Header names must not be null, empty or whitespace.", nameof(crossOriginStrippedHeaders));

                AddDistinct(names, name.Trim());
            }

            if (names.Count > 0)
                _crossOriginStrippedHeaders = names.AsReadOnly();
        }

        /// <summary>Follows redirects for the wrapped pipeline. Thread-safe; each request keeps its own hop state.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="next"/> is null.</exception>
        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return async (request, handler, context, cancellationToken) =>
            {
                if (!ResolveFollowRedirects(request.MetadataView, _defaultFollowRedirects))
                {
                    await next(request, handler, context, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var redirectHandler = new RedirectHandler(
                    handler,
                    next,
                    request,
                    ResolveOptions(request.MetadataView),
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
                    if (!redirectHandler.IsCompleted)
                        await redirectHandler.RunPendingHopsAsync().ConfigureAwait(false);
                    redirectHandler.ThrowIfFailed();
                }
                finally
                {
                    RedirectHandler.ExitRedirectScope(context);

                    // Each hop is on the context while it is dispatched (inner interceptors and
                    // handlers see the hop); once the chain ends, on every path, the context holds
                    // the request this interceptor received again (#758). The hop URIs stay in the
                    // "Redirect" timeline events.
                    context.UpdateRequest(request);
                    redirectHandler.DisposeUndispatchedHop();
                }
            };
        }

        internal RedirectOptions ResolveOptions(IReadOnlyDictionary<string, object> metadata)
        {
            return new RedirectOptions(
                ResolveMaxRedirects(metadata, _defaultMaxRedirects),
                ResolveAllowHttpsToHttpDowngrade(metadata, _defaultAllowHttpsToHttpDowngrade),
                ResolveEnforceRedirectTotalTimeout(metadata, _defaultEnforceRedirectTotalTimeout),
                ResolveCrossOriginStrippedHeaders(metadata, _crossOriginStrippedHeaders));
        }

        /// <summary>
        /// The constructor's extra origin-bound header names plus the ones the request lists under
        /// <see cref="RequestMetadataKeys.CrossOriginStrippedHeaders"/>; null when there are none.
        /// </summary>
        internal static ReadOnlyCollection<string> ResolveCrossOriginStrippedHeaders(
            IReadOnlyDictionary<string, object> metadata,
            ReadOnlyCollection<string> configured)
        {
            if (metadata == null ||
                !metadata.TryGetValue(RequestMetadataKeys.CrossOriginStrippedHeaders, out var raw))
            {
                return configured;
            }

            List<string> names;
            if (raw is string single)
            {
                // A single name. Checked before IEnumerable<string>: string is IEnumerable<char>, and
                // ignoring it would silently send the credential header to the other origin.
                if (string.IsNullOrWhiteSpace(single))
                    return configured;

                names = configured != null ? new List<string>(configured) : new List<string>();
                AddDistinct(names, single.Trim());
                return names.AsReadOnly();
            }

            if (!(raw is IEnumerable<string> requested))
                return configured;

            names = configured != null ? new List<string>(configured) : new List<string>();
            foreach (var name in requested)
            {
                if (!string.IsNullOrWhiteSpace(name))
                    AddDistinct(names, name.Trim());
            }

            return names.Count > 0 ? names.AsReadOnly() : null;
        }

        /// <summary>
        /// Whether <paramref name="name"/> is listed (case-insensitively) under
        /// <see cref="RequestMetadataKeys.CrossOriginStrippedHeaders"/> in <paramref name="metadata"/>.
        /// </summary>
        internal static bool IsListedCrossOriginStrippedHeader(IReadOnlyDictionary<string, object> metadata, string name)
        {
            if (metadata == null ||
                !metadata.TryGetValue(RequestMetadataKeys.CrossOriginStrippedHeaders, out var raw))
            {
                return false;
            }

            if (raw is string single)
                return !string.IsNullOrWhiteSpace(single) &&
                    string.Equals(single.Trim(), name, StringComparison.OrdinalIgnoreCase);

            if (!(raw is IEnumerable<string> listed))
                return false;

            foreach (var candidate in listed)
            {
                if (candidate != null && string.Equals(candidate.Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static void AddDistinct(List<string> names, string name)
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            names.Add(name);
        }

        internal static UHttpException CreateRedirectRefusal(
            RedirectRefusalReason reason,
            string message,
            Exception inner = null)
        {
            return new UHttpException(new UHttpError(reason, message, inner));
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
                throw CreateRedirectRefusal(
                    RedirectRefusalReason.InvalidLocation,
                    // The Location value is peer-controlled and may carry credentials or tokens (#795).
                    $"Invalid redirect Location header in a {statusCode} response from '{UrlRedaction.Origin(currentUri)}'.",
                    ex);
            }
        }

        internal static UHttpRequest BuildRedirectRequest(
            UHttpRequest source,
            Uri targetUri,
            HttpStatusCode statusCode,
            bool crossOrigin,
            IReadOnlyList<string> crossOriginStrippedHeaders = null,
            Uri siteForCookies = null)
        {
            var followUp = ResolveFollowUpBehavior(source.Method, statusCode);
            var sharesBody = SharesBody(source, statusCode, followUp.DropsBody);
            var hasTrailers = source.Content?.TrailerProvider != null;

            // The only copy of the fields and of the metadata: the hop takes both (#805).
            var headers = HttpHeaders.CreateRequestFields(source.Headers);

            headers.Remove("Host");

            if (followUp.DropsBody)
            {
                RemoveBodyHeaders(headers);

                // The trailers go with the body, and so does the Trailer field written for them (RFC 9110
                // sections 6.6.2 and 15.4 step 2). Without trailers the field is the caller's own and stays.
                if (hasTrailers)
                    headers.Remove("Trailer");
            }

            if (crossOrigin)
            {
                var originBound = SensitiveHeaders.OriginBoundNames;
                for (int i = 0; i < originBound.Length; i++)
                    headers.Remove(originBound[i]);

                if (crossOriginStrippedHeaders != null)
                {
                    for (int i = 0; i < crossOriginStrippedHeaders.Count; i++)
                        headers.Remove(crossOriginStrippedHeaders[i]);
                }

                // With trailers the hop writes the field itself, from the names it still sends.
                if (!hasTrailers)
                    RemoveOriginBoundTrailerMembers(headers, crossOriginStrippedHeaders);
            }

            // The trailers stay on the shared body, so the hop holds the names it leaves out (#1863).
            var withheldTrailers = sharesBody && hasTrailers
                ? ResolveWithheldTrailerNames(source.WithheldTrailerNames, crossOrigin, crossOriginStrippedHeaders)
                : null;

            var metadata = CopyMetadata(source.MetadataView);

            // RFC 6265bis section 5.2: a hop is cross-site when its target is not same-site (scheme
            // and registrable domain) with the chain's site for cookies, the first request of the
            // chain (#801). Without one, the origin comparison is the stricter stand-in. Sticky: once
            // a hop of the chain (or the caller) made the request cross-site, every later hop stays
            // cross-site, same-site hops included (#802).
            var crossSite = siteForCookies != null
                ? !CookieJar.IsSameSite(siteForCookies, targetUri)
                : crossOrigin;
            metadata[RequestMetadataKeys.IsCrossSiteRequest] = crossSite || IsCrossSite(source.MetadataView);

            // Inner interceptors (DefaultHeadersInterceptor) see every name this chain treats as
            // origin-bound, including the ones configured on this interceptor (#1166).
            if (crossOriginStrippedHeaders != null && crossOriginStrippedHeaders.Count > 0)
                metadata[RequestMetadataKeys.CrossOriginStrippedHeaders] = crossOriginStrippedHeaders;

            return source.CreateFollowUp(followUp.Method, targetUri, headers, metadata, sharesBody, withheldTrailers);
        }

        /// <summary>
        /// The trailer names a hop leaves out: on a hop to another origin the names it also removes from the header
        /// fields. Sticky, like that removal: every later hop leaves them out too, one back to the first origin
        /// included. Null when there are none.
        /// </summary>
        private static IReadOnlyList<string> ResolveWithheldTrailerNames(
            IReadOnlyList<string> withheldBySource,
            bool crossOrigin,
            IReadOnlyList<string> crossOriginStrippedHeaders)
        {
            if (!crossOrigin)
                return withheldBySource;

            var withheld = withheldBySource ?? SensitiveHeaders.OriginBoundNames;
            if (crossOriginStrippedHeaders == null || crossOriginStrippedHeaders.Count == 0)
                return withheld;

            var names = new List<string>(withheld);
            for (int i = 0; i < crossOriginStrippedHeaders.Count; i++)
                AddDistinct(names, crossOriginStrippedHeaders[i]);
            return names;
        }

        /// <summary>
        /// Removes the names a hop to another origin does not send from a <c>Trailer</c> field the caller set. A
        /// field that lists none of them stays as it is.
        /// </summary>
        private static void RemoveOriginBoundTrailerMembers(
            HttpHeaders headers,
            IReadOnlyList<string> crossOriginStrippedHeaders)
        {
            if (!headers.Contains("Trailer"))
                return;

            var kept = new List<string>();
            var removed = false;
            var members = new HttpFieldListTokenizer(headers.GetFieldValues("Trailer"));
            while (members.MoveNext())
            {
                var name = members.Current.ToString();
                if (SensitiveHeaders.IsOriginBound(name) || SensitiveHeaders.IsListed(crossOriginStrippedHeaders, name))
                    removed = true;
                else
                    kept.Add(name);
            }

            if (!removed)
                return;

            if (kept.Count == 0)
                headers.Remove("Trailer");
            else
                headers.Set("Trailer", string.Join(", ", kept));
        }

        internal static UHttpRequest ApplyTotalRedirectTimeoutBudget(
            UHttpRequest request,
            RequestContext context,
            TimeSpan totalTimeoutBudget)
        {
            // An infinite request timeout has no total budget (#1420): the hop keeps its own
            // (infinite) timeout instead of failing on a negative "remaining" budget.
            if (totalTimeoutBudget == Timeout.InfiniteTimeSpan)
                return request;

            var elapsed = context.Elapsed;
            var remaining = totalTimeoutBudget - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.Timeout,
                    $"Redirect chain exceeded total timeout budget ({totalTimeoutBudget.TotalSeconds:F0}s)."));
            }

            var timeout = context.GetEffectiveTimeout(request);
            if (timeout != Timeout.InfiniteTimeSpan && remaining >= timeout)
                return request;

            request.SetTimeoutInternal(remaining);
            return request;
        }

        private static bool IsCrossSite(IReadOnlyDictionary<string, object> metadata)
        {
            return metadata != null &&
                   metadata.TryGetValue(RequestMetadataKeys.IsCrossSiteRequest, out var raw) &&
                   raw is bool crossSite &&
                   crossSite;
        }

        // The shared Core comparison (#800). A null or relative URI has no origin, so it counts as
        // cross-origin and the hop drops the origin-bound headers.
        internal static bool IsCrossOrigin(Uri from, Uri to)
        {
            return !HttpOrigin.IsSameOrigin(from, to);
        }

        internal static bool IsHttpsToHttpDowngrade(Uri from, Uri to)
        {
            return string.Equals(from.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                   && string.Equals(to.Scheme, "http", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Key of one followed hop for loop detection: the follow-up method plus the target URI
        /// (scheme, host, non-default port, path and query). A target revisited with another method
        /// (e.g. POST 307 then 303 to GET on the same URI) is a new request, not a loop (#803).
        /// </summary>
        internal static string BuildLoopKey(HttpMethod followUpMethod, Uri targetUri)
        {
            var scheme = targetUri.Scheme.ToLowerInvariant();
            var host = targetUri.Host.ToLowerInvariant();
            var port = targetUri.IsDefaultPort
                ? string.Empty
                : ":" + targetUri.Port.ToString(CultureInfo.InvariantCulture);
            var pathAndQuery = targetUri.PathAndQuery;
            if (string.IsNullOrEmpty(pathAndQuery))
                pathAndQuery = "/";

            return followUpMethod.ToUpperString() + " " + scheme + "://" + host + port + pathAndQuery;
        }

        /// <summary>The method the hop after a <paramref name="statusCode"/> redirect uses.</summary>
        internal static HttpMethod ResolveFollowUpMethod(HttpMethod sourceMethod, HttpStatusCode statusCode)
        {
            return ResolveFollowUpBehavior(sourceMethod, statusCode).Method;
        }

        // Fields that describe the dropped content (RFC 9110 15.4 step 5, "including but not
        // limited to"; Content-Digest/Repr-Digest are RFC 9530's successors of Digest), plus
        // Expect: a client must not send 100-continue without content (RFC 9110 10.1.1) (#804).
        private static readonly string[] BodyHeaderNames =
        {
            "Content-Length",
            "Content-Type",
            "Transfer-Encoding",
            "Content-Encoding",
            "Content-Language",
            "Content-Location",
            "Content-Range",
            "Content-MD5",
            "Content-Digest",
            "Repr-Digest",
            "Digest",
            "Last-Modified",
            "Expect",
        };

        private static void RemoveBodyHeaders(HttpHeaders headers)
        {
            for (int i = 0; i < BodyHeaderNames.Length; i++)
                headers.Remove(BodyHeaderNames[i]);
        }

        private static Dictionary<string, object> CopyMetadata(IReadOnlyDictionary<string, object> metadata)
        {
            // Room for the entries BuildRedirectRequest adds, so that they do not make the copy grow.
            var copy = new Dictionary<string, object>(metadata.Count + HopMetadataEntries);
            foreach (var pair in metadata)
                copy[pair.Key] = pair.Value;

            return copy;
        }

        /// <summary>
        /// Whether the hop sends the body of <paramref name="source"/>. It then sends the same body object, not a
        /// copy: the hops of a chain are dispatched one after another, and each reads the body from its start.
        /// </summary>
        private static bool SharesBody(UHttpRequest source, HttpStatusCode statusCode, bool dropsBody)
        {
            var content = source.Content;
            if (content == null || dropsBody)
                return false;

            // An empty body is shared only for what its own object holds: the check of an empty file, which may
            // have grown since the last hop (#1781), and the trailers (#1819).
            if (content.IsEmpty && !content.ChecksSourceWhenEmpty && content.TrailerProvider == null)
                return false;

            if (content.Replayability == RequestBodyReplayability.NonReplayable)
            {
                throw CreateRedirectRefusal(
                    RedirectRefusalReason.NonReplayableBody,
                    $"Cannot follow {(int)statusCode} redirect for non-replayable {source.Method.ToUpperString()} request bodies because the redirect requires preserving the request body. Use a replayable body or disable automatic redirect following.");
            }

            return true;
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
                bool enforceRedirectTotalTimeout,
                ReadOnlyCollection<string> crossOriginStrippedHeaders = null)
            {
                MaxRedirects = maxRedirects;
                AllowHttpsToHttpDowngrade = allowHttpsToHttpDowngrade;
                EnforceRedirectTotalTimeout = enforceRedirectTotalTimeout;
                CrossOriginStrippedHeaders = crossOriginStrippedHeaders;
            }

            internal int MaxRedirects { get; }
            internal bool AllowHttpsToHttpDowngrade { get; }
            internal bool EnforceRedirectTotalTimeout { get; }

            /// <summary>Extra origin-bound header names for this chain; null when there are none.</summary>
            internal ReadOnlyCollection<string> CrossOriginStrippedHeaders { get; }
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
    }
}
