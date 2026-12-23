#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// Shared strings for common response field names, so a received header or trailer allocates only its
    /// value (#657). The match is exact, casing included: callers see the name as the peer sent it, and a
    /// spelling that is not listed gets a new string. The table never changes after its creation.
    /// </summary>
    internal static class Http11FieldNames
    {
        // Each is matched as written and in lowercase, the two spellings servers and proxies send.
        private static readonly string[] s_names =
        {
            "Accept-Ranges", "Access-Control-Allow-Credentials", "Access-Control-Allow-Headers",
            "Access-Control-Allow-Methods", "Access-Control-Allow-Origin", "Access-Control-Expose-Headers",
            "Access-Control-Max-Age", "Age", "Allow", "Alt-Svc", "Cache-Control", "Connection",
            "Content-Disposition", "Content-Encoding", "Content-Language", "Content-Length", "Content-Location",
            "Content-Range", "Content-Security-Policy", "Content-Type", "Date", "ETag", "Etag", "Expires",
            "Keep-Alive", "Last-Modified", "Link", "Location", "Pragma", "Proxy-Authenticate", "Referrer-Policy",
            "Retry-After", "Server", "Server-Timing", "Set-Cookie", "Strict-Transport-Security", "Trailer",
            "Transfer-Encoding", "Upgrade", "Vary", "Via", "WWW-Authenticate", "X-Cache",
            "X-Content-Type-Options", "X-Frame-Options", "X-Powered-By", "X-Request-Id", "X-XSS-Protection",
        };

        // Indexed by name length.
        private static readonly string[][] s_byLength = CreateTable();

        /// <summary>The field name in the given Latin-1 bytes: a shared string when it is a common one.</summary>
        internal static string GetString(byte[] source, int offset, int length)
        {
            if (length < s_byLength.Length)
            {
                var name = new ReadOnlySpan<byte>(source, offset, length);
                foreach (var candidate in s_byLength[length])
                {
                    if (Matches(name, candidate))
                        return candidate;
                }
            }

            return EncodingHelper.Latin1.GetString(source, offset, length);
        }

        private static bool Matches(ReadOnlySpan<byte> name, string candidate)
        {
            for (int i = 0; i < name.Length; i++)
            {
                if (name[i] != candidate[i])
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
                table[length] = Array.Empty<string>();

            foreach (var name in s_names)
            {
                Append(ref table[name.Length], name);
                Append(ref table[name.Length], name.ToLowerInvariant());
            }

            return table;
        }

        private static void Append(ref string[] names, string name)
        {
            if (Array.IndexOf(names, name) >= 0)
                return;

            Array.Resize(ref names, names.Length + 1);
            names[names.Length - 1] = name;
        }
    }
}
