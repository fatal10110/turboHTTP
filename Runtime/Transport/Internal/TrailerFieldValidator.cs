#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// The trailer names TurboHTTP never sends (request side) and never keeps (response side,
    /// through <see cref="ResponseFieldValidator"/>, which owns the received-field verdicts).
    /// </summary>
    internal static class TrailerFieldValidator
    {
        internal static readonly HashSet<string> ProhibitedResponseTrailers =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Transfer-Encoding",
                "Content-Length",
                "Host",
                "Trailer",
                "Connection",
                "Keep-Alive",
                "Proxy-Connection",
                "Upgrade",
                "TE",
                "Content-Encoding",
                "Content-Type",
                "Content-Range",
                "Authorization",
                "Proxy-Authorization",
                "WWW-Authenticate",
                "Proxy-Authenticate",
                "Cache-Control",
                "Expect",
                "Max-Forwards",
                "Pragma",
                "Range",
                "If-Match",
                "If-None-Match",
                "If-Modified-Since",
                "If-Unmodified-Since",
                "If-Range",
                "Age",
                "Expires",
                "Date",
                "Location",
                "Content-Location",
                "Retry-After",
                "Vary"
            };

        // Requests currently use the same conservative forbidden set as responses so framing,
        // routing, authentication, and representation metadata never migrate into trailers on
        // either path. Narrowing this set later should happen as an explicit transport decision.
        internal static readonly HashSet<string> ProhibitedRequestTrailers =
            new HashSet<string>(ProhibitedResponseTrailers, StringComparer.OrdinalIgnoreCase);

        internal static bool IsProhibitedRequestTrailer(string name)
        {
            return ProhibitedRequestTrailers.Contains(name);
        }

        /// <summary>
        /// The declared request trailer names that are prohibited (and so neither announced in the
        /// Trailer header field nor sent), comma-joined, or null when there is none (#635).
        /// </summary>
        internal static string GetProhibitedRequestTrailers(IReadOnlyList<string> declaredNames)
        {
            if (declaredNames == null)
                return null;

            string omitted = null;
            for (int i = 0; i < declaredNames.Count; i++)
            {
                if (IsProhibitedRequestTrailer(declaredNames[i]))
                    omitted = omitted == null ? declaredNames[i] : omitted + ", " + declaredNames[i];
            }

            return omitted;
        }
    }
}
