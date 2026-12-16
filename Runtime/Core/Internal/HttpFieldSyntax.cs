using System;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Field-syntax primitives for HTTP/1.1 fields received from the peer and for request
    /// field-list tokens, shared so every caller trims and validates the same way. It lives in
    /// Core so the transport's HTTP/1.1 parser and the WebSocket opening handshake (which may
    /// reference only Core) apply one rule (#1153).
    /// <list type="bullet">
    /// <item>Optional whitespace is SP and HTAB only (RFC 9110 Section 5.6.3, RFC 9112 Section 5).
    /// Never <see cref="char.IsWhiteSpace(char)"/>: on Latin-1 decoded text it also matches
    /// obs-text 0x85/0xA0, which belongs to a field value (RFC 9110 Section 5.5), and VT/FF/CR,
    /// which are not whitespace on the wire.</item>
    /// <item>A field value may hold VCHAR, obs-text, SP and HTAB. NUL, CR, LF, the other C0
    /// controls and DEL are invalid (RFC 9110 Section 5.5, RFC 9112 Section 2.2).</item>
    /// <item>A field name is an RFC 9110 Section 5.1 token.</item>
    /// </list>
    /// </summary>
    internal static class HttpFieldSyntax
    {
        /// <summary>True for SP or HTAB, the only optional-whitespace characters.</summary>
        internal static bool IsOws(char c) => c == ' ' || c == '\t';

        /// <summary>True for an RFC 9110 Section 5.6.2 tchar.</summary>
        internal static bool IsTokenChar(char c)
        {
            if ((c >= '0' && c <= '9') ||
                (c >= 'A' && c <= 'Z') ||
                (c >= 'a' && c <= 'z'))
            {
                return true;
            }

            switch (c)
            {
                case '!':
                case '#':
                case '$':
                case '%':
                case '&':
                case '\'':
                case '*':
                case '+':
                case '-':
                case '.':
                case '^':
                case '_':
                case '`':
                case '|':
                case '~':
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Removes leading and trailing SP/HTAB, nothing else.</summary>
        internal static ReadOnlySpan<char> TrimOws(ReadOnlySpan<char> value)
        {
            int start = 0;
            while (start < value.Length && IsOws(value[start]))
                start++;

            int end = value.Length - 1;
            while (end >= start && IsOws(value[end]))
                end--;

            return end >= start
                ? value.Slice(start, end - start + 1)
                : ReadOnlySpan<char>.Empty;
        }

        /// <summary>
        /// Returns the index of the first character a field value may not contain (a control
        /// character other than HTAB, DEL, or anything above U+00FF), or -1 when every character
        /// is allowed.
        /// </summary>
        internal static int IndexOfInvalidFieldValueChar(ReadOnlySpan<char> value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if ((c < 0x20 && c != '\t') || c == 0x7F || c > 0xFF)
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// Splits one received field line (RFC 9112 Sections 5 and 7.1.2; header and trailer
        /// sections share the grammar) and rejects its framing faults: obs-fold or a
        /// whitespace-led line (Section 5.2, Section 2.2), a missing colon, an empty name, and
        /// whitespace between name and colon (Section 5.1). The value has its OWS removed. Name and
        /// value rules are <see cref="GetFieldNameRejectReason"/> and
        /// <see cref="GetFieldValueRejectReason"/>. <paramref name="error"/> never echoes the line.
        /// </summary>
        internal static bool TrySplitFieldLine(
            ReadOnlySpan<char> line,
            bool trailer,
            out string name,
            out string value,
            out string error)
        {
            name = null;
            value = null;
            string kind = trailer ? "trailer" : "header";
            if (line.Length > 0 && IsOws(line[0]))
            {
                error = $"Obsolete line folding (obs-fold) in response {kind}s is not supported";
                return false;
            }

            int colonIndex = line.IndexOf(':');
            if (colonIndex < 0)
            {
                error = $"Response {kind} line has no ':' separator";
                return false;
            }

            if (colonIndex == 0)
            {
                error = $"Response {kind} field name is empty";
                return false;
            }

            var nameSpan = line.Slice(0, colonIndex);
            if (IsOws(nameSpan[nameSpan.Length - 1]))
            {
                error = $"Whitespace between response {kind} field name and colon";
                return false;
            }

            name = nameSpan.ToString();
            value = TrimOws(line.Slice(colonIndex + 1)).ToString();
            error = null;
            return true;
        }

        /// <summary>
        /// Returns why <paramref name="name"/> is not a valid received field name (empty, or not
        /// an RFC 9110 Section 5.1 token; with <paramref name="rejectUppercase"/>, as HTTP/2
        /// requires, any uppercase letter), or null when it is valid.
        /// </summary>
        internal static string GetFieldNameRejectReason(string name, bool rejectUppercase)
        {
            if (string.IsNullOrEmpty(name))
                return "field name is empty";

            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!IsTokenChar(c))
                    return "field name is not a valid token";
                if (rejectUppercase && c >= 'A' && c <= 'Z')
                    return "field name contains an uppercase character";
            }

            return null;
        }

        /// <summary>
        /// Returns why <paramref name="value"/> is not a valid received field value (an invalid
        /// character, or leading/trailing SP/HTAB), or null when it is valid. The reason may name
        /// the field (<paramref name="name"/> must be a validated token) but never the value.
        /// </summary>
        internal static string GetFieldValueRejectReason(string name, string value)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            var span = value.AsSpan();
            int invalid = IndexOfInvalidFieldValueChar(span);
            if (invalid >= 0)
                return $"value of field '{name}' contains invalid character 0x{(int)span[invalid]:X2}";

            if (IsOws(span[0]) || IsOws(span[span.Length - 1]))
                return "value of field '" + name + "' has leading or trailing whitespace";

            return null;
        }

        /// <summary>
        /// Throws <see cref="ArgumentException"/> when <paramref name="name"/> and
        /// <paramref name="value"/> may not be sent as a request header field (#573). The name must
        /// be an RFC 9110 Section 5.1 token, so names such as "X Y", "Foo:" and the pseudo-header
        /// form ":path" are rejected. The value must be an RFC 9110 Section 5.5 field value: no NUL,
        /// CR, LF, other C0 control or DEL (HTAB is allowed), nothing above U+00FF (field octets are
        /// Latin-1 on both wires) and no leading or trailing SP/HTAB. A null value counts as empty.
        /// These are the rules the transport's last-line check applies before any byte is written,
        /// so a field accepted here is not rejected there. Messages never echo the value, and
        /// name the field only once it is a valid token. Allocation-free unless it throws.
        /// Shared by the request header API and the WebSocket opening handshake (#1151).
        /// </summary>
        internal static void ValidateRequestField(string name, string value)
        {
            ValidateRequestFieldName(name);
            ValidateRequestFieldValue(name, value);
        }

        /// <summary>
        /// The name half of <see cref="ValidateRequestField"/>: throws
        /// <see cref="ArgumentException"/> unless <paramref name="name"/> is a non-empty RFC 9110
        /// token. The message gives the offending character code and index, never the name.
        /// </summary>
        internal static void ValidateRequestFieldName(string name)
        {
            if (string.IsNullOrEmpty(name))
                throw new ArgumentException("Header name cannot be null or empty.", nameof(name));

            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!IsTokenChar(c))
                {
                    throw new ArgumentException(
                        $"Header name contains an invalid character (U+{(int)c:X4} at index {i}); " +
                        "field names must be RFC 9110 tokens.",
                        nameof(name));
                }
            }
        }

        /// <summary>
        /// The value half of <see cref="ValidateRequestField"/>: throws
        /// <see cref="ArgumentException"/> when <paramref name="value"/> is not a valid field value.
        /// <paramref name="name"/> must already be a validated token; the message names it and the
        /// offending character code, never the value.
        /// </summary>
        internal static void ValidateRequestFieldValue(string name, string value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            var span = value.AsSpan();
            int invalid = IndexOfInvalidFieldValueChar(span);
            if (invalid >= 0)
            {
                throw new ArgumentException(
                    $"Header value for '{name}' contains an invalid character (U+{(int)span[invalid]:X4} " +
                    $"at index {invalid}); control characters other than HTAB, DEL and characters above " +
                    "U+00FF are not allowed (RFC 9110 Section 5.5).",
                    nameof(value));
            }

            if (IsOws(span[0]) || IsOws(span[span.Length - 1]))
            {
                throw new ArgumentException(
                    $"Header value for '{name}' has leading or trailing whitespace, " +
                    "which is not part of a field value (RFC 9110 Section 5.5).",
                    nameof(value));
            }
        }
    }
}
