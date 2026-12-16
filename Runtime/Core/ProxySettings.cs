using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Forward-proxy configuration for <see cref="UHttpClientOptions.Proxy"/> and
    /// <see cref="ProxyRequestBuilderExtensions.WithProxy"/>. Only <c>http://</c> proxy addresses are
    /// supported: <c>http://</c> targets are sent in absolute form (RFC 9112 section 3.2.2) and
    /// <c>https://</c> targets go through a <c>CONNECT</c> tunnel (RFC 9110 section 9.3.6), so TLS to
    /// the origin is end to end. The proxy leg itself is cleartext.
    /// A mutable settings object is not thread-safe; the client and the request builder store a
    /// <see cref="Clone"/>, so later changes to the instance you passed do not affect them.
    /// </summary>
    public sealed class ProxySettings
    {
        /// <summary>
        /// Proxy URI (<c>http://host:port</c>). <c>null</c> (the default) configures no explicit proxy:
        /// the environment is consulted instead when <see cref="UseEnvironmentVariables"/> is
        /// <c>true</c>. An address that is not <c>http://</c> is rejected by <see cref="Validate"/>.
        /// </summary>
        public Uri Address { get; set; }

        /// <summary>
        /// Credentials sent to the proxy as <c>Proxy-Authorization</c> (RFC 9110 section 11.7), never
        /// to the origin. They are only sent when <see cref="AllowPlaintextProxyAuth"/> is
        /// <c>true</c>, because the proxy leg is cleartext. Settings built from <c>HTTP_PROXY</c>/
        /// <c>HTTPS_PROXY</c> take them from the variable's <c>user:password@</c> part, and only when
        /// <see cref="AllowPlaintextProxyAuth"/> is set on the client settings (see
        /// <see cref="ProxyEnvironmentResolver.Resolve"/>). The client keeps them out of
        /// <see cref="UHttpRequest.Metadata"/>. Setting credentials without an
        /// <see cref="Address"/> fails <see cref="Validate"/>.
        /// </summary>
        public NetworkCredential Credentials { get; set; }

        /// <summary>
        /// Hosts that skip the proxy. Rules (case-insensitive, optional <c>:port</c> suffix):
        /// <list type="bullet">
        /// <item><c>example.com</c>: that host only.</item>
        /// <item><c>.example.com</c>: <c>example.com</c> and every subdomain (curl <c>NO_PROXY</c> semantics).</item>
        /// <item><c>*.example.com</c>: subdomains only; the apex <c>example.com</c> is not bypassed.</item>
        /// <item><c>10.0.0.0/8</c>, <c>fd00::/8</c>: CIDR, matched only against IP-literal hosts;
        /// a host name is never resolved to test it (curl does the same).</item>
        /// <item><c>::1</c>, <c>[::1]:8080</c>: an IPv6 literal, bare or (with a port) bracketed.</item>
        /// </list>
        /// An internationalized name is compared in its A-label form on both sides (RFC 5890 Section
        /// 2.3.2.1), so a <c>münchen.de</c> or <c>xn--mnchen-3ya.de</c> rule matches either spelling of
        /// the target. <c>NO_PROXY</c>/<c>no_proxy</c> entries (comma-separated) use the same rules.
        /// </summary>
        public IReadOnlyList<string> BypassList { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Default <c>true</c>. With no <see cref="Address"/> set, the proxy comes from the
        /// <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c> environment variables (upper or lower case) and
        /// <c>NO_PROXY</c> is honoured, so a client with no proxy configuration still honours the
        /// process environment (see <see cref="ProxyEnvironmentResolver.Resolve"/>). Set to
        /// <c>false</c> to ignore the environment. Has no effect when <see cref="Address"/> is set.
        /// </summary>
        public bool UseEnvironmentVariables { get; set; } = true;

        /// <summary>
        /// Default <c>false</c>. Only affects environment-variable proxies: an <c>https://</c> target
        /// reads <c>HTTPS_PROXY</c> alone, so without it the request connects directly. When
        /// <c>true</c>, the target falls back to <c>HTTP_PROXY</c> (reached through a CONNECT tunnel).
        /// Has no effect when <see cref="Address"/> is set.
        /// </summary>
        public bool AllowHttpProxyFallbackForHttps { get; set; }

        /// <summary>
        /// Default <c>false</c>. <see cref="Credentials"/> are sent as <c>Proxy-Authorization: Basic</c>
        /// (RFC 7617 section 4) only when this is <c>true</c>, because the proxy leg is cleartext and
        /// the password is readable on the wire.
        /// </summary>
        public bool AllowPlaintextProxyAuth { get; set; }

        /// <summary>
        /// Returns a deep copy: the credentials object and the bypass list are copied, so changing the
        /// copy never changes this instance.
        /// </summary>
        public ProxySettings Clone()
        {
            return new ProxySettings
            {
                Address = Address,
                Credentials = Credentials != null
                    ? new NetworkCredential(Credentials.UserName, Credentials.Password, Credentials.Domain)
                    : null,
                BypassList = BypassList != null ? BypassList.ToArray() : Array.Empty<string>(),
                UseEnvironmentVariables = UseEnvironmentVariables,
                AllowHttpProxyFallbackForHttps = AllowHttpProxyFallbackForHttps,
                AllowPlaintextProxyAuth = AllowPlaintextProxyAuth
            };
        }

        /// <summary>
        /// Checks the settings without contacting anything.
        /// </summary>
        /// <exception cref="ArgumentException"><see cref="Credentials"/> are set without an
        /// <see cref="Address"/>, or the address is not <c>http://</c>.</exception>
        public void Validate()
        {
            if (Address == null)
            {
                if (Credentials != null)
                {
                    throw new ArgumentException(
                        "Proxy credentials cannot be set when Address is null.",
                        nameof(Credentials));
                }

                return;
            }

            if (!string.Equals(Address.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Only http:// proxy addresses are supported.", nameof(Address));
            }
        }
    }

    /// <summary>
    /// Matches a target host and port against proxy bypass rules (the <see cref="ProxySettings.BypassList"/>
    /// and <c>NO_PROXY</c> syntax). Stateless and thread-safe.
    /// </summary>
    public static class ProxyBypassMatcher
    {
        /// <summary>
        /// Whether <paramref name="host"/>:<paramref name="port"/> matches one of
        /// <paramref name="bypassRules"/> (rule syntax: <see cref="ProxySettings.BypassList"/>).
        /// Internationalized names are compared in A-label form on both sides (#378); IPv6 brackets
        /// are ignored on both sides.
        /// </summary>
        /// <param name="host">Target host without port: a name (Unicode or A-label), an IPv4 literal,
        /// or an IPv6 literal with or without brackets.</param>
        /// <param name="port">Target port, compared with a rule's optional <c>:port</c>.</param>
        /// <param name="bypassRules">The rules; null or blank entries are skipped.</param>
        public static bool IsBypassed(string host, int port, IReadOnlyList<string> bypassRules)
        {
            if (string.IsNullOrWhiteSpace(host) || bypassRules == null || bypassRules.Count == 0)
                return false;

            host = WireHost.ToALabel(WireHost.StripBrackets(host));

            for (int i = 0; i < bypassRules.Count; i++)
            {
                var rule = bypassRules[i];
                if (string.IsNullOrWhiteSpace(rule))
                    continue;

                if (MatchesRule(host, port, rule.Trim()))
                    return true;
            }

            return false;
        }

        private static bool MatchesRule(string host, int port, string rule)
        {
            string hostPart = rule;
            int? rulePort = null;

            var lastColon = rule.LastIndexOf(':');
            if (rule[0] == '[')
            {
                // "[v6]" or "[v6]:port" (RFC 3986 Section 3.2.2 brackets).
                var close = rule.IndexOf(']');
                if (close > 1 && close == lastColon - 1 && lastColon < rule.Length - 1 &&
                    int.TryParse(rule.Substring(lastColon + 1), out var bracketedPort))
                {
                    hostPart = rule.Substring(0, close + 1);
                    rulePort = bracketedPort;
                }
            }
            else if (lastColon > 0 && lastColon < rule.Length - 1 && rule.IndexOf(':') == lastColon &&
                     int.TryParse(rule.Substring(lastColon + 1), out var parsedPort))
            {
                // One ':' only: "name:port". Two or more are a bare IPv6 literal or CIDR, which has
                // no port ("::1" is not host ":" with port 1).
                hostPart = rule.Substring(0, lastColon);
                rulePort = parsedPort;
            }

            if (rulePort.HasValue && rulePort.Value != port)
                return false;

            hostPart = NormalizeRuleHost(WireHost.StripBrackets(hostPart));

            if (hostPart.StartsWith("*.", StringComparison.Ordinal))
            {
                // Wildcard: subdomains only. "*" stands for at least one label, so the apex
                // ("example.com" for "*.example.com") does not match (#173).
                var suffix = hostPart.Substring(1);
                return host.Length > suffix.Length
                    && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
            }

            if (hostPart.StartsWith(".", StringComparison.Ordinal))
            {
                return host.EndsWith(hostPart, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(host, hostPart.Substring(1), StringComparison.OrdinalIgnoreCase);
            }

            if (hostPart.Contains("/"))
            {
                // CIDR rules apply to IP-literal hosts only; host names are not resolved here.
                return MatchesCidr(host, hostPart);
            }

            return string.Equals(host, hostPart, StringComparison.OrdinalIgnoreCase);
        }

        // A Unicode rule name (also after "*." or ".") in A-label form, like the host (#378).
        private static string NormalizeRuleHost(string hostPart)
        {
            if (WireHost.IsAscii(hostPart))
                return hostPart; // the common case: compared as written, no allocation

            if (hostPart.StartsWith("*.", StringComparison.Ordinal))
                return "*." + WireHost.ToALabel(hostPart.Substring(2));
            if (hostPart.StartsWith(".", StringComparison.Ordinal))
                return "." + WireHost.ToALabel(hostPart.Substring(1));
            return WireHost.ToALabel(hostPart);
        }

        private static bool MatchesCidr(string host, string cidr)
        {
            if (!IPAddress.TryParse(host, out var hostIp))
                return false;

            var slash = cidr.IndexOf('/');
            if (slash <= 0 || slash >= cidr.Length - 1)
                return false;

            if (!IPAddress.TryParse(cidr.Substring(0, slash), out var network))
                return false;
            if (!int.TryParse(cidr.Substring(slash + 1), out var bits))
                return false;

            if (hostIp.AddressFamily != network.AddressFamily)
            {
                if (hostIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
                    hostIp.IsIPv4MappedToIPv6)
                {
                    hostIp = hostIp.MapToIPv4();
                }

                if (network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
                    network.IsIPv4MappedToIPv6)
                {
                    network = network.MapToIPv4();
                }
            }

            var hostBytes = hostIp.GetAddressBytes();
            var netBytes = network.GetAddressBytes();
            if (hostBytes.Length != netBytes.Length)
                return false;
            var maxBits = hostBytes.Length * 8;
            if (bits < 0 || bits > maxBits)
                return false;

            var fullBytes = bits / 8;
            var remBits = bits % 8;

            for (int i = 0; i < fullBytes; i++)
            {
                if (hostBytes[i] != netBytes[i])
                    return false;
            }

            if (remBits > 0)
            {
                int mask = 0xFF << (8 - remBits);
                if ((hostBytes[fullBytes] & mask) != (netBytes[fullBytes] & mask))
                    return false;
            }

            return true;
        }
    }

    /// <summary>
    /// The client's proxy decision for <see cref="ResolvedFor"/> and the configuration behind it (#832),
    /// stored under the internal <see cref="RequestMetadataKeys.ClientProxyPolicy"/> key. It is the only
    /// carrier of the client's proxy: <see cref="UHttpClient"/> no longer writes the resolved
    /// <see cref="ProxySettings"/> under the public <see cref="RequestMetadataKeys.ProxySettings"/> key, so
    /// interceptors can neither read its credentials nor change the instance later requests use (#550).
    /// Its members are internal and never change, so redirect follow-ups share it through cloned metadata.
    /// </summary>
    internal sealed class ClientProxyPolicy
    {
        internal ClientProxyPolicy(ProxySettings configured, Uri resolvedFor, ProxySettings resolved)
        {
            Configured = configured;
            ResolvedFor = resolvedFor;
            Resolved = resolved;
        }

        /// <summary>The client's <see cref="UHttpClientOptions.Proxy"/> (null: environment defaults).</summary>
        internal ProxySettings Configured { get; }

        internal Uri ResolvedFor { get; }

        /// <summary>The proxy resolved for <see cref="ResolvedFor"/>, or null for a direct connection.</summary>
        internal ProxySettings Resolved { get; }
    }

    /// <summary>
    /// The value <see cref="ProxyRequestBuilderExtensions.WithProxy"/> stores under
    /// <see cref="RequestMetadataKeys.ProxySettings"/>: a private copy of the caller's settings behind
    /// internal members, so interceptors cannot read its credentials or change it through
    /// <see cref="UHttpRequest.Metadata"/> (#550). Redirect follow-ups share it through cloned metadata.
    /// </summary>
    internal sealed class RequestProxyOverride
    {
        internal RequestProxyOverride(ProxySettings settings)
        {
            Settings = settings;
        }

        /// <summary>The request's proxy (a copy nothing else references), or null for a direct connection.</summary>
        internal ProxySettings Settings { get; }
    }

    /// <summary>
    /// The proxy decision for one dispatch, made against the URI actually sent (#828, #832).
    /// </summary>
    internal static class RequestProxyResolver
    {
        /// <summary>
        /// The proxy for this dispatch of <paramref name="request"/>, or null for a direct connection:
        /// <list type="bullet">
        /// <item><see cref="RequestMetadataKeys.ProxyDisabled"/> wins.</item>
        /// <item>A <see cref="RequestMetadataKeys.ProxySettings"/> value is request-level
        /// (<see cref="ProxyRequestBuilderExtensions.WithProxy"/>, or a <see cref="ProxySettings"/> set
        /// directly): a null value or <see cref="ProxySettings.Address"/> means no proxy, a
        /// non-<c>http://</c> address is rejected, and the <see cref="ProxySettings.BypassList"/> is
        /// checked against the request URI.</item>
        /// <item>Otherwise the <see cref="ClientProxyPolicy"/> <see cref="UHttpClient"/> stored applies;
        /// it is re-resolved from the client configuration when the request now targets another scheme,
        /// host or port (a redirect hop), so <c>NO_PROXY</c>/<see cref="ProxySettings.BypassList"/> and
        /// the <c>HTTPS_PROXY</c>/<see cref="ProxySettings.AllowHttpProxyFallbackForHttps"/> rule apply
        /// to that URI.</item>
        /// </list>
        /// </summary>
        /// <exception cref="UHttpException"><see cref="UHttpErrorType.InvalidRequest"/>: the proxy
        /// address is not <c>http://</c>, or a re-resolved environment proxy is invalid. The message
        /// never contains the address (it can carry user:password).</exception>
        internal static ProxySettings ResolveForDispatch(UHttpRequest request)
        {
            var metadata = request?.Metadata;
            if (metadata == null)
                return null;

            if (metadata.TryGetValue(RequestMetadataKeys.ProxyDisabled, out var disabledObj) &&
                disabledObj is bool disabled &&
                disabled)
            {
                return null;
            }

            // #550: the client never writes this key, so any value in it is a request-level override.
            if (metadata.TryGetValue(RequestMetadataKeys.ProxySettings, out var settingsObj))
            {
                var settings = settingsObj is RequestProxyOverride requestOverride
                    ? requestOverride.Settings
                    : settingsObj as ProxySettings;
                return ResolveRequestLevel(request.Uri, settings);
            }

            if (metadata.TryGetValue(RequestMetadataKeys.ClientProxyPolicy, out var policyObj) &&
                policyObj is ClientProxyPolicy policy)
            {
                return SameProxyTarget(policy.ResolvedFor, request.Uri)
                    ? policy.Resolved
                    : ProxyEnvironmentResolver.Resolve(request.Uri, policy.Configured);
            }

            return null;
        }

        private static ProxySettings ResolveRequestLevel(Uri target, ProxySettings settings)
        {
            if (settings?.Address == null)
                return null;

            if (!string.Equals(settings.Address.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The request's proxy address is not http://; only http:// proxies are supported."));
            }

            if (ProxyBypassMatcher.IsBypassed(WireHost.LookupHost(target), target.Port, settings.BypassList))
                return null;

            return settings;
        }

        // Proxy selection depends only on the scheme (HTTPS_PROXY), host and port (bypass rules).
        private static bool SameProxyTarget(Uri resolvedFor, Uri target)
        {
            if (ReferenceEquals(resolvedFor, target))
                return true;

            return resolvedFor != null && target != null &&
                resolvedFor.Port == target.Port &&
                string.Equals(resolvedFor.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(resolvedFor.Host, target.Host, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Decides which proxy, if any, applies to a target URI. Stateless and thread-safe; it reads the
    /// process environment on every call.
    /// </summary>
    public static class ProxyEnvironmentResolver
    {
        /// <summary>
        /// Resolves the proxy for <paramref name="targetUri"/>. <see cref="UHttpClient"/> calls this once
        /// per request and again when a redirect hop changes the proxy target.
        /// <list type="number">
        /// <item>An explicit <see cref="ProxySettings.Address"/> wins and the environment is not read;
        /// <see cref="ProxySettings.BypassList"/> can still bypass it.</item>
        /// <item>Otherwise, when <see cref="ProxySettings.UseEnvironmentVariables"/> is <c>true</c> (also
        /// when <paramref name="configured"/> is <c>null</c>), <c>HTTPS_PROXY</c> (https targets) or
        /// <c>HTTP_PROXY</c> (http targets; https targets only with
        /// <see cref="ProxySettings.AllowHttpProxyFallbackForHttps"/>) is read, and <c>NO_PROXY</c>
        /// applies. User information in the variable (<c>http://user:password@host:port</c>) becomes the
        /// returned <see cref="ProxySettings.Credentials"/> only when
        /// <paramref name="configured"/> sets <see cref="ProxySettings.AllowPlaintextProxyAuth"/>
        /// (the proxy leg is cleartext); it is removed from the returned
        /// <see cref="ProxySettings.Address"/> either way (#552).</item>
        /// </list>
        /// </summary>
        /// <param name="targetUri">The request URI.</param>
        /// <param name="configured">The client-level settings; may be <c>null</c>.</param>
        /// <returns>The settings to use, or <c>null</c> to connect directly (no proxy configured,
        /// bypassed, environment disabled, or an unparseable environment value).</returns>
        /// <exception cref="ArgumentNullException"><paramref name="targetUri"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="configured"/> fails
        /// <see cref="ProxySettings.Validate"/>.</exception>
        /// <exception cref="UHttpException"><see cref="UHttpErrorType.InvalidRequest"/>: the environment
        /// names a proxy that is not <c>http://</c>, or one with user information while
        /// <see cref="ProxySettings.AllowPlaintextProxyAuth"/> is off. The value is never echoed because it
        /// can carry credentials.</exception>
        public static ProxySettings Resolve(Uri targetUri, ProxySettings configured)
        {
            if (targetUri == null)
                throw new ArgumentNullException(nameof(targetUri));

            configured?.Validate();

            if (configured != null && configured.Address != null)
            {
                if (ProxyBypassMatcher.IsBypassed(WireHost.LookupHost(targetUri), targetUri.Port, configured.BypassList))
                    return null;
                return configured;
            }

            if (configured != null && !configured.UseEnvironmentVariables)
                return null;

            var envValue = ResolveEnvironmentProxy(
                targetUri.Scheme,
                configured?.AllowHttpProxyFallbackForHttps ?? false,
                out var envName);
            if (string.IsNullOrWhiteSpace(envValue))
                return null;

            if (!Uri.TryCreate(envValue, UriKind.Absolute, out var proxyUri))
                return null;

            var noProxy = Environment.GetEnvironmentVariable("NO_PROXY")
                ?? Environment.GetEnvironmentVariable("no_proxy");
            var bypassRules = ParseNoProxyRules(noProxy);
            if (ProxyBypassMatcher.IsBypassed(WireHost.LookupHost(targetUri), targetUri.Port, bypassRules))
                return null;

            if (!string.Equals(proxyUri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                // Typed failure instead of the raw ArgumentException of Validate() (#173). The
                // value is not echoed: proxy URLs can carry user:password.
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The " + envName + " environment variable names a proxy that is not http://; only http:// proxies are supported. " +
                    "Configure UHttpClientOptions.Proxy, or set ProxySettings.UseEnvironmentVariables = false to ignore the environment."));
            }

            // #552: user:password@ in the variable is the proxy's Basic credentials (RFC 7617 section 4),
            // sent in cleartext on the proxy leg. Use them only with the same consent as configured
            // credentials, otherwise fail with a typed error instead of a later unanswered 407; never
            // keep them in the address.
            var allowPlaintextProxyAuth = configured?.AllowPlaintextProxyAuth ?? false;
            NetworkCredential credentials = null;
            if (!string.IsNullOrEmpty(proxyUri.UserInfo))
            {
                if (!allowPlaintextProxyAuth)
                {
                    throw new UHttpException(new UHttpError(
                        UHttpErrorType.InvalidRequest,
                        "The " + envName + " environment variable carries proxy credentials (user:password@), which are sent to the proxy in cleartext. " +
                        "Set ProxySettings.AllowPlaintextProxyAuth = true in UHttpClientOptions.Proxy to use them, or remove them from the variable."));
                }

                credentials = ParseUserInfo(proxyUri.UserInfo, envName);
                proxyUri = new UriBuilder(proxyUri) { UserName = string.Empty, Password = string.Empty }.Uri;
            }

            var resolved = new ProxySettings
            {
                Address = proxyUri,
                Credentials = credentials,
                BypassList = bypassRules,
                UseEnvironmentVariables = true,
                AllowHttpProxyFallbackForHttps = configured?.AllowHttpProxyFallbackForHttps ?? false,
                AllowPlaintextProxyAuth = allowPlaintextProxyAuth
            };

            return resolved;
        }

        // Uri.UserInfo is percent-encoded (RFC 3986 section 3.2.1): split at the first ':' before
        // decoding, so an encoded ':' (%3A) can stay inside the password. RFC 7617 section 2: a user-id
        // containing ':' is invalid (Basic would split it at that colon and send another credential),
        // and neither part may contain a control character. Such values are rejected with a typed
        // error that names only the variable, never the value.
        private static NetworkCredential ParseUserInfo(string userInfo, string envName)
        {
            var separator = userInfo.IndexOf(':');
            var userName = Uri.UnescapeDataString(separator < 0 ? userInfo : userInfo.Substring(0, separator));
            var password = Uri.UnescapeDataString(separator < 0 ? string.Empty : userInfo.Substring(separator + 1));
            if (userName.IndexOf(':') >= 0 || ContainsControlCharacter(userName) || ContainsControlCharacter(password))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The " + envName + " environment variable carries proxy credentials that Basic authentication cannot send " +
                    "(RFC 7617: the user name must not contain ':' and neither part may contain control characters). " +
                    "Fix the variable, or configure UHttpClientOptions.Proxy.Credentials instead."));
            }

            return new NetworkCredential(userName, password);
        }

        private static bool ContainsControlCharacter(string value)
        {
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c < 0x20 || c == 0x7F)
                    return true;
            }

            return false;
        }

        private static string ResolveEnvironmentProxy(string scheme, bool allowHttpFallbackForHttps, out string envName)
        {
            if (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                var httpsProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY")
                    ?? Environment.GetEnvironmentVariable("https_proxy");
                if (!string.IsNullOrWhiteSpace(httpsProxy))
                {
                    envName = "HTTPS_PROXY";
                    return httpsProxy;
                }

                if (!allowHttpFallbackForHttps)
                {
                    envName = null;
                    return null;
                }
            }

            envName = "HTTP_PROXY";
            return Environment.GetEnvironmentVariable("HTTP_PROXY")
                ?? Environment.GetEnvironmentVariable("http_proxy");
        }

        private static IReadOnlyList<string> ParseNoProxyRules(string noProxy)
        {
            if (string.IsNullOrWhiteSpace(noProxy))
                return Array.Empty<string>();

            var tokens = noProxy.Split(',');
            var result = new List<string>(tokens.Length);
            for (int i = 0; i < tokens.Length; i++)
            {
                var trimmed = tokens[i]?.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed))
                    result.Add(trimmed);
            }

            return result;
        }
    }
}
