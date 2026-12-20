using System;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// The WebSocket cleartext policy (#85): a <c>ws://</c> target, or the leg to an <c>http://</c> proxy, needs
    /// <see cref="WebSocketConnectionOptions.AllowCleartext"/> and a <see cref="CleartextTrafficPolicy"/> that
    /// permits the host. <see cref="WebSocketConnection"/> applies it before calling any transport, built-in or
    /// custom (#1140); <c>RawSocketWebSocketTransport</c> applies it again before DNS or a socket, for callers that
    /// use the transport directly. The messages never contain the host (#309, #368).
    /// </summary>
    internal static class WebSocketCleartextGuard
    {
        internal const string CleartextTargetMessage =
            "Cleartext ws:// connection is not permitted. Use wss://, or set " +
            "WebSocketConnectionOptions.AllowCleartext = true (the platform cleartext policy must also permit the host).";

        internal const string CleartextProxyMessage =
            "Cleartext connection to the http:// proxy is not permitted. Set " +
            "WebSocketConnectionOptions.AllowCleartext = true (the platform cleartext policy must also permit the host).";

        /// <summary>
        /// Throws <see cref="WebSocketException"/> (<see cref="WebSocketError.CleartextNotPermitted"/>) when
        /// <paramref name="options"/> or the platform policy refuses a cleartext leg of a connection to
        /// <paramref name="uri"/>. <paramref name="wireHost"/> is the URI's RFC 3986 wire host
        /// (<see cref="WireHost.TryFromUri"/>).
        /// </summary>
        internal static void ThrowIfNotPermitted(Uri uri, string wireHost, WebSocketConnectionOptions options)
        {
            bool secure = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase);
            string lookupHost = GetLookupHost(uri, wireHost);
            int port = uri.IsDefaultPort ? (secure ? 443 : 80) : uri.Port;

            // #1157: the proxy bypass rules match the lookup host with the target port, as in the transport.
            var proxySettings = options.ProxySettings ?? WebSocketProxySettings.None;
            bool useProxy = proxySettings.IsConfigured && !proxySettings.ShouldBypass(lookupHost, port);

            ThrowIfNotPermitted(
                secure,
                lookupHost,
                useProxy,
                useProxy ? GetProxyLookupHost(proxySettings.ProxyUri) : null,
                options.AllowCleartext);
        }

        /// <summary>
        /// The check on hosts the caller already resolved: the target's lookup host for a <c>ws://</c> URI, and the
        /// proxy's lookup host when the connection goes through an <c>http://</c> proxy (whose CONNECT and
        /// Proxy-Authorization travel unencrypted even for a <c>wss://</c> target).
        /// </summary>
        internal static void ThrowIfNotPermitted(
            bool secure,
            string lookupHost,
            bool useProxy,
            string proxyLookupHost,
            bool allowCleartext)
        {
            if (!secure && !CleartextTrafficPolicy.IsPermitted(lookupHost, allowCleartext))
                throw new WebSocketException(WebSocketError.CleartextNotPermitted, CleartextTargetMessage);

            if (useProxy && !CleartextTrafficPolicy.IsPermitted(proxyLookupHost, allowCleartext))
                throw new WebSocketException(WebSocketError.CleartextNotPermitted, CleartextProxyMessage);
        }

        /// <summary>
        /// The host proxy bypass, the cleartext policy and DNS see (#368): an IPv6 literal without
        /// brackets (as Unity Mono's <see cref="Uri.Host"/> returns it; .NET keeps the brackets),
        /// otherwise the wire host (A-label for an IDN, an ASCII name or IPv4 literal unchanged).
        /// </summary>
        internal static string GetLookupHost(Uri uri, string wireHost)
        {
            if (uri.HostNameType == UriHostNameType.IPv6)
                return StripBrackets(uri.Host);

            return wireHost;
        }

        /// <summary>
        /// The proxy's lookup host: its wire host like the target's, or <see cref="Uri.Host"/> when it
        /// has none (the proxy URI is only checked for a non-blank host; DNS then fails as before).
        /// </summary>
        internal static string GetProxyLookupHost(Uri proxyUri)
        {
            return WireHost.TryFromUri(proxyUri, out var proxyWireHost, out _)
                ? GetLookupHost(proxyUri, proxyWireHost)
                : StripBrackets(proxyUri.Host);
        }

        private static string StripBrackets(string host)
        {
            return host.Length > 2 && host[0] == '[' && host[host.Length - 1] == ']'
                ? host.Substring(1, host.Length - 2)
                : host;
        }
    }
}
