#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Text;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// The trailer names TurboHTTP never sends (request side) and never keeps (response side,
    /// through <see cref="ResponseFieldValidator"/>, which owns the received-field verdicts).
    /// </summary>
    internal static class TrailerFieldValidator
    {
        // One set for both directions, so framing, routing, authentication and representation metadata
        // never migrate into trailers on either path. Narrowing one side later should happen as an explicit
        // transport decision. Private and never written after initialization, so concurrent reads are safe.
        private static readonly HashSet<string> s_prohibitedTrailers =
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

        /// <summary>
        /// True for a name that is never sent in, and never used from, a trailer section (RFC 9110
        /// Section 6.5.1), case-insensitive; false for null.
        /// </summary>
        internal static bool IsProhibitedTrailer(string name)
        {
            return name != null && s_prohibitedTrailers.Contains(name);
        }

        /// <summary>
        /// True for a request trailer that is not sent: a prohibited name, or one this request leaves out
        /// (<see cref="UHttpRequest.WithheldTrailerNames"/>, #1863; null is none).
        /// </summary>
        internal static bool IsOmittedRequestTrailer(string name, IReadOnlyList<string> withheldNames)
        {
            return IsProhibitedTrailer(name) || SensitiveHeaders.IsListed(withheldNames, name);
        }

        /// <summary>
        /// The Trailer header field value both protocols announce: the declared names, comma-joined, without
        /// the omitted ones (<see cref="IsOmittedRequestTrailer"/>), which are never sent (RFC 9110 Section
        /// 6.6.2, #635). Null when none remains, so no field is sent. Allocates only for two or more names.
        /// </summary>
        internal static string BuildTrailerHeaderValue(
            IReadOnlyList<string> declaredNames,
            IReadOnlyList<string> withheldNames = null) =>
            JoinNames(declaredNames, prohibited: false, withheldNames);

        /// <summary>
        /// The declared request trailer names that are prohibited (and so neither announced in the
        /// Trailer header field nor sent), comma-joined, or null when there is none (#635).
        /// </summary>
        internal static string GetProhibitedRequestTrailers(IReadOnlyList<string> declaredNames) =>
            JoinNames(declaredNames, prohibited: true, withheldNames: null);

        private static string JoinNames(
            IReadOnlyList<string> names,
            bool prohibited,
            IReadOnlyList<string> withheldNames)
        {
            if (names == null)
                return null;

            string single = null;
            StringBuilder builder = null;
            for (int i = 0; i < names.Count; i++)
            {
                var name = names[i];
                if (IsOmittedRequestTrailer(name, withheldNames) != prohibited)
                    continue;

                if (single == null)
                {
                    single = name;
                    continue;
                }

                builder ??= new StringBuilder(single);
                builder.Append(", ").Append(name);
            }

            return builder?.ToString() ?? single;
        }
    }
}
