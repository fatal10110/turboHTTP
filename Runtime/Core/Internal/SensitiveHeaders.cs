using System;
using System.Collections.Generic;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The header names every module treats as credential-bearing (#800, #1066). Observability (logs, HTTP
    /// Monitor), Testing (recordings) and the proxy connector redact a header whose name is in
    /// <see cref="DefaultNames"/> or matches <see cref="MatchesPattern"/>, with each module's own opt-out;
    /// Cache checks Vary against <see cref="DefaultNames"/>; the redirect and default-headers interceptors keep
    /// <see cref="OriginBoundNames"/> on their origin. Field names are case-insensitive (RFC 9110 section 5.1).
    /// </summary>
    internal static class SensitiveHeaders
    {
        /// <summary>Exact default names. Callers that expose the list copy it; never mutate it.</summary>
        internal static readonly string[] DefaultNames =
        {
            "Authorization",
            "Proxy-Authorization",
            "WWW-Authenticate",
            "Proxy-Authenticate",
            "Cookie",
            "Set-Cookie",
            "X-Api-Key",
            "Api-Key",
            "X-Auth-Token",
            "X-Amz-Security-Token",
            "X-Goog-Api-Key",
            "X-CSRF-Token",
            "X-XSRF-Token"
        };

        /// <summary>
        /// The request credentials that always stay with their origin: a redirect to another origin drops them
        /// (RFC 9110 section 15.4). A deliberate subset of <see cref="DefaultNames"/>: a custom key such as
        /// <c>X-Api-Key</c> stays on the hop unless the caller lists it under
        /// <see cref="RequestMetadataKeys.CrossOriginStrippedHeaders"/>. Never mutate it.
        /// </summary>
        internal static readonly string[] OriginBoundNames =
        {
            "Authorization",
            "Proxy-Authorization",
            "Cookie"
        };

        // A header whose name contains one of these (case-insensitive) is treated as credential-bearing:
        // X-Authorization, X-Access-Token, X-Session-Token, PRIVATE-TOKEN, X-EntityToken, X-SecretKey, ...
        private static readonly string[] NameFragments =
        {
            "auth",
            "token",
            "secret",
            "session",
            "signature",
            "password"
        };

        private const string KeySuffix = "-key";

        /// <summary>Whether <paramref name="name"/> is in <see cref="DefaultNames"/> (exact, case-insensitive). Allocation-free.</summary>
        internal static bool IsDefaultName(string name) => Contains(DefaultNames, name);

        /// <summary>Whether <paramref name="name"/> is in <see cref="OriginBoundNames"/> (exact, case-insensitive). Allocation-free.</summary>
        internal static bool IsOriginBound(string name) => Contains(OriginBoundNames, name);

        /// <summary>Whether <paramref name="names"/> (null is empty) has <paramref name="name"/> (exact, case-insensitive). Allocation-free.</summary>
        internal static bool IsListed(IReadOnlyList<string> names, string name)
        {
            if (names == null)
                return false;

            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool Contains(string[] names, string name)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Whether <paramref name="name"/> (already trimmed) matches the default credential pattern: it contains
        /// auth, token, secret, session, signature or password, or ends in <c>-key</c> (case-insensitive).
        /// Allocation-free.
        /// </summary>
        internal static bool MatchesPattern(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            if (name.EndsWith(KeySuffix, StringComparison.OrdinalIgnoreCase))
                return true;

            for (int i = 0; i < NameFragments.Length; i++)
            {
                if (name.IndexOf(NameFragments[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }
    }
}
