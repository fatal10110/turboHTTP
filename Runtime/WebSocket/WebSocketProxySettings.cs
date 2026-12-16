#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Net;
using TurboHTTP.Core;

namespace TurboHTTP.WebSocket
{
    /// <summary>User name and password for proxy Basic authentication.</summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public readonly struct ProxyCredentials
    {
        /// <summary>
        /// Creates credentials; null values become empty strings. Basic sends
        /// <c>base64(user-id ":" password)</c>, so the values must be sendable as Basic (RFC 7617 section 2).
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="username"/> contains <c>':'</c>, or either value
        /// contains a control character (U+0000-U+001F, U+007F). The message never contains the values.</exception>
        public ProxyCredentials(string username, string password)
        {
            // #1089: a ':' in the user-id would make the proxy split the credentials at that colon and
            // authenticate another user with another password.
            if (!ProxyBasicCredentials.CanSend(username, password))
            {
                throw new ArgumentException(
                    "Proxy credentials cannot be sent with Basic authentication (RFC 7617 section 2: " +
                    "the user name must not contain ':' and neither part may contain control characters).",
                    ProxyBasicCredentials.CanSend(username, null) ? nameof(password) : nameof(username));
            }

            Username = username ?? string.Empty;
            Password = password ?? string.Empty;
        }

        /// <summary>Proxy user name.</summary>
        public string Username { get; }

        /// <summary>Proxy password.</summary>
        public string Password { get; }
    }

