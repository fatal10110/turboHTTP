#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Middleware
{
    /// <summary>
    /// Interceptor that adds default headers to all requests.
    /// Headers are only added if they don't already exist on the request
    /// (unless overrideExisting is true).
    /// </summary>
    /// <remarks>
    /// Credential defaults (<c>Authorization</c>, <c>Proxy-Authorization</c>, <c>Cookie</c>) are
    /// bound to the origin (scheme, host, port) of the first request this interceptor sees for a
    /// given <see cref="RequestContext"/>. When the interceptor runs inside a
    /// <see cref="RedirectInterceptor"/> and a redirect hop targets a different origin, those
    /// defaults are not applied to the hop (RFC 9110 section 15.4), so the interceptor order does
    /// not decide whether a credential leaks. Redirects back to the original origin carry them
    /// again. Other default headers are applied to every hop, except the extra origin-bound names the
    /// request lists under <see cref="RequestMetadataKeys.CrossOriginStrippedHeaders"/>, which are
    /// treated like the built-in three. A <see cref="RedirectInterceptor"/> created with extra
    /// origin-bound headers lists them on every hop it builds, so naming them there is enough in
    /// either interceptor order.
    /// The default headers are copied when the interceptor is created, so the interceptor is
    /// immutable and safe to share between concurrent requests.
    /// </remarks>
    public sealed class DefaultHeadersInterceptor : IHttpInterceptor
    {
        private static int s_nextInstanceId;

        private readonly HttpHeaders _defaultHeaders;
        private readonly bool _overrideExisting;
        private readonly string _originStateKey;

        /// <summary>Creates the interceptor.</summary>
        /// <param name="defaultHeaders">Headers to add to every request; <c>null</c> adds none. The headers are copied here: changing <paramref name="defaultHeaders"/> afterwards (from any thread) does not affect this interceptor or a request in flight. Create a new interceptor to change the defaults.</param>
        /// <param name="overrideExisting">Whether a default replaces a header the request already has; by default the request's own value wins.</param>
        public DefaultHeadersInterceptor(HttpHeaders defaultHeaders, bool overrideExisting = false)
        {
            // Snapshot (#786): HttpHeaders is not thread-safe, and every dispatch enumerates these
            // headers, so a caller changing its instance later must not race those reads. The copy is
            // never written after this line; concurrent reads of it are safe.
            _defaultHeaders = defaultHeaders?.Clone() ?? new HttpHeaders();
            _overrideExisting = overrideExisting;
            _originStateKey = "TurboHTTP.Middleware.DefaultHeadersInterceptor.Origin." +
                              Interlocked.Increment(ref s_nextInstanceId).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Adds the default headers to each request (on a copy; the caller's request is not changed). Credential headers (the built-in three and the names listed under <see cref="RequestMetadataKeys.CrossOriginStrippedHeaders"/>) apply only to the origin of the first request seen for the context. Thread-safe.</summary>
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
                var requestForNext = request;
                try
                {
                    if (_defaultHeaders.Count > 0)
                    {
                        var boundOrigin = IsBoundOrigin(request, context);
                        foreach (var field in _defaultHeaders.Fields)
                        {
                            var name = field.Name;
                            if (!boundOrigin &&
                                (IsCredentialHeader(name) ||
                                 RedirectInterceptor.IsListedCrossOriginStrippedHeader(request.Metadata, name)))
                                continue;

                            if (!_overrideExisting && request.Headers.Contains(name))
                                continue;

                            if (!ownsRequest && ReferenceEquals(requestForNext, request))
                                requestForNext = request.CreateDerived();

                            var values = field.Values;
                            requestForNext.Headers.Set(name, values[0]);
                            for (int i = 1; i < values.Count; i++)
                                requestForNext.Headers.Add(name, values[i]);
                        }
                    }
                }
                catch
                {
                    // The copy never reached next(): it is still ours.
                    if (!ReferenceEquals(requestForNext, request))
                        requestForNext.Dispose();

                    throw;
                }

                if (ownsRequest || !ReferenceEquals(requestForNext, request))
                    requestForNext.HandOffTo(next);

                // Copy on the context while it is dispatched, caller's request restored after, copy
                // disposed when next() fails (#758).
                await context.DispatchDerivedAsync(next, request, requestForNext, handler, cancellationToken)
                    .ConfigureAwait(false);
            };
            return self;
        }

        /// <summary>
        /// Headers that carry credentials and must stay with the origin they were configured for
        /// (the same set <see cref="RedirectInterceptor"/> strips on a cross-origin hop).
        /// </summary>
        private static bool IsCredentialHeader(string name)
        {
            return string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase);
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
    }
}
