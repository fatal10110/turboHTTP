using System;
using System.Collections.Generic;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// What the transport checks and prepares once per request, before any connection is looked up or opened: the
    /// request as it is sent, its URI, timeout and fields, the proxy, and the cleartext policy. Stateless, no socket.
    /// </summary>
    internal static class RequestPreflight
    {
        internal static UHttpRequest PrepareEffectiveRequest(
            UHttpRequest request, RequestContext context, StreamingOptions streamingOptions)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (!ReferenceEquals(context?.Request, request))
                context?.UpdateRequest(request);

            // #667: the Expect-injected copy is dispatch input only (DispatchAsync sends it), never
            // published through the context, so handlers, observers and the caller see the request they
            // built, without a header the application never set. The copy owns no content.
            return ShouldAutoInjectExpectContinue(request, streamingOptions)
                ? request.CreateDerived().WithExpectContinue()
                : request;
        }

        private static bool ShouldAutoInjectExpectContinue(UHttpRequest request, StreamingOptions streamingOptions)
        {
            if (request == null || ExpectContinueHelper.HasExpectContinueHeader(request.Headers))
                return false;

            var threshold = streamingOptions.AutoExpectContinueThresholdBytes;
            if (!threshold.HasValue || threshold.Value < 0)
                return false;

            return ExpectContinueHelper.TryGetKnownRequestBodyLength(request.Content, out var length) &&
                   length > threshold.Value &&
                   length > 0;
        }

        /// <summary>
        /// Whether <paramref name="timeout"/> arms the request timer (#824). The public entry points
        /// accept only positive values up to <see cref="int.MaxValue"/> milliseconds or
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> (#570); a request that bypassed them
        /// (an interceptor or a caller setting it internally) is handled here: infinite and values above
        /// the timer range mean no timeout, a negative value fails as
        /// <see cref="UHttpErrorType.InvalidRequest"/> instead of an exception from CancelAfter.
        /// </summary>
        internal static bool IsTimerTimeout(TimeSpan timeout)
        {
            if (timeout == System.Threading.Timeout.InfiniteTimeSpan || timeout.TotalMilliseconds > int.MaxValue)
                return false;

            if (timeout < TimeSpan.Zero)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The request timeout must be positive or Timeout.InfiniteTimeSpan."));
            }

            return true;
        }

        /// <summary>
        /// Everything checked once before the first attempt, without a socket: the URI, the cleartext policy and the
        /// request's own fields. Returns the host a connection is keyed by and dials; <paramref name="proxy"/> is the
        /// proxy of this dispatch, or null.
        /// </summary>
        internal static string PrepareAttempts(
            UHttpRequest request, RequestContext context, out ProxySettings proxy)
        {
            if (!request.Uri.IsAbsoluteUri)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Request URI must be absolute (include scheme and host)."));
            }

            var scheme = request.Uri.Scheme;
            if (!string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    $"Unsupported URI scheme: {scheme}. Only http and https are supported."));
            }

            // #340: the wire host (Host, :authority, absolute-form, CONNECT) must be an RFC 3986
            // host; checked here so an empty or malformed one fails before any socket opens.
            string wireHost;
            try
            {
                wireHost = HttpAuthority.HostFromUri(request.Uri);
            }
            catch (HttpFieldValidationException invalidHost)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest, invalidHost.Message, invalidHost));
            }

            // #378: the cleartext policy, the connection pool / HTTP/2 keys, DNS and TLS use the lookup
            // host: the wire host (A-label for an IDN, RFC 5891 Section 5) with an IPv6 literal bare.
            // The TLS providers normalize it like Uri.Host before (TlsHostName.ToTargetHost), so the
            // server name and the certificate reference identity are unchanged. A direct connection
            // dials the connect host below instead (#825).
            var host = WireHost.LookupHost(request.Uri, wireHost);
            var secure = IsHttps(request);
            // #828/#832: decided per dispatch against the URI actually sent (a redirect hop re-resolves
            // the client policy; a request-level BypassList applies; a non-http:// proxy is rejected).
            proxy = RequestProxyResolver.ResolveForDispatch(request);

            // #85: raw sockets are not covered by iOS App Transport Security or the Android
            // cleartext policy, so the policy is applied here, before any socket. The leg to an
            // http:// proxy is cleartext even for an https:// target.
            var allowCleartext = ResolveAllowCleartext(request);
            // The messages never contain the host (#378, CLAUDE.md section 3).
            if (!secure && !CleartextTrafficPolicy.IsPermitted(host, allowCleartext))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Cleartext http:// request is not permitted. Use https://, or set " +
                    "UHttpClientOptions.AllowCleartext = true (the platform cleartext policy must also permit the host)."));
            }

            if (proxy?.Address != null && !CleartextTrafficPolicy.IsPermitted(WireHost.LookupHost(proxy.Address), allowCleartext))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "Cleartext connection to the http:// proxy is not permitted. Set " +
                    "UHttpClientOptions.AllowCleartext = true (the platform cleartext policy must also permit the host)."));
            }

            // #626: the request's own fields and body shape, checked before any connection is leased, so
            // an invalid request neither dials nor takes (and then destroys) a pooled connection. The
            // serializer and the HTTP/2 send path keep their checks as a backstop.
            ValidateRequestBeforeConnect(request, secure);

            // #825: a direct connection keeps the zone id of a scoped IPv6 literal (RFC 6874 Section 2)
            // in the pool / HTTP/2 keys and DNS, so fe80::1 on two interfaces is two peers and the
            // address resolves with its scope id (an interface name as its index); the pool hands TLS the
            // zone-free host. Through a proxy the proxy dials the target, so the zone (local to this host)
            // is dropped there.
            string zoneError = null;
            var dialHost = proxy == null ? WireHost.ConnectHost(request.Uri, host, out zoneError) : host;
            if (zoneError != null)
                throw new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, zoneError));

            context.RecordEvent("TransportStart");
            RecordOmittedRequestTrailers(request, context);
            return dialHost;
        }

        /// <summary>
        /// The request checks that need no connection (#626), run by PrepareAttempts before the dispatch
        /// loop leases one. Every caller field passes the validator the HTTP/2 pre-check and the HTTP/1.1
        /// serializer share (<see cref="HttpFieldValidator"/>, RFC 9110 Sections 5.1 and 5.5; RFC 9113
        /// Section 8.2.1), so both protocols reject the same fields. An http:// request always goes out
        /// as HTTP/1.1 (no h2c), which carries request trailers only in chunked framing (RFC 9112
        /// Section 7.1.2), so trailers on a body of known length fail here; over https:// the protocol is
        /// known only after ALPN (HTTP/2 sends trailers with any body, RFC 9113 Section 8.1), so the
        /// HTTP/1.1 serializer keeps that check. Failures are <see cref="UHttpErrorType.InvalidRequest"/>,
        /// with the same inner exceptions the serializer path reports.
        /// </summary>
        internal static void ValidateRequestBeforeConnect(UHttpRequest request, bool secure)
        {
            try
            {
                HttpFieldValidator.ValidateFields(request.Headers);
            }
            catch (HttpFieldValidationException invalidField)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest, invalidField.Message, invalidField));
            }

            var content = request.Content;
            if (!secure &&
                content?.TrailerProvider != null &&
                RequestBodyFraming.Resolve(content).Kind != RequestBodyWriteKind.Chunked)
            {
                throw Http11Failure.TryMap(new Http11RequestException(
                    "Request trailers require chunked transfer encoding. " +
                    "Use an unknown-length body or remove the trailer provider."));
            }
        }

        private static bool ResolveAllowCleartext(UHttpRequest request)
        {
            if (request?.MetadataView != null &&
                request.MetadataView.TryGetValue(RequestMetadataKeys.AllowCleartext, out var value) &&
                value is bool allow)
            {
                return allow;
            }

            return CleartextTrafficPolicy.DefaultAllowCleartext;
        }

        /// <summary>
        /// Both protocols leave prohibited names out of the Trailer header field, as they never send
        /// such a trailer (RFC 9110 Section 6.5.1, #635); the omission is recorded, with the names.
        /// </summary>
        internal static void RecordOmittedRequestTrailers(UHttpRequest request, RequestContext context)
        {
            var content = request.Content;
            if (content == null || content.TrailerProvider == null)
                return;

            var omitted = TrailerFieldValidator.GetProhibitedRequestTrailers(content.DeclaredTrailerNames);
            if (omitted == null)
                return;

            context.RecordEvent(
                "TransportRequestTrailerOmitted",
                new Dictionary<string, object> { ["names"] = omitted });
        }

        internal static bool IsHttps(UHttpRequest request) =>
            string.Equals(request.Uri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
    }
}
