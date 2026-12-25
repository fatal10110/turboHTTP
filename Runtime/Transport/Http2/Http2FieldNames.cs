#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Request field names in the lower case HTTP/2 requires (RFC 9113 Section 8.2). Common names come from a
    /// table of shared strings, so their usual spelling allocates nothing (#685). The table never changes after
    /// its creation: names a caller makes up cannot grow it, and connections read it without a lock.
    /// </summary>
    internal static class Http2FieldNames
    {
        private static readonly string[] s_names =
        {
            "accept", "accept-charset", "accept-encoding", "accept-language", "api-key", "authorization",
            "baggage", "cache-control", "content-disposition", "content-encoding", "content-language",
            "content-location", "content-md5", "content-range", "content-type", "cookie", "date", "device-id",
            "digest", "dnt", "expect", "forwarded", "from", "idempotency-key", "if-match", "if-modified-since",
            "if-none-match", "if-range", "if-unmodified-since", "last-modified", "max-forwards", "origin",
            "pragma", "prefer", "priority", "proxy-authorization", "range", "referer", "request-id", "sentry-trace",
            "traceparent", "tracestate", "trailer", "user-agent", "via", "x-amz-content-sha256", "x-amz-date",
            "x-amz-security-token", "x-api-key", "x-api-version", "x-app-version", "x-auth-token", "x-client-id",
            "x-client-version", "x-correlation-id", "x-csrf-token", "x-device-id", "x-forwarded-for",
            "x-forwarded-host", "x-forwarded-proto", "x-http-method-override", "x-idempotency-key", "x-platform",
            "x-request-id", "x-requested-with", "x-session-id", "x-signature", "x-timestamp", "x-trace-id",
            "x-unity-version", "x-user-id", "x-xsrf-token",
        };

        // Indexed by name length.
        private static readonly string[][] s_byLength = CreateTable();

        /// <summary>
        /// <paramref name="name"/> with A-Z in lower case: the same instance when it has none, a shared string
        /// for a common name in any casing, else a new string. Empty for null.
        /// </summary>
        internal static string ToLower(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            if (AsciiLower.IsFolded(name))
                return name;

            if (name.Length < s_byLength.Length)
            {
                foreach (var candidate in s_byLength[name.Length])
                {
                    if (Matches(name, candidate))
                        return candidate;
                }
            }

            return AsciiLower.Fold(name);
        }

        private static bool Matches(string name, string candidate)
        {
            for (int i = 0; i < name.Length; i++)
            {
                if (AsciiLower.Fold(name[i]) != candidate[i])
                    return false;
            }

            return true;
        }

        private static string[][] CreateTable()
        {
            int maxLength = 0;
            foreach (var name in s_names)
                maxLength = Math.Max(maxLength, name.Length);

            var table = new string[maxLength + 1][];
            for (int length = 0; length < table.Length; length++)
                table[length] = Array.FindAll(s_names, name => name.Length == length);

            return table;
        }
    }
}
