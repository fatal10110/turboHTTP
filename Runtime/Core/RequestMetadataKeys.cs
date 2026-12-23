namespace TurboHTTP.Core
{
    /// <summary>
    /// Reserved metadata keys used by built-in interceptors.
    /// </summary>
    public static class RequestMetadataKeys
    {
        /// <summary><see cref="bool"/>: whether redirects are followed. <see cref="UHttpClient"/> sets it from <see cref="UHttpClientOptions.FollowRedirects"/> when that option was assigned, unless the request sets it. Absent means the redirect interceptor's default.</summary>
        public const string FollowRedirects = "turbohttp.follow_redirects";
        /// <summary><see cref="int"/>: maximum redirect hops. <see cref="UHttpClient"/> sets it from <see cref="UHttpClientOptions.MaxRedirects"/> when that option was assigned, unless the request sets it. Absent means the redirect interceptor's default.</summary>
        public const string MaxRedirects = "turbohttp.max_redirects";
        /// <summary><see cref="bool"/>: whether the request is cross-site; the cookie interceptor uses it for SameSite decisions. The redirect interceptor sets it on every hop by a site comparison with the first request of the chain (RFC 6265bis section 5.2: same scheme and same registrable domain, from the registered Public Suffix List or the cookie jar's built-in fallback list), so a hop from <c>api.example.com</c> to <c>auth.example.com</c> stays same-site. Once a hop is cross-site, every later hop of the chain stays cross-site, including same-site ones (a redirect chain is same-site only if every hop is); a caller-supplied <c>true</c> is never reset to <c>false</c>.</summary>
        public const string IsCrossSiteRequest = "turbohttp.is_cross_site";
        /// <summary><see cref="System.Collections.Generic.IEnumerable{T}"/> of <see cref="string"/>, or a single <see cref="string"/> for one name: names of extra headers (for example <c>X-Api-Key</c>) that carry credentials and stay with the request's origin, like <c>Authorization</c>, <c>Proxy-Authorization</c> and <c>Cookie</c>. The redirect interceptor removes them from a hop to another origin, and the default-headers interceptor does not add them as defaults to such a hop, in either interceptor order. Names match case-insensitively; values of another type are ignored. The redirect interceptor writes the names it applies (this list plus the ones passed to its constructor) to every hop it builds. Absent means only the three built-in headers are origin-bound.</summary>
        public const string CrossOriginStrippedHeaders = "turbohttp.cross_origin_stripped_headers";
        /// <summary><see cref="bool"/>: whether a redirect from <c>https://</c> to <c>http://</c> is followed. Absent means the interceptor's default (<c>false</c> unless configured).</summary>
        public const string AllowHttpsToHttpDowngrade = "turbohttp.allow_https_to_http_downgrade";
        /// <summary><see cref="bool"/>: whether the request timeout bounds the whole redirect chain instead of each hop. A request with <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> has no chain budget either way. Absent means the interceptor's default.</summary>
        public const string EnforceRedirectTotalTimeout = "turbohttp.enforce_redirect_total_timeout";
        /// <summary><see cref="bool"/>: set when the caller chose a timeout on the request, so adaptive mobile policies do not override it.</summary>
        public const string ExplicitTimeout = "turbohttp.explicit_timeout";
        /// <summary>
        /// The request-level proxy override, which wins over the client's proxy and the environment.
        /// <see cref="ProxyRequestBuilderExtensions.WithProxy"/> stores an internal read-only copy here
        /// (not a <see cref="TurboHTTP.Core.ProxySettings"/>, so its credentials are not readable from
        /// metadata); a <see cref="TurboHTTP.Core.ProxySettings"/> set directly is also honoured. A null
        /// value means a direct connection. The client's own resolved proxy is not stored here (#550): it
        /// is kept internally, so an absent key means the client proxy policy (or none) applies.
        /// Credentials go only to the proxy hop.
        /// </summary>
        public const string ProxySettings = "turbohttp.proxy.settings";
        /// <summary><see cref="bool"/>: <c>true</c> sends the request line in absolute form (RFC 9112 section 3.2.2) on an HTTP/1.1 request sent without a proxy. Ignored on a proxied request: the transport always uses absolute form to an <c>http://</c> proxy and origin form inside a CONNECT tunnel. The transport never sets it, and callers are not meant to.</summary>
        public const string ProxyAbsoluteForm = "turbohttp.proxy.absolute_form";
        /// <summary><see cref="bool"/>: the request bypasses every proxy, including the environment (<see cref="ProxyRequestBuilderExtensions.WithoutProxy"/>).</summary>
        public const string ProxyDisabled = "turbohttp.proxy.disabled";

        /// <summary>
        /// <see cref="ClientProxyPolicy"/>: the proxy configuration of the <see cref="UHttpClient"/> that
        /// created or sent the request (#550), resolved by each dispatch for the URI it sends (#832). Ignored when <see cref="ProxySettings"/> is set.
        /// </summary>
        internal const string ClientProxyPolicy = "turbohttp.proxy.client_policy";

        /// <summary>
        /// <see cref="bool"/>: whether the transport may send this request in cleartext (an
        /// <c>http://</c> target or an <c>http://</c> proxy leg). <see cref="UHttpClient"/> sets
        /// it from <see cref="UHttpClientOptions.AllowCleartext"/> on every request it sends that does
        /// not set it itself, including requests built with the public <see cref="UHttpRequest"/>
        /// constructor; when absent (a transport used without a client) the transport uses
        /// <see cref="CleartextTrafficPolicy.DefaultAllowCleartext"/>.
        /// </summary>
        public const string AllowCleartext = "turbohttp.transport.allow_cleartext";
        /// <summary>
        /// <see cref="bool"/>: <c>true</c> makes the decompression interceptor leave the request and its
        /// response alone (no <c>Accept-Encoding</c> added, a content-coded body forwarded undecoded with its
        /// headers). The file downloader sets it on resumable downloads, whose byte offsets must refer to the
        /// representation's wire bytes (RFC 9110 section 14.2, #1026).
        /// </summary>
        internal const string DisableTransparentDecompression = "turbohttp.decompression.disabled";
        /// <summary>
        /// <see cref="bool"/>: <c>true</c> makes the auth interceptor (<c>TurboHTTP.Auth</c>) send the request
        /// without asking its token provider and without adding an <c>Authorization</c> header. A token provider
        /// that calls its token endpoint through the same client sets it on that request, so the request neither
        /// carries the access token nor asks the provider again (which can deadlock a refresh). It only stops the
        /// interceptor from adding a credential: an <c>Authorization</c> header already on the request is sent
        /// unchanged. The redirect hops of the request keep the value. Absent, or a value other than the
        /// <see cref="bool"/> <c>true</c>, means the interceptor's normal behavior.
        /// </summary>
        public const string SkipAuth = "turbohttp.auth.skip";
        /// <summary><see cref="string"/>: deduplication key for a request replayed after the app returns from the background (mobile background networking).</summary>
        public const string BackgroundReplayDedupeKey = "turbohttp.background.replay_dedupe_key";
    }
}
