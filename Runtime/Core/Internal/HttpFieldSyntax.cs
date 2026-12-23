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

        /// <summary><see cref="TrimOws"/> for the received octets.</summary>
        internal static ReadOnlySpan<byte> TrimOwsOctets(ReadOnlySpan<byte> value)
        {
            int start = SkipOws(value, 0);
            int end = value.Length;
            while (end > start && IsOws((char)value[end - 1]))
                end--;

            return value.Slice(start, end - start);
        }

        /// <summary>
        /// Longest chunk-size line, CRLF excluded, that the HTTP/1.1 body readers accept; a caller of
        /// <see cref="TryParseChunkSizeLine"/> applies it to the line it reads.
        /// </summary>
        internal const int MaxChunkSizeLineLength = 256;

        /// <summary>
        /// Parses one chunk-size line without its CRLF (RFC 9112 Section 7.1, 7.1.1):
        /// <c>chunk-size [ chunk-ext ]</c> with <c>chunk-size = 1*HEXDIG</c> and
        /// <c>chunk-ext = *( BWS ";" BWS chunk-ext-name [ BWS "=" BWS chunk-ext-val ] )</c>, where a
        /// name is a token and a value a token or quoted-string. Anything else fails: leading or
        /// trailing whitespace, whitespace without a following ';', any CR, LF or other control
        /// character outside a quoted-string's HTAB, a malformed extension, or a size that overflows
        /// <see cref="long"/>. Extensions are checked, then ignored. Allocation-free.
        /// </summary>
        internal static bool TryParseChunkSizeLine(ReadOnlySpan<byte> line, out long chunkSize)
        {
            chunkSize = 0;
            int i = 0;
            long size = 0;
            while (i < line.Length)
            {
                int digit = HexValue(line[i]);
                if (digit < 0)
                    break;

                if (size > ((long.MaxValue - digit) / 16))
                    return false;

                size = (size * 16) + digit;
                i++;
            }

            if (i == 0)
                return false;

            while (i < line.Length)
            {
                i = SkipOws(line, i);
                if (i >= line.Length || line[i] != (byte)';')
                    return false;

                i = SkipOws(line, i + 1);
                int nameStart = i;
                while (i < line.Length && IsTokenChar((char)line[i]))
                    i++;
                if (i == nameStart)
                    return false;

                int afterName = SkipOws(line, i);
                if (afterName >= line.Length || line[afterName] != (byte)'=')
                    continue;

                i = SkipOws(line, afterName + 1);
                if (i < line.Length && line[i] == (byte)'"')
                {
                    i = SkipQuotedString(line, i);
                    if (i < 0)
                        return false;
                }
                else
                {
                    int valueStart = i;
                    while (i < line.Length && IsTokenChar((char)line[i]))
                        i++;
                    if (i == valueStart)
                        return false;
                }
            }

            chunkSize = size;
            return true;
        }

        private static int HexValue(byte b)
        {
            if (b >= (byte)'0' && b <= (byte)'9')
                return b - '0';
            if (b >= (byte)'a' && b <= (byte)'f')
                return b - 'a' + 10;
            if (b >= (byte)'A' && b <= (byte)'F')
                return b - 'A' + 10;
            return -1;
        }

        private static int SkipOws(ReadOnlySpan<byte> line, int i)
        {
            while (i < line.Length && (line[i] == (byte)' ' || line[i] == (byte)'\t'))
                i++;
            return i;
        }

        /// <summary>
        /// Skips the quoted-string (RFC 9110 Section 5.6.4) that opens at <paramref name="i"/> and
        /// returns the index after its closing DQUOTE, or -1 when it is malformed or unterminated.
        /// </summary>
        private static int SkipQuotedString(ReadOnlySpan<byte> line, int i)
        {
            i++;
            while (i < line.Length)
            {
                byte b = line[i];
                if (b == (byte)'"')
                    return i + 1;

                if (b == (byte)'\\')
                {
                    // quoted-pair = "\" ( HTAB / SP / VCHAR / obs-text )
                    if (i + 1 >= line.Length || !IsQuotedPairOctet(line[i + 1]))
                        return -1;
                    i += 2;
                    continue;
                }

                // qdtext = HTAB / SP / %x21 / %x23-5B / %x5D-7E / obs-text
                if (!IsQuotedPairOctet(b))
                    return -1;
                i++;
            }

            return -1;
        }

        private static bool IsQuotedPairOctet(byte b) => b == (byte)'\t' || (b >= 0x20 && b != 0x7F);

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
            if (!TrySplitFieldLineCore(line, ':', ' ', '\t', trailer,
                    out int nameLength, out int valueStart, out int valueLength, out error))
            {
                name = null;
                value = null;
                return false;
            }

            name = line.Slice(0, nameLength).ToString();
            value = line.Slice(valueStart, valueLength).ToString();
            return true;
        }

        /// <summary>
        /// <see cref="TrySplitFieldLine"/> for the received octets: the name is the first <paramref name="nameLength"/> of them
        /// and the value, its OWS removed, the <paramref name="valueLength"/> from <paramref name="valueStart"/>.
        /// Allocation-free unless it fails.
        /// </summary>
        internal static bool TrySplitFieldLineOctets(
            ReadOnlySpan<byte> line,
            bool trailer,
            out int nameLength,
            out int valueStart,
            out int valueLength,
            out string error) =>
            TrySplitFieldLineCore(line, (byte)':', (byte)' ', (byte)'\t', trailer,
                out nameLength, out valueStart, out valueLength, out error);

        // One grammar for decoded text and octets. T is byte or char.
        private static bool TrySplitFieldLineCore<T>(
            ReadOnlySpan<T> line,
            T colon,
            T sp,
            T htab,
            bool trailer,
            out int nameLength,
            out int valueStart,
            out int valueLength,
            out string error)
            where T : struct, IEquatable<T>
        {
            nameLength = 0;
            valueStart = 0;
            valueLength = 0;
            string kind = trailer ? "trailer" : "header";
            if (line.Length > 0 && (line[0].Equals(sp) || line[0].Equals(htab)))
            {
                error = $"Obsolete line folding (obs-fold) in response {kind}s is not supported";
                return false;
            }

            int colonIndex = line.IndexOf(colon);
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

            if (line[colonIndex - 1].Equals(sp) || line[colonIndex - 1].Equals(htab))
            {
                error = $"Whitespace between response {kind} field name and colon";
                return false;
            }

            int start = colonIndex + 1;
            while (start < line.Length && (line[start].Equals(sp) || line[start].Equals(htab)))
                start++;

            int end = line.Length;
            while (end > start && (line[end - 1].Equals(sp) || line[end - 1].Equals(htab)))
                end--;

            nameLength = colonIndex;
            valueStart = start;
            valueLength = end - start;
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
