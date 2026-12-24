using System;
using System.Globalization;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Cache
{
    public sealed partial class CacheInterceptor
    {
        private const string CacheStatusFieldName = "Cache-Status";

        // The cache identifier of this cache's member, a structured-field Token (RFC 9211 section 2).
        private const string CacheStatusIdentifier = "TurboHTTP";

        // RFC 9211 section 2.2: why the request went forward. The lookup does not tell uri-miss from vary-miss, so a
        // request without a stored response reports the general miss.
        private const string ForwardedBypass = "bypass";
        private const string ForwardedMethod = "method";
        private const string ForwardedMiss = "miss";
        private const string ForwardedRequest = "request";
        private const string ForwardedStale = "stale";

        // The member of a response served without forwarding the request, or null when the policy does not ask for it.
        // RFC 9211 section 2.1: a stale response served that way is a hit too, and its negative ttl (section 2.4) says
        // that it is stale.
        private string FormatHitMember(CacheEntry entry, DateTime nowUtc)
        {
            if (!_policy.AddCacheStatusHeader)
                return null;

            var member = CacheStatusIdentifier + "; hit";
            if (entry.ExpiresAtUtc.HasValue)
            {
                // Rounded down: 0 or more while the entry is unexpired, negative from the first moment after.
                var ttlSeconds = (long)Math.Floor((entry.ExpiresAtUtc.Value - nowUtc).TotalSeconds);
                member += "; ttl=" + ttlSeconds.ToString(CultureInfo.InvariantCulture);
            }

            return member;
        }

        // The handler of a request that goes forward, for one of the reasons above.
        private IHttpHandler ReportForwarded(IHttpHandler handler, string reason)
        {
            return _policy.AddCacheStatusHeader
                ? new CacheStatusHandler(handler, CacheStatusIdentifier + "; fwd=" + reason)
                : handler;
        }

        // The reason for a request the cache does not look up. Bypass is the more specific one (RFC 9211 section 2.2), so
        // it also covers every method while the cache is off.
        private string GetUncachedForwardReason(HttpMethod method)
        {
            return _policy.EnableCache && method != HttpMethod.GET && method != HttpMethod.HEAD
                ? ForwardedMethod
                : ForwardedBypass;
        }

        /// <summary>
        /// Appends this cache's <c>Cache-Status</c> member (RFC 9211) to the response of a forwarded request. It wraps the
        /// caller's own handler, outside <see cref="CacheStoringHandler"/>, which copies the headers to store before it
        /// passes them on: the member is never stored, so a later hit does not repeat it. Immutable.
        /// </summary>
        private sealed class CacheStatusHandler : IHttpHandler
        {
            private readonly IHttpHandler _inner;
            private readonly string _member;

            internal CacheStatusHandler(IHttpHandler inner, string member)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _member = member;
            }

            /// <summary>
            /// The handler for a stored response a 304 validated. The caller does not see that status, so the member
            /// names it (RFC 9211 section 2.3). Any other handler (the member is off) is returned as it is.
            /// </summary>
            internal static IHttpHandler ForNotModified(IHttpHandler handler)
            {
                return handler is CacheStatusHandler status
                    ? new CacheStatusHandler(status._inner, status._member + "; fwd-status=304")
                    : handler;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                _inner.OnRequestStart(request, context);
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                // A copy: what produced the response may keep its headers (a transport that answers with one prepared
                // response each time, an observer inside the cache) or pass the read-only HttpHeaders.Empty.
                headers = headers?.Clone() ?? new HttpHeaders();

                // A field line of its own after the ones received: the members of the caches closer to the origin stay
                // as they are and come first (RFC 9211 section 2, RFC 9110 section 5.3).
                headers.Add(CacheStatusFieldName, _member);
                return _inner.OnResponseStartAsync(statusCode, headers, body, context);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                _inner.OnResponseError(error, context);
            }
        }
    }
}