    /// <summary>
    /// HTTP CONNECT proxy settings for a WebSocket connection. Bypass rules and the plaintext-auth consent
    /// follow Core's <see cref="ProxySettings"/>; <see cref="FromProxySettings"/> builds these settings from
    /// the same <see cref="ProxySettings"/> an HTTP client uses (#1157).
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public sealed class WebSocketProxySettings
    {
        private static readonly IReadOnlyList<string> EmptyBypassList = Array.Empty<string>();

        /// <summary>No proxy: connect directly.</summary>
        public static readonly WebSocketProxySettings None = new WebSocketProxySettings();

        /// <summary>Creates settings with no proxy (same as <see cref="None"/>).</summary>
        public WebSocketProxySettings()
        {
            ProxyUri = null;
            Credentials = null;
            BypassList = EmptyBypassList;
        }

        /// <summary>
        /// Creates settings for an <c>http://</c> proxy. Throws when <paramref name="proxyUri"/> is null, relative,
        /// not <c>http</c> or has no host. <see cref="AllowPlaintextProxyAuth"/> is <see langword="true"/>, so
        /// <see cref="WebSocketConnectionOptions.AllowCleartext"/> alone decides whether the credentials may cross
        /// the cleartext proxy leg; use <see cref="FromProxySettings"/> for the separate opt-in of Core's
        /// <see cref="ProxySettings.AllowPlaintextProxyAuth"/>.
        /// </summary>
        /// <param name="proxyUri">Absolute <c>http://</c> proxy URI.</param>
        /// <param name="credentials">Basic credentials for the proxy, or null.</param>
        /// <param name="bypassList">Bypass rules in the <see cref="ProxySettings.BypassList"/> syntax, or null.</param>
        public WebSocketProxySettings(
            Uri proxyUri,
            ProxyCredentials? credentials = null,
            IReadOnlyList<string> bypassList = null)
            : this(proxyUri, credentials, bypassList, allowPlaintextProxyAuth: true)
        {
        }

        private WebSocketProxySettings(
            Uri proxyUri,
            ProxyCredentials? credentials,
            IReadOnlyList<string> bypassList,
            bool allowPlaintextProxyAuth)
        {
            if (proxyUri == null)
                throw new ArgumentNullException(nameof(proxyUri));
            if (!proxyUri.IsAbsoluteUri)
                throw new ArgumentException("Proxy URI must be absolute.", nameof(proxyUri));
            if (!string.Equals(proxyUri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "Only http:// proxy endpoints are supported in this release.",
                    nameof(proxyUri));
            }
            if (string.IsNullOrWhiteSpace(proxyUri.Host))
                throw new ArgumentException("Proxy URI host is required.", nameof(proxyUri));

            ProxyUri = proxyUri;
            Credentials = credentials;
            AllowPlaintextProxyAuth = allowPlaintextProxyAuth;
            BypassList = bypassList != null
                ? new List<string>(bypassList)
                : EmptyBypassList;
        }

        /// <summary>
        /// Creates WebSocket settings from Core's <see cref="ProxySettings"/>, so a WebSocket and an HTTP client
        /// share one proxy address, credential type, bypass rule grammar and plaintext-auth consent flag. The
        /// values are copied: later changes to <paramref name="settings"/> do not affect the result.
        /// </summary>
        /// <remarks>
        /// The environment (<c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>, <c>NO_PROXY</c>) is not read here, because it
        /// depends on the target; to apply it as an HTTP request would, pass
        /// <c>ProxyEnvironmentResolver.Resolve(target, settings)</c> (with <c>wss</c> treated as <c>https</c>).
        /// <see cref="NetworkCredential.Domain"/> is not used: Basic authentication has no domain.
        /// </remarks>
        /// <param name="settings">The proxy settings; validated with <see cref="ProxySettings.Validate"/>.</param>
        /// <returns><see cref="None"/> when <see cref="ProxySettings.Address"/> is null; otherwise settings with the
        /// address, credentials, bypass list and <see cref="ProxySettings.AllowPlaintextProxyAuth"/> of
        /// <paramref name="settings"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="settings"/> fails <see cref="ProxySettings.Validate"/>,
        /// or its address is not an absolute <c>http://</c> URI with a host.</exception>
        public static WebSocketProxySettings FromProxySettings(ProxySettings settings)
        {
            if (settings == null)
                throw new ArgumentNullException(nameof(settings));

            settings.Validate();
            if (settings.Address == null)
                return None;

            ProxyCredentials? credentials = null;
            if (settings.Credentials != null)
                credentials = new ProxyCredentials(settings.Credentials.UserName, settings.Credentials.Password);

            return new WebSocketProxySettings(
                settings.Address,
                credentials,
                settings.BypassList,
                settings.AllowPlaintextProxyAuth);
        }

        /// <summary>Absolute <c>http://</c> proxy URI, or null when no proxy is configured.</summary>
        public Uri ProxyUri { get; }

        /// <summary>
        /// Credentials sent as Basic <c>Proxy-Authorization</c> on the CONNECT request, or null. They are sent only
        /// in answer to a 407 that offers Basic, and only when both <see cref="AllowPlaintextProxyAuth"/> and
        /// <see cref="WebSocketConnectionOptions.AllowCleartext"/> allow it (RFC 7617 section 4).
        /// </summary>
        public ProxyCredentials? Credentials { get; }

        /// <summary>
        /// Whether <see cref="Credentials"/> may be sent over the cleartext leg to the <c>http://</c> proxy
        /// (<see cref="WebSocketConnectionOptions.AllowCleartext"/> must also allow it). Copied from
        /// <see cref="ProxySettings.AllowPlaintextProxyAuth"/> by <see cref="FromProxySettings"/>; settings made with
        /// the constructor have <see langword="true"/>.
        /// </summary>
        public bool AllowPlaintextProxyAuth { get; }

        /// <summary>Hosts that connect directly, in the <see cref="ProxySettings.BypassList"/> syntax; see <see cref="ShouldBypass(string, int)"/>.</summary>
        public IReadOnlyList<string> BypassList { get; }

        /// <summary>Whether <see cref="ProxyUri"/> is set.</summary>
        public bool IsConfigured => ProxyUri != null;

        /// <summary>
        /// Whether a connection to <paramref name="host"/>:<paramref name="port"/> skips the proxy: a
        /// <see cref="BypassList"/> rule matches it as <see cref="ProxyBypassMatcher.IsBypassed"/> decides for
        /// HTTP requests (exact name, <c>.domain</c>, <c>*.domain</c>, CIDR, bracketed or bare IPv6, optional
        /// <c>:port</c>; internationalized names compared in A-label form).
        /// </summary>
        /// <param name="host">Target host without port: a name, an IPv4 literal or an IPv6 literal with or without brackets.</param>
        /// <param name="port">Target port, compared with a rule's optional <c>:port</c>.</param>
        public bool ShouldBypass(string host, int port)
        {
            return IsConfigured && ProxyBypassMatcher.IsBypassed(host, port, BypassList);
        }

        /// <summary>
        /// Whether a connection to <paramref name="host"/> skips the proxy, with the rules of
        /// <see cref="ShouldBypass(string, int)"/>; a rule with a <c>:port</c> never matches here.
        /// </summary>
        /// <param name="host">Target host without port, as a name, IPv4 literal or IPv6 literal.</param>
        public bool ShouldBypass(string host)
        {
            return ShouldBypass(host, -1);
        }
    }
}
