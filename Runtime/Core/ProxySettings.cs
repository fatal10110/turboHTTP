using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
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
        /// <c>true</c>. An address that is not <c>http://</c> is rejected by <see cref="Validate"/>, and so
        /// is one with user information (<c>http://user:password@host:port</c>, #1382): put the proxy's
        /// user name and password in <see cref="Credentials"/> and opt in with
        /// <see cref="AllowPlaintextProxyAuth"/>, so they are sent only as <c>Proxy-Authorization</c>
        /// and never kept in an address that can reach logs or exceptions.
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
        /// <see cref="Address"/> fails <see cref="Validate"/>, and so does a user name that Basic
        /// authentication cannot send (RFC 7617 section 2: it contains <c>':'</c>, or either part
        /// contains a control character). Unity's <see cref="NetworkCredential.Password"/> returns a
        /// password only up to its first NUL; <see cref="Validate"/> detects that and fails too, so a
        /// shortened password is never sent. Settings stored directly under
        /// <see cref="RequestMetadataKeys.ProxySettings"/> skip <see cref="Validate"/>: the same credentials
        /// then fail the send with <see cref="UHttpErrorType.InvalidRequest"/>. Credentials read from an
        /// environment variable are checked as decoded strings before they become a credential.
        /// </summary>
        public NetworkCredential Credentials { get; set; }

        /// <summary>
        /// Hosts that skip the proxy. Rules (case-insensitive, optional <c>:port</c> suffix):
        /// <list type="bullet">
        /// <item><c>example.com</c>: that host only (a <c>NO_PROXY</c> entry differs, see below).</item>
        /// <item><c>.example.com</c>: <c>example.com</c> and every subdomain (curl <c>NO_PROXY</c> semantics).</item>
        /// <item><c>*.example.com</c>: subdomains only; the apex <c>example.com</c> is not bypassed.</item>
        /// <item><c>10.0.0.0/8</c>, <c>fd00::/8</c>: CIDR, matched only against IP-literal hosts;
        /// a host name is never resolved to test it (curl does the same).</item>
        /// <item><c>::1</c>, <c>[::1]:8080</c>: an IPv6 literal, bare or (with a port) bracketed.</item>
        /// </list>
        /// An internationalized name is compared in its A-label form on both sides (RFC 5890 Section
        /// 2.3.2.1), so a <c>münchen.de</c> or <c>xn--mnchen-3ya.de</c> rule matches either spelling of
        /// the target.
        /// <para><c>NO_PROXY</c>/<c>no_proxy</c> entries (comma-separated) use the same rules with two
        /// differences, as curl does (#549): a bare domain (<c>example.com</c>) matches the domain and
        /// every subdomain, like <c>.example.com</c>; and a lone <c>*</c> bypasses the proxy for every
        /// host. In this list a bare domain stays an exact host and <c>*</c> matches nothing.</para>
        /// </summary>
        public IReadOnlyList<string> BypassList { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Default <c>true</c>. With no <see cref="Address"/> set, the proxy comes from the
        /// <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c> environment variables (upper or lower case) and
        /// <c>NO_PROXY</c> is honoured, so a client with no proxy configuration still honours the
        /// process environment (see <see cref="ProxyEnvironmentResolver.Resolve"/>). Set to
        /// <c>false</c> to ignore the environment. Has no effect when <see cref="Address"/> is set.
        /// A <see cref="UHttpClient"/> reads the variables once, when its first request is created, and
        /// keeps them for its lifetime (#551): later changes need a new client. An unusable value (a
        /// proxy that is not <c>http://</c>, or user information it may not use) fails that request's
        /// send with <see cref="UHttpErrorType.InvalidRequest"/>; creating the request never throws for it.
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

        // BypassList, parsed. Immutable once published; written and read with Volatile, so concurrent readers
        // at worst parse twice. The list can belong to the caller, who may change it in place, so a reader
        // checks that it still holds the parsed strings before using this.
        private ProxyBypassRuleSet _bypassRules;

        /// <summary>
        /// Whether <see cref="BypassList"/> bypasses this proxy for <paramref name="target"/>, as
        /// <see cref="ProxyBypassMatcher.IsBypassed"/> decides, with the rules parsed once.
        /// </summary>
        internal bool IsBypassed(Uri target)
        {
            return CurrentBypassRules().Matches(target);
        }

        private ProxyBypassRuleSet CurrentBypassRules()
        {
            var list = BypassList;
            var rules = Volatile.Read(ref _bypassRules);
            if (rules != null && rules.IsParsedFrom(list))
                return rules;

            rules = ProxyBypassRuleSet.Parse(list);
            Volatile.Write(ref _bypassRules, rules);
            return rules;
        }

        /// <summary>
        /// Returns a deep copy: the credentials object and the bypass list are copied, so changing the
        /// copy never changes this instance.
        /// </summary>
        public ProxySettings Clone()
        {
            return new ProxySettings
            {
                Address = Address,
                Credentials = CloneCredentials(Credentials),
                BypassList = BypassList != null ? BypassList.ToArray() : Array.Empty<string>(),
                UseEnvironmentVariables = UseEnvironmentVariables,
                AllowHttpProxyFallbackForHttps = AllowHttpProxyFallbackForHttps,
                AllowPlaintextProxyAuth = AllowPlaintextProxyAuth,
                // The copy holds the same strings, so settings used for many requests (WithProxy) are parsed once.
                _bypassRules = CurrentBypassRules()
            };
        }

        // #1513: copies SecurePassword, because Password can be cut at a NUL. A copy made from the cut value
        // would pass Validate(), and the client validates its own copy.
        private static NetworkCredential CloneCredentials(NetworkCredential credentials)
        {
            if (credentials == null)
                return null;

            using var password = credentials.SecurePassword;
            return new NetworkCredential(credentials.UserName, password, credentials.Domain);
        }

        /// <summary>
        /// Checks the settings without contacting anything.
        /// </summary>
        /// <exception cref="ArgumentException"><see cref="Credentials"/> are set without an
        /// <see cref="Address"/>; the address is not <c>http://</c> or carries user information; or the
        /// credentials cannot be sent as Basic (RFC 7617 section 2: a user name with <c>':'</c>, or a
        /// control character in either part). The message never contains the address or the
        /// credentials.</exception>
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

            // #1382: user:password@ in the address would be kept in a value that reaches logs and
            // exceptions, and would bypass the AllowPlaintextProxyAuth consent. The address is not echoed.
            if (!string.IsNullOrEmpty(Address.UserInfo))
            {
                throw new ArgumentException(
                    "The proxy address must not carry user information (user:password@). " +
                    "Set ProxySettings.Credentials and ProxySettings.AllowPlaintextProxyAuth = true instead.",
                    nameof(Address));
            }

            // #1089: Basic sends base64(user-id ":" password), so a ':' in the user-id would split into
            // other credentials, and neither part may carry a control character (RFC 7617 section 2).
            if (Credentials != null && !ProxyBasicCredentials.CanSend(Credentials))
            {
                throw new ArgumentException(
                    "The proxy credentials cannot be sent with Basic authentication (RFC 7617 section 2: " +
                    "the user name must not contain ':' and neither part may contain control characters).",
                    nameof(Credentials));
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
            IPAddress hostIp = null;

            for (int i = 0; i < bypassRules.Count; i++)
            {
                var rule = bypassRules[i];
                if (string.IsNullOrWhiteSpace(rule))
                    continue;

                if (ProxyBypassRule.Parse(rule).Matches(host, port, ref hostIp))
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// The non-blank rules of one bypass list, parsed once (#565). Immutable and thread-safe.
    /// </summary>
    internal sealed class ProxyBypassRuleSet
    {
        private static readonly ProxyBypassRuleSet Empty =
            new ProxyBypassRuleSet(Array.Empty<string>(), Array.Empty<ProxyBypassRule>());

        // The list's entries as they were parsed, blank ones included.
        private readonly string[] _source;
        private readonly ProxyBypassRule[] _rules;

        private ProxyBypassRuleSet(string[] source, ProxyBypassRule[] rules)
        {
            _source = source;
            _rules = rules;
        }

        internal static ProxyBypassRuleSet Parse(IReadOnlyList<string> list)
        {
            if (list == null || list.Count == 0)
                return Empty;

            var source = list.ToArray();
            var rules = new List<ProxyBypassRule>(source.Length);
            foreach (var rule in source)
            {
                if (!string.IsNullOrWhiteSpace(rule))
                    rules.Add(ProxyBypassRule.Parse(rule));
            }

            return new ProxyBypassRuleSet(source, rules.ToArray());
        }

        /// <summary>Whether <paramref name="list"/> holds exactly the strings this set was parsed from.</summary>
        internal bool IsParsedFrom(IReadOnlyList<string> list)
        {
            var count = list?.Count ?? 0;
            if (count != _source.Length)
                return false;

            for (int i = 0; i < count; i++)
            {
                if (!ReferenceEquals(list[i], _source[i]))
                    return false;
            }

            return true;
        }

        /// <summary>Whether one of the rules matches the host and port of <paramref name="target"/>.</summary>
        internal bool Matches(Uri target)
        {
            if (_rules.Length == 0)
                return false;

            // The same host form ProxyBypassMatcher.IsBypassed compares.
            var host = WireHost.LookupHost(target);
            if (string.IsNullOrWhiteSpace(host))
                return false;

            host = WireHost.ToALabel(WireHost.StripBrackets(host));
            var port = target.Port;
            IPAddress hostIp = null;
            for (int i = 0; i < _rules.Length; i++)
            {
                if (_rules[i].Matches(host, port, ref hostIp))
                    return true;
            }

            return false;
        }
    }

    /// <summary>One parsed bypass rule (syntax: <see cref="ProxySettings.BypassList"/>). Immutable.</summary>
    internal readonly struct ProxyBypassRule
    {
        private enum RuleKind
        {
            Exact,
            Subdomains,
            DomainAndSubdomains,
            Cidr,
            // A malformed CIDR: matches no host.
            Never
        }

        private readonly RuleKind _kind;
        // Null: the rule applies to every port.
        private readonly int? _port;
        // The host (Exact, DomainAndSubdomains), or null.
        private readonly string _name;
        // The host's required ending, with its leading '.' (Subdomains, DomainAndSubdomains), or null.
        private readonly string _suffix;
        // Cidr only: the network address, its IPv4 form when it is IPv4-mapped IPv6 (else null), and the prefix length.
        private readonly byte[] _network;
        private readonly byte[] _mappedNetwork;
        private readonly int _prefixBits;

        private ProxyBypassRule(
            RuleKind kind,
            int? port,
            string name = null,
            string suffix = null,
            byte[] network = null,
            byte[] mappedNetwork = null,
            int prefixBits = 0)
        {
            _kind = kind;
            _port = port;
            _name = name;
            _suffix = suffix;
            _network = network;
            _mappedNetwork = mappedNetwork;
            _prefixBits = prefixBits;
        }

        /// <summary>Parses a rule that is not blank. Never throws: a malformed rule matches no host, or only
        /// its own text.</summary>
        internal static ProxyBypassRule Parse(string rule)
        {
            rule = rule.Trim();
            string hostPart = rule;
            int? rulePort = null;

            var lastColon = rule.LastIndexOf(':');
            if (rule[0] == '[')
            {
                // "[v6]" or "[v6]:port" (RFC 3986 Section 3.2.2 brackets).
                var close = rule.IndexOf(']');
                if (close > 1 && close == lastColon - 1 && lastColon < rule.Length - 1 &&
                    TryParseNumber(rule.Substring(lastColon + 1), out var bracketedPort))
                {
                    hostPart = rule.Substring(0, close + 1);
                    rulePort = bracketedPort;
                }
            }
            else if (lastColon > 0 && lastColon < rule.Length - 1 && rule.IndexOf(':') == lastColon &&
                     TryParseNumber(rule.Substring(lastColon + 1), out var parsedPort))
            {
                // One ':' only: "name:port". Two or more are a bare IPv6 literal or CIDR, which has
                // no port ("::1" is not host ":" with port 1).
                hostPart = rule.Substring(0, lastColon);
                rulePort = parsedPort;
            }

            hostPart = NormalizeRuleHost(WireHost.StripBrackets(hostPart));

            if (hostPart.StartsWith("*.", StringComparison.Ordinal))
            {
                // Wildcard: subdomains only. "*" stands for at least one label, so the apex
                // ("example.com" for "*.example.com") does not match (#173).
                return new ProxyBypassRule(RuleKind.Subdomains, rulePort, suffix: hostPart.Substring(1));
            }

            if (hostPart.StartsWith(".", StringComparison.Ordinal))
            {
                return new ProxyBypassRule(
                    RuleKind.DomainAndSubdomains, rulePort, name: hostPart.Substring(1), suffix: hostPart);
            }

            if (hostPart.Contains("/"))
                return ParseCidr(hostPart, rulePort);

            return new ProxyBypassRule(RuleKind.Exact, rulePort, name: hostPart);
        }

        /// <summary>
        /// Whether the rule matches. <paramref name="host"/> is in A-label form without brackets;
        /// <paramref name="hostIp"/> carries its parsed address from one CIDR rule to the next (null: not parsed yet).
        /// </summary>
        internal bool Matches(string host, int port, ref IPAddress hostIp)
        {
            if (_port.HasValue && _port.Value != port)
                return false;

            switch (_kind)
            {
                case RuleKind.Exact:
                    return string.Equals(host, _name, StringComparison.OrdinalIgnoreCase);
                case RuleKind.Subdomains:
                    return host.Length > _suffix.Length
                        && host.EndsWith(_suffix, StringComparison.OrdinalIgnoreCase);
                case RuleKind.DomainAndSubdomains:
                    return host.EndsWith(_suffix, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(host, _name, StringComparison.OrdinalIgnoreCase);
                case RuleKind.Cidr:
                    // CIDR rules apply to IP-literal hosts only; host names are not resolved here.
                    if (hostIp == null && !IPAddress.TryParse(host, out hostIp))
                        return false;
                    return MatchesNetwork(hostIp);
                default:
                    return false;
            }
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

        // A port or prefix length. The invariant culture, so that a rule means the same in every region: some
        // cultures have another plus sign (#1903).
        private static bool TryParseNumber(string text, out int number)
        {
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        }

        private static ProxyBypassRule ParseCidr(string cidr, int? port)
        {
            var slash = cidr.IndexOf('/');
            if (slash <= 0 || slash >= cidr.Length - 1 ||
                !IPAddress.TryParse(cidr.Substring(0, slash), out var network) ||
                !TryParseNumber(cidr.Substring(slash + 1), out var bits) ||
                bits < 0)
            {
                return new ProxyBypassRule(RuleKind.Never, port);
            }

            var mapped = network.AddressFamily == AddressFamily.InterNetworkV6 && network.IsIPv4MappedToIPv6
                ? network.MapToIPv4().GetAddressBytes()
                : null;
            return new ProxyBypassRule(
                RuleKind.Cidr, port, network: network.GetAddressBytes(), mappedNetwork: mapped, prefixBits: bits);
        }

        // Addresses of different families compare as IPv4 when the IPv6 one is IPv4-mapped.
        private bool MatchesNetwork(IPAddress address)
        {
            Span<byte> buffer = stackalloc byte[16];
            if (!address.TryWriteBytes(buffer, out var length))
                return false;

            ReadOnlySpan<byte> host = buffer.Slice(0, length);
            ReadOnlySpan<byte> network = _network;
            if (host.Length != network.Length)
            {
                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    if (!address.IsIPv4MappedToIPv6)
                        return false;
                    host = host.Slice(12); // ::ffff:a.b.c.d (RFC 4291 Section 2.5.5.2)
                }
                else
                {
                    if (_mappedNetwork == null)
                        return false;
                    network = _mappedNetwork;
                }
            }

            if (_prefixBits > host.Length * 8)
                return false;

            var fullBytes = _prefixBits / 8;
            if (!host.Slice(0, fullBytes).SequenceEqual(network.Slice(0, fullBytes)))
                return false;

            var remBits = _prefixBits % 8;
            if (remBits == 0)
                return true;

            int mask = 0xFF << (8 - remBits);
            return (host[fullBytes] & mask) == (network[fullBytes] & mask);
        }
    }

    /// <summary>
    /// A client's proxy configuration with everything that does not depend on the target decided once: the
    /// environment is read and its proxies are resolved when it is created (#551, #565). <see cref="UHttpClient"/>
    /// stores its one instance in every request under the internal
    /// <see cref="RequestMetadataKeys.ClientProxyPolicy"/> key, and the dispatch resolves it for the URI it sends
    /// (#832). It is the only carrier of the client's proxy: <see cref="UHttpClient"/> never writes a resolved
    /// <see cref="ProxySettings"/> under the public <see cref="RequestMetadataKeys.ProxySettings"/> key, so
    /// interceptors can neither read its credentials nor change the instance later requests use (#550).
    /// Its members are never reassigned, so threads and requests share it.
    /// </summary>
    internal sealed class ClientProxyPolicy
    {
        private readonly ProxySettings _configured;
        // Null when the configuration does not use the environment, which is then never read.
        private readonly ProxyEnvironmentSnapshot _environment;
        private readonly EnvironmentProxyResolution _https;
        private readonly EnvironmentProxyResolution _http;

        /// <summary>
        /// Reads the process environment when <paramref name="configured"/> (null: the defaults) uses it.
        /// <paramref name="configured"/> must already be valid.
        /// </summary>
        internal ClientProxyPolicy(ProxySettings configured)
        {
            _configured = configured;
            if (configured != null && (configured.Address != null || !configured.UseEnvironmentVariables))
                return;

            _environment = ProxyEnvironmentSnapshot.Capture();
            _https = EnvironmentProxyResolution.Create(_environment.Https, _environment, configured);
            _http = EnvironmentProxyResolution.Create(_environment.Http, _environment, configured);
        }

        /// <summary>
        /// The proxy for <paramref name="targetUri"/>, or null for a direct connection. Null with
        /// <paramref name="error"/> set when the environment names a proxy that cannot be used for it (an
        /// <see cref="UHttpErrorType.InvalidRequest"/> message that never contains the value), so the caller
        /// chooses where that fails (#551).
        /// </summary>
        internal ProxySettings Resolve(Uri targetUri, out string error)
        {
            error = null;

            if (_environment == null)
            {
                return _configured.Address == null || _configured.IsBypassed(targetUri) ? null : _configured;
            }

            var entry = _environment.Select(targetUri.Scheme, _configured?.AllowHttpProxyFallbackForHttps ?? false);
            if (entry == null || entry.Address == null)
                return null;

            if (_environment.BypassAll || _environment.ParsedBypassRules.Matches(targetUri))
                return null;

            var resolution = ReferenceEquals(entry, _environment.Https) ? _https : _http;
            error = resolution.Error;
            return resolution.Proxy;
        }
    }

    /// <summary>
    /// The settings one environment variable gives a client (<see cref="Proxy"/>), or why it cannot use them
    /// (<see cref="Error"/>). Both are null for a variable that is unset or not an absolute URI.
    /// </summary>
    internal readonly struct EnvironmentProxyResolution
    {
        private EnvironmentProxyResolution(ProxySettings proxy, string error)
        {
            Proxy = proxy;
            Error = error;
        }

        internal ProxySettings Proxy { get; }

        internal string Error { get; }

        internal static EnvironmentProxyResolution Create(
            EnvironmentProxy entry,
            ProxyEnvironmentSnapshot environment,
            ProxySettings configured)
        {
            if (entry == null || entry.Address == null)
                return default;

            if (!entry.IsHttp)
            {
                // Typed failure instead of the raw ArgumentException of Validate() (#173). The
                // value is not echoed: proxy URLs can carry user:password.
                return Unusable("The " + entry.Name + " environment variable names a proxy that is not http://; only http:// proxies are supported. " +
                    "Configure UHttpClientOptions.Proxy, or set ProxySettings.UseEnvironmentVariables = false to ignore the environment.");
            }

            // #552: user:password@ in the variable is the proxy's Basic credentials (RFC 7617 section 4),
            // sent in cleartext on the proxy leg. Use them only with the same consent as configured
            // credentials, otherwise fail with a typed error instead of a later unanswered 407; never
            // keep them in the address.
            var allowPlaintextProxyAuth = configured?.AllowPlaintextProxyAuth ?? false;
            NetworkCredential credentials = null;
            if (entry.HasUserInfo)
            {
                if (!allowPlaintextProxyAuth)
                {
                    return Unusable("The " + entry.Name + " environment variable carries proxy credentials (user:password@), which are sent to the proxy in cleartext. " +
                        "Set ProxySettings.AllowPlaintextProxyAuth = true in UHttpClientOptions.Proxy to use them, or remove them from the variable.");
                }

                if (!entry.CredentialsSendable)
                {
                    return Unusable("The " + entry.Name + " environment variable carries proxy credentials that Basic authentication cannot send " +
                        "(RFC 7617: the user name must not contain ':' and neither part may contain control characters). " +
                        "Fix the variable, or configure UHttpClientOptions.Proxy.Credentials instead.");
                }

                credentials = new NetworkCredential(entry.UserName, entry.Password);
            }

            var proxy = new ProxySettings
            {
                Address = entry.Address,
                Credentials = credentials,
                BypassList = environment.BypassRules,
                UseEnvironmentVariables = true,
                AllowHttpProxyFallbackForHttps = configured?.AllowHttpProxyFallbackForHttps ?? false,
                AllowPlaintextProxyAuth = allowPlaintextProxyAuth
            };
            return new EnvironmentProxyResolution(proxy, null);
        }

        private static EnvironmentProxyResolution Unusable(string error)
        {
            return new EnvironmentProxyResolution(null, error);
        }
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
        /// it is resolved for the URI of this dispatch (which a redirect hop changes), so <c>NO_PROXY</c>/<see cref="ProxySettings.BypassList"/> and
        /// the <c>HTTPS_PROXY</c>/<see cref="ProxySettings.AllowHttpProxyFallbackForHttps"/> rule apply
        /// to that URI.</item>
        /// </list>
        /// </summary>
        /// <exception cref="UHttpException"><see cref="UHttpErrorType.InvalidRequest"/>: the proxy
        /// address is not <c>http://</c> or carries user information, a <see cref="ProxySettings"/> set
        /// directly has credentials that Basic cannot send (#1659), or the client's environment proxy
        /// for this URI is unusable (#551: reported here, at the send, not by the request builder). The
        /// message never contains the address (it can carry user:password) or a credential.</exception>
        internal static ProxySettings ResolveForDispatch(UHttpRequest request)
        {
            var metadata = request?.MetadataView;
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
                // WithProxy validated the credentials of its private copy; a raw ProxySettings was never checked.
                return settingsObj is RequestProxyOverride requestOverride
                    ? ResolveRequestLevel(request.Uri, requestOverride.Settings, credentialsValidated: true)
                    : ResolveRequestLevel(request.Uri, settingsObj as ProxySettings, credentialsValidated: false);
            }

            if (metadata.TryGetValue(RequestMetadataKeys.ClientProxyPolicy, out var policyObj) &&
                policyObj is ClientProxyPolicy policy)
            {
                var resolved = policy.Resolve(request.Uri, out var error);
                if (error != null)
                    throw ProxyEnvironmentResolver.InvalidProxy(error);
                return resolved;
            }

            return null;
        }

        private static ProxySettings ResolveRequestLevel(Uri target, ProxySettings settings, bool credentialsValidated)
        {
            if (settings?.Address == null)
                return null;

            if (!string.Equals(settings.Address.Scheme, "http", StringComparison.OrdinalIgnoreCase))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The request's proxy address is not http://; only http:// proxies are supported."));
            }

            // #1382: a ProxySettings stored directly in the metadata skips Validate(); never keep or send
            // user:password@ from the address. Not echoed.
            if (!string.IsNullOrEmpty(settings.Address.UserInfo))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The request's proxy address carries user information (user:password@); " +
                    "set ProxySettings.Credentials and ProxySettings.AllowPlaintextProxyAuth = true instead."));
            }

            // #1659: the check of Validate(), so like there it does not depend on the bypass list or on
            // AllowPlaintextProxyAuth. Not echoed.
            if (!credentialsValidated && settings.Credentials != null &&
                !ProxyBasicCredentials.CanSend(settings.Credentials))
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.InvalidRequest,
                    "The request's proxy credentials cannot be sent with Basic authentication (RFC 7617 section 2: " +
                    "the user name must not contain ':' and neither part may contain control characters)."));
            }

            return settings.IsBypassed(target) ? null : settings;
        }
    }

    /// <summary>
    /// Decides which proxy, if any, applies to a target URI. Stateless and thread-safe; <see cref="Resolve"/>
    /// reads the process environment on every call (a <see cref="UHttpClient"/> reads it once, #551).
    /// </summary>
    public static class ProxyEnvironmentResolver
    {
        /// <summary>
        /// Resolves the proxy for <paramref name="targetUri"/>. <see cref="UHttpClient"/> applies the same
        /// rules to the environment it read once, when it created its first request (#551).
        /// <list type="number">
        /// <item>An explicit <see cref="ProxySettings.Address"/> wins and the environment is not read;
        /// <see cref="ProxySettings.BypassList"/> can still bypass it.</item>
        /// <item>Otherwise, when <see cref="ProxySettings.UseEnvironmentVariables"/> is <c>true</c> (also
        /// when <paramref name="configured"/> is <c>null</c>), <c>HTTPS_PROXY</c> (https targets) or
        /// <c>HTTP_PROXY</c> (http targets; https targets only with
        /// <see cref="ProxySettings.AllowHttpProxyFallbackForHttps"/>) is read, and <c>NO_PROXY</c>
        /// applies (a bare domain also matches its subdomains, and a lone <c>*</c> bypasses every host,
        /// see <see cref="ProxySettings.BypassList"/>). User information in the variable
        /// (<c>http://user:password@host:port</c>) becomes the returned
        /// <see cref="ProxySettings.Credentials"/> only when <paramref name="configured"/> sets
        /// <see cref="ProxySettings.AllowPlaintextProxyAuth"/> (the proxy leg is cleartext); it is removed
        /// from the returned <see cref="ProxySettings.Address"/> either way (#552).</item>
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
        /// can carry credentials. (<see cref="UHttpClient"/> reports these from the send, not from the
        /// request builder.)</exception>
        public static ProxySettings Resolve(Uri targetUri, ProxySettings configured)
        {
            if (targetUri == null)
                throw new ArgumentNullException(nameof(targetUri));

            configured?.Validate();

            var resolved = new ClientProxyPolicy(configured).Resolve(targetUri, out var error);
            if (error != null)
                throw InvalidProxy(error);
            return resolved;
        }

        internal static UHttpException InvalidProxy(string message)
        {
            return new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, message));
        }
    }

    /// <summary>
    /// <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c>/<c>NO_PROXY</c> as read at one moment, parsed once. Immutable, so a
    /// client shares one instance across threads and requests (#551).
    /// </summary>
    internal sealed class ProxyEnvironmentSnapshot
    {
        private ProxyEnvironmentSnapshot(
            EnvironmentProxy https,
            EnvironmentProxy http,
            IReadOnlyList<string> bypassRules,
            bool bypassAll)
        {
            Https = https;
            Http = http;
            BypassRules = bypassRules;
            ParsedBypassRules = ProxyBypassRuleSet.Parse(bypassRules);
            BypassAll = bypassAll;
        }

        /// <summary><c>HTTPS_PROXY</c>, or null when unset or blank.</summary>
        internal EnvironmentProxy Https { get; }

        /// <summary><c>HTTP_PROXY</c>, or null when unset or blank.</summary>
        internal EnvironmentProxy Http { get; }

        /// <summary><c>NO_PROXY</c> in <see cref="ProxySettings.BypassList"/> syntax (bare domains became
        /// <c>.domain</c> rules, #549).</summary>
        internal IReadOnlyList<string> BypassRules { get; }

        /// <summary><see cref="BypassRules"/>, parsed once.</summary>
        internal ProxyBypassRuleSet ParsedBypassRules { get; }

        /// <summary><c>NO_PROXY</c> has a lone <c>*</c> entry: no host uses the proxy (#549).</summary>
        internal bool BypassAll { get; }

        internal static ProxyEnvironmentSnapshot Capture()
        {
            var https = EnvironmentProxy.Parse(
                "HTTPS_PROXY",
                Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("https_proxy"));
            var http = EnvironmentProxy.Parse(
                "HTTP_PROXY",
                Environment.GetEnvironmentVariable("HTTP_PROXY") ?? Environment.GetEnvironmentVariable("http_proxy"));
            var noProxy = Environment.GetEnvironmentVariable("NO_PROXY")
                ?? Environment.GetEnvironmentVariable("no_proxy");
            var rules = ParseNoProxyRules(noProxy, out var bypassAll);
            return new ProxyEnvironmentSnapshot(https, http, rules, bypassAll);
        }

        /// <summary>The variable for a target scheme: <c>HTTPS_PROXY</c> for https (then <c>HTTP_PROXY</c>
        /// only with the fallback), <c>HTTP_PROXY</c> otherwise.</summary>
        internal EnvironmentProxy Select(string scheme, bool allowHttpFallbackForHttps)
        {
            if (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                if (Https != null)
                    return Https;
                if (!allowHttpFallbackForHttps)
                    return null;
            }

            return Http;
        }

        private static IReadOnlyList<string> ParseNoProxyRules(string noProxy, out bool bypassAll)
        {
            bypassAll = false;
            if (string.IsNullOrWhiteSpace(noProxy))
                return Array.Empty<string>();

            var tokens = noProxy.Split(',');
            var result = new List<string>(tokens.Length);
            for (int i = 0; i < tokens.Length; i++)
            {
                var trimmed = tokens[i]?.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                    continue;

                if (trimmed == "*")
                {
                    bypassAll = true;
                    continue;
                }

                result.Add(ToBypassListRule(trimmed));
            }

            return result.ToArray();
        }

        // #549, curl NO_PROXY semantics: a bare domain matches the domain and its subdomains, which is the
        // ".domain" rule of BypassList. Rules with their own syntax (".", "*.", CIDR, IPv6, brackets) and IP
        // literals are kept as written.
        private static string ToBypassListRule(string token)
        {
            if (token[0] == '.' || token[0] == '[' || token.IndexOf('/') >= 0 ||
                token.StartsWith("*.", StringComparison.Ordinal))
            {
                return token;
            }

            var colon = token.IndexOf(':');
            if (colon >= 0 && token.IndexOf(':', colon + 1) >= 0)
                return token; // a bare IPv6 literal

            var host = colon < 0 ? token : token.Substring(0, colon);
            if (host.Length == 0 || IPAddress.TryParse(host, out _))
                return token;

            return "." + token;
        }
    }

    /// <summary>One <c>HTTP_PROXY</c>/<c>HTTPS_PROXY</c> value, parsed once. Immutable.</summary>
    internal sealed class EnvironmentProxy
    {
        private EnvironmentProxy(string name)
        {
            Name = name;
        }

        /// <summary>The variable name used in error messages (never the value).</summary>
        internal string Name { get; }

        /// <summary>The proxy address without user information, or null when the value is not an
        /// absolute URI (then the target connects directly).</summary>
        internal Uri Address { get; private set; }

        internal bool IsHttp { get; private set; }

        internal bool HasUserInfo { get; private set; }

        internal bool CredentialsSendable { get; private set; }

        internal string UserName { get; private set; }

        internal string Password { get; private set; }

        internal static EnvironmentProxy Parse(string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var entry = new EnvironmentProxy(name);
            if (!Uri.TryCreate(value, UriKind.Absolute, out var proxyUri))
                return entry;

            entry.IsHttp = string.Equals(proxyUri.Scheme, "http", StringComparison.OrdinalIgnoreCase);
            if (entry.IsHttp && !string.IsNullOrEmpty(proxyUri.UserInfo))
            {
                entry.HasUserInfo = true;

                // Uri.UserInfo is percent-encoded (RFC 3986 section 3.2.1): split at the first ':' before
                // decoding, so an encoded ':' (%3A) can stay inside the password.
                var userInfo = proxyUri.UserInfo;
                var separator = userInfo.IndexOf(':');
                entry.UserName = Uri.UnescapeDataString(separator < 0 ? userInfo : userInfo.Substring(0, separator));
                entry.Password = Uri.UnescapeDataString(separator < 0 ? string.Empty : userInfo.Substring(separator + 1));
                entry.CredentialsSendable = ProxyBasicCredentials.CanSend(entry.UserName, entry.Password);
                proxyUri = new UriBuilder(proxyUri) { UserName = string.Empty, Password = string.Empty }.Uri;
            }

            entry.Address = proxyUri;
            return entry;
        }
    }

    /// <summary>RFC 7617 section 2 rules for Basic proxy credentials (#552, #1089).</summary>
    internal static class ProxyBasicCredentials
    {
        /// <summary>
        /// Whether Basic can send <paramref name="userName"/>/<paramref name="password"/>: the user-id must not
        /// contain <c>':'</c> (the colon separates it from the password), and neither part may contain a
        /// control character (U+0000-U+001F, U+007F). Null counts as empty.
        /// </summary>
        internal static bool CanSend(string userName, string password)
        {
            if (userName != null && userName.IndexOf(':') >= 0)
                return false;
            return !ContainsControlCharacter(userName) && !ContainsControlCharacter(password);
        }

        /// <summary>
        /// <see cref="CanSend(string, string)"/> for a credential the caller built. Mono and IL2CPP return
        /// <see cref="NetworkCredential.Password"/> only up to its first NUL, but the stored
        /// <see cref="NetworkCredential.SecurePassword"/> keeps its full length, so a different length means
        /// the password contains a NUL that the returned value hides (#1513).
        /// </summary>
        internal static bool CanSend(NetworkCredential credentials)
        {
            var password = credentials.Password;
            if (!CanSend(credentials.UserName, password))
                return false;

            using var stored = credentials.SecurePassword;
            return stored.Length == (password?.Length ?? 0);
        }

        private static bool ContainsControlCharacter(string value)
        {
            if (value == null)
                return false;

            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c < 0x20 || c == 0x7F)
                    return true;
            }

            return false;
        }
    }
}
