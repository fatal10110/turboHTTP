using System;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The default sensitive request/response header names shared by Observability (logs, HTTP Monitor) and
    /// Testing (recordings), so both redact the same headers (#1066). A header is sensitive by default when
    /// its name is in <see cref="DefaultNames"/> or matches <see cref="MatchesPattern"/>; each module keeps
    /// its own opt-out. Field names are case-insensitive (RFC 9110 section 5.1).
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
