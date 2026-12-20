#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Observability
{
    /// <summary>
    /// Immutable redaction policy shared by <see cref="LoggingInterceptor"/>, <see cref="MonitorInterceptor"/>
    /// and the Editor HTTP Monitor. Redaction is on by default: values of sensitive headers, URL query
    /// values (names are kept; a query component without <c>=</c> is replaced whole) and URL user-info are
    /// replaced by <see cref="RedactedValue"/> and the URL fragment is dropped, including the URLs carried by <c>Location</c>, <c>Content-Location</c>, <c>Referer</c>, <c>Link</c> and <c>Refresh</c>.
    /// While a policy <see cref="IsEnabled"/>, the HTTP Monitor also replaces sensitive fields of captured
    /// JSON and <c>application/x-www-form-urlencoded</c> bodies and keeps a body it cannot parse only as
    /// <see cref="RedactedValue"/>.
    /// </summary>
    /// <remarks>
    /// Instances are immutable and safe to share across threads. Derive a custom policy with
    /// <see cref="WithSensitiveHeaders"/>, <see cref="WithoutSensitiveHeaders"/> and
    /// <see cref="WithQueryValueRedaction"/>; opt out entirely with <see cref="None"/>.
    /// </remarks>
    public sealed class RedactionPolicy
    {
        /// <summary>Placeholder that replaces a redacted value (<c>[REDACTED]</c>, shared by every module).</summary>
        public const string RedactedValue = RedactionDefaults.Placeholder;

        // Exact names (case-insensitive). With _matchPatterns, a name matching the default credential pattern
        // (SensitiveHeaders.MatchesPattern) is also sensitive unless it is in _excludedHeaders (#1066).
        private readonly HashSet<string> _sensitiveHeaders;
        private readonly HashSet<string> _excludedHeaders;
        private readonly bool _matchPatterns;

        /// <summary>
        /// Default header names treated as sensitive (case-insensitive). The default policy also treats as
        /// sensitive every header whose name contains <c>auth</c>, <c>token</c>, <c>secret</c>, <c>session</c>,
        /// <c>signature</c> or <c>password</c>, or ends in <c>-key</c> (for example <c>X-Authorization</c>,
        /// <c>X-Access-Token</c>, <c>PRIVATE-TOKEN</c>, <c>Ocp-Apim-Subscription-Key</c>).
        /// </summary>
        public static IReadOnlyList<string> DefaultSensitiveHeaderNames { get; } =
            new ReadOnlyCollection<string>((string[])SensitiveHeaders.DefaultNames.Clone());

        /// <summary>
        /// Default policy: <see cref="DefaultSensitiveHeaderNames"/>, the headers matching the default credential
        /// name pattern (see <see cref="DefaultSensitiveHeaderNames"/>) and URL query values are redacted.
        /// </summary>
        public static RedactionPolicy Default { get; } = new RedactionPolicy();

        /// <summary>
        /// Policy that redacts nothing. Use only for local debugging of non-sensitive traffic.
        /// </summary>
        public static RedactionPolicy None { get; } =
            new RedactionPolicy(Array.Empty<string>(), redactQueryValues: false);

        /// <summary>
        /// Creates a policy.
        /// </summary>
        /// <param name="sensitiveHeaderNames">
        /// Header names whose values are redacted (case-insensitive). <c>null</c> uses
        /// <see cref="DefaultSensitiveHeaderNames"/> plus the default credential name pattern; an explicit list
        /// redacts exactly those names.
        /// </param>
        /// <param name="redactQueryValues">
        /// When <c>true</c> (default), every URL query value and URL user-info is replaced by
        /// <see cref="RedactedValue"/> and the fragment is dropped; query parameter names are kept.
        /// </param>
        public RedactionPolicy(IEnumerable<string> sensitiveHeaderNames = null, bool redactQueryValues = true)
            : this(
                sensitiveHeaderNames ?? SensitiveHeaders.DefaultNames,
                matchPatterns: sensitiveHeaderNames == null,
                excludedHeaderNames: null,
                redactQueryValues)
        {
        }

        private RedactionPolicy(
            IEnumerable<string> sensitiveHeaderNames,
            bool matchPatterns,
            IEnumerable<string> excludedHeaderNames,
            bool redactQueryValues)
        {
            _sensitiveHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddTrimmed(_sensitiveHeaders, sensitiveHeaderNames);
            _excludedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (matchPatterns)
                AddTrimmed(_excludedHeaders, excludedHeaderNames);

            _matchPatterns = matchPatterns;
            RedactQueryValues = redactQueryValues;
        }

        /// <summary>
        /// Header names whose values are redacted by exact match. A policy derived from <see cref="Default"/>
        /// also redacts the names matching the default credential pattern (see
        /// <see cref="DefaultSensitiveHeaderNames"/>) unless <see cref="WithoutSensitiveHeaders"/> removed them.
        /// </summary>
        public IReadOnlyCollection<string> SensitiveHeaderNames => _sensitiveHeaders;

        /// <summary>Whether URL query values and URL user-info are redacted.</summary>
        public bool RedactQueryValues { get; }

        /// <summary>Whether this policy redacts anything at all.</summary>
        public bool IsEnabled => RedactQueryValues || _matchPatterns || _sensitiveHeaders.Count > 0;

        /// <summary>Returns a copy of this policy that also redacts <paramref name="headerNames"/>.</summary>
        public RedactionPolicy WithSensitiveHeaders(params string[] headerNames)
        {
            var names = new List<string>(_sensitiveHeaders);
            var excluded = new HashSet<string>(_excludedHeaders, StringComparer.OrdinalIgnoreCase);
            if (headerNames != null)
            {
                for (int i = 0; i < headerNames.Length; i++)
                {
                    if (headerNames[i] == null)
                        continue;

                    names.Add(headerNames[i]);
                    excluded.Remove(headerNames[i].Trim());
                }
            }

            return new RedactionPolicy(names, _matchPatterns, excluded, RedactQueryValues);
        }

        /// <summary>
        /// Returns a copy of this policy that no longer redacts <paramref name="headerNames"/>, whether they were
        /// listed by name or matched the default credential name pattern.
        /// </summary>
        public RedactionPolicy WithoutSensitiveHeaders(params string[] headerNames)
        {
            var names = new HashSet<string>(_sensitiveHeaders, StringComparer.OrdinalIgnoreCase);
            var excluded = new HashSet<string>(_excludedHeaders, StringComparer.OrdinalIgnoreCase);
            if (headerNames != null)
            {
                for (int i = 0; i < headerNames.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(headerNames[i]))
                        continue;

                    var name = headerNames[i].Trim();
                    names.Remove(name);
                    excluded.Add(name);
                }
            }

            return new RedactionPolicy(names, _matchPatterns, excluded, RedactQueryValues);
        }

        /// <summary>
        /// A copy of this policy that redacts at least the defaults: <see cref="DefaultSensitiveHeaderNames"/> and
        /// the default credential name pattern, with no opt-outs. The Editor export uses it so a capture policy
        /// cannot drop the defaults from an export.
        /// </summary>
        internal RedactionPolicy WithDefaultSensitiveHeaders()
        {
            var names = new List<string>(_sensitiveHeaders);
            names.AddRange(SensitiveHeaders.DefaultNames);
            return new RedactionPolicy(names, matchPatterns: true, excludedHeaderNames: null, RedactQueryValues);
        }

        /// <summary>Returns a copy of this policy with URL query-value redaction set to <paramref name="enabled"/>.</summary>
        public RedactionPolicy WithQueryValueRedaction(bool enabled)
        {
            return enabled == RedactQueryValues
                ? this
                : new RedactionPolicy(_sensitiveHeaders, _matchPatterns, _excludedHeaders, enabled);
        }

        /// <summary>Whether the value of <paramref name="headerName"/> is redacted (case-insensitive).</summary>
        public bool IsSensitiveHeader(string headerName)
        {
            if (string.IsNullOrEmpty(headerName))
                return false;

            var name = headerName.Trim();
            if (_sensitiveHeaders.Contains(name))
                return true;

            return _matchPatterns && !_excludedHeaders.Contains(name) && SensitiveHeaders.MatchesPattern(name);
        }

        private static void AddTrimmed(HashSet<string> target, IEnumerable<string> names)
        {
            if (names == null)
                return;

            foreach (var name in names)
            {
                if (!string.IsNullOrWhiteSpace(name))
                    target.Add(name.Trim());
            }
        }

        /// <summary>
        /// Returns <see cref="RedactedValue"/> when <paramref name="headerName"/> is sensitive. Otherwise,
        /// when <see cref="RedactQueryValues"/> is set, the URI parts of URL-valued headers have their
        /// query values and user-info redacted: the whole value of <c>Location</c>, <c>Content-Location</c>
        /// and <c>Referer</c> (RFC 9110 sections 10.2.2, 8.7, 10.1.3), every <c>&lt;...&gt;</c> target of
        /// <c>Link</c> (RFC 8288) and the <c>url=</c> part of <c>Refresh</c>. Any other value is returned
        /// unchanged.
        /// </summary>
        public string RedactHeaderValue(string headerName, string value)
        {
            return IsSensitiveHeader(headerName) ? RedactedValue : RedactUrlValuedHeader(headerName, value);
        }

        /// <summary>
        /// Returns the URL for display or storage with query values and user-info redacted and the fragment
        /// dropped (when <see cref="RedactQueryValues"/> is set). Returns <c>null</c> for a <c>null</c> URI.
        /// </summary>
        public string RedactUrl(Uri uri)
        {
            if (uri == null)
                return null;

            if (!RedactQueryValues)
                return uri.ToString();

            return RedactUrl(uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.OriginalString);
        }

        /// <summary>
        /// Returns <paramref name="url"/> with query values and user-info redacted (when
        /// <see cref="RedactQueryValues"/> is set). Query parameter names are kept; a query component without
        /// <c>=</c> (such as <c>?SIGNEDTOKEN</c>) is replaced whole, and the fragment is dropped: it is never sent
        /// (RFC 3986 section 3.5) and may carry a token such as <c>#access_token=</c>.
        /// </summary>
        public string RedactUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !RedactQueryValues)
                return url;

            return UrlRedaction.RedactUrl(url, null, RedactedValue);
        }

        /// <summary>
        /// URL-valued header redaction alone (no sensitive-name check): applied when
        /// <see cref="RedactQueryValues"/> is set.
        /// </summary>
        internal string RedactUrlValuedHeader(string headerName, string value)
        {
            return RedactQueryValues
                ? UrlRedaction.RedactUrlHeaderValue(headerName, value, null, RedactedValue)
                : value;
        }

        /// <summary>
        /// Free-text redaction for timeline values and error messages: every absolute URL in
        /// <paramref name="text"/> has its query values and user-info redacted (when
        /// <see cref="RedactQueryValues"/> is set).
        /// </summary>
        internal string RedactText(string text)
        {
            return RedactQueryValues ? UrlRedaction.RedactUrlsInText(text, RedactedValue) : text;
        }
    }
}
