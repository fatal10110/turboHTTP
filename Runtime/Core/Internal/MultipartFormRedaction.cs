using System;
using System.Collections.Generic;
using System.Text;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Redacts sensitive fields of a <c>multipart/form-data</c> body (RFC 7578) for the modules that keep
    /// bodies: the HTTP Monitor capture and export (Observability) and recordings (Testing) (#1368). A part
    /// is sensitive when the <c>name</c> (or RFC 2231 <c>name*</c>) parameter of its Content-Disposition
    /// (RFC 7578 section 4.2) matches the caller's predicate; its content is replaced by the placeholder and
    /// every other byte (preamble, delimiters, part headers, other parts, epilogue) is kept.
    /// </summary>
    /// <remarks>
    /// Parsing follows RFC 2046 section 5.1.1 (the boundary from the Content-Type parameter, delimiters at the
    /// start of a line, CRLF or a bare LF before them, transport padding after them) and is bounded: at most
    /// <see cref="MaxParts"/> parts, <see cref="MaxPartHeaderBytes"/> header bytes per part and a boundary of
    /// 1 to <see cref="MaxBoundaryLength"/> characters. Anything it cannot parse within those bounds (no or
    /// an invalid boundary, a missing close delimiter, a part without exactly one Content-Disposition naming
    /// it, invalid UTF-8 in part headers) is reported as <see cref="Outcome.Unparseable"/>, and callers keep
    /// only the placeholder. Pure functions, safe on any thread.
    /// </remarks>
    internal static class MultipartFormRedaction
    {
        /// <summary>Longest boundary accepted (RFC 2046 section 5.1.1: 1 to 70 characters).</summary>
        internal const int MaxBoundaryLength = 70;

        /// <summary>Most parts parsed; a body with more is unparseable (fails closed).</summary>
        internal const int MaxParts = 1024;

        /// <summary>Largest header block of one part, its terminating empty line included.</summary>
        internal const int MaxPartHeaderBytes = 16 * 1024;

        private const string MediaType = "multipart/form-data";

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>Result of <see cref="Redact"/>.</summary>
        internal enum Outcome
        {
            /// <summary>Parsed; no part is sensitive. The body is kept as it is.</summary>
            Unchanged,

            /// <summary>Parsed; at least one sensitive part's content was replaced.</summary>
            Redacted,

            /// <summary>Not parseable within the bounds; keep only the placeholder.</summary>
            Unparseable
        }

        /// <summary>Whether <paramref name="mediaType"/> (without parameters) is <c>multipart/form-data</c>.</summary>
        internal static bool IsFormDataMediaType(string mediaType)
        {
            return mediaType != null && mediaType.Trim().Equals(MediaType, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Redacts the sensitive parts of <paramref name="body"/>. <paramref name="contentType"/> is the
        /// message's Content-Type value (one media type with its <c>boundary</c> parameter);
        /// <paramref name="isSensitiveName"/> receives each part name (as sent, and percent-decoded when it
        /// differs). On <see cref="Outcome.Redacted"/>, <paramref name="redacted"/> holds the new body.
        /// </summary>
        internal static Outcome Redact(
            ReadOnlySpan<byte> body,
            string contentType,
            Func<string, bool> isSensitiveName,
            string placeholder,
            out byte[] redacted)
        {
            redacted = null;
            if (isSensitiveName == null || !TryGetBoundary(contentType, out var boundary))
                return Outcome.Unparseable;

            // "--" boundary, ASCII (bchars).
            var dashBoundary = new byte[boundary.Length + 2];
            dashBoundary[0] = (byte)'-';
            dashBoundary[1] = (byte)'-';
            for (int i = 0; i < boundary.Length; i++)
                dashBoundary[i + 2] = (byte)boundary[i];

            // Preamble: everything before the first delimiter line is kept and not interpreted.
            var cursor = FindDelimiter(body, dashBoundary, 0);
            if (cursor < 0)
                return Outcome.Unparseable;

            List<PartRange> sensitive = null;
            var parts = 0;
            while (true)
            {
                var after = cursor + dashBoundary.Length;
                if (after + 1 < body.Length && body[after] == (byte)'-' && body[after + 1] == (byte)'-')
                    break; // close delimiter; the epilogue is kept as it is

                // Transport padding (LWSP), then the line break that ends the delimiter line.
                var p = after;
                while (p < body.Length && (body[p] == (byte)' ' || body[p] == (byte)'\t'))
                    p++;
                if (p < body.Length && body[p] == (byte)'\r')
                    p++;
                if (p >= body.Length || body[p] != (byte)'\n')
                    return Outcome.Unparseable;

                if (++parts > MaxParts)
                    return Outcome.Unparseable;

                var partStart = p + 1;
                var next = FindDelimiter(body, dashBoundary, partStart);
                if (next < 0)
                    return Outcome.Unparseable; // no close delimiter: truncated or not multipart

                // The line break before a delimiter belongs to the delimiter (RFC 2046 section 5.1.1).
                var partEnd = next - 1;
                if (partEnd > partStart && body[partEnd - 1] == (byte)'\r')
                    partEnd--;
                if (partEnd < partStart)
                    return Outcome.Unparseable; // a delimiter right after a delimiter line: no headers

                if (!TryReadPartName(body.Slice(partStart, partEnd - partStart), isSensitiveName, out var contentOffset,
                        out var isSensitive))
                {
                    return Outcome.Unparseable;
                }

                var contentStart = partStart + contentOffset;
                if (isSensitive && contentStart < partEnd)
                {
                    sensitive ??= new List<PartRange>();
                    sensitive.Add(new PartRange(contentStart, partEnd));
                }

                cursor = next;
            }

            if (sensitive == null)
                return Outcome.Unchanged;

            redacted = Replace(body, sensitive, Encoding.UTF8.GetBytes(placeholder ?? string.Empty));
            return Outcome.Redacted;
        }

        // Index of the next "--boundary" at the start of a line (position 0 or right after LF), or -1.
        private static int FindDelimiter(ReadOnlySpan<byte> body, byte[] dashBoundary, int from)
        {
            while (from <= body.Length - dashBoundary.Length)
            {
                var index = body.Slice(from).IndexOf(dashBoundary);
                if (index < 0)
                    return -1;

                var candidate = from + index;
                if (candidate == 0 || body[candidate - 1] == (byte)'\n')
                    return candidate;

                from = candidate + 1;
            }

            return -1;
        }

        // Reads the part's header block (up to the empty line) and decides from its Content-Disposition name
        // whether the part is sensitive. contentOffset is where the part content starts within the part.
        private static bool TryReadPartName(
            ReadOnlySpan<byte> part,
            Func<string, bool> isSensitiveName,
            out int contentOffset,
            out bool isSensitive)
        {
            contentOffset = 0;
            isSensitive = false;

            var headers = new List<string>();
            // The field being read; obs-fold continuation lines are appended in place, so a header block
            // of many short fold lines costs linear time and memory, not a string copy per line.
            var field = new StringBuilder();
            var position = 0;
            var terminated = false;
            while (position < part.Length)
            {
                var limit = Math.Min(part.Length, MaxPartHeaderBytes) - position;
                var lineFeed = limit > 0 ? part.Slice(position, limit).IndexOf((byte)'\n') : -1;
                if (lineFeed < 0)
                {
                    // An unterminated header line, or a header block over the bound.
                    return false;
                }

                var lineLength = lineFeed;
                if (lineLength > 0 && part[position + lineLength - 1] == (byte)'\r')
                    lineLength--;
                var line = part.Slice(position, lineLength);
                position += lineFeed + 1;

                if (line.IsEmpty)
                {
                    terminated = true;
                    break;
                }

                string text;
                try
                {
                    text = StrictUtf8.GetString(line);
                }
                catch (ArgumentException)
                {
                    return false;
                }

                if (text[0] == ' ' || text[0] == '\t')
                {
                    // obs-fold (RFC 5322 section 2.2.3 unfolding): continues the previous field.
                    if (field.Length == 0)
                        return false;
                    field.Append(' ').Append(text.Trim());
                    continue;
                }

                if (text.IndexOf(':') <= 0)
                    return false;

                if (field.Length > 0)
                    headers.Add(field.ToString());
                field.Clear().Append(text);
            }

            if (field.Length > 0)
                headers.Add(field.ToString());

            // A header block that runs into the delimiter's line break (no empty line) has empty content.
            if (!terminated && position != part.Length)
                return false;

            contentOffset = position;

            string disposition = null;
            for (int i = 0; i < headers.Count; i++)
            {
                var header = headers[i];
                var colon = header.IndexOf(':');
                if (!header.Substring(0, colon).Trim().Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (disposition != null)
                    return false; // two dispositions: ambiguous
                disposition = header.Substring(colon + 1).Trim();
            }

            if (disposition == null)
                return false;

            var semicolon = disposition.IndexOf(';');
            var dispositionType = (semicolon >= 0 ? disposition.Substring(0, semicolon) : disposition).Trim();
            if (!dispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase) || semicolon < 0)
                return false;

            var parameters = new List<KeyValuePair<string, string>>();
            if (!TryParseParameters(disposition, semicolon + 1, parameters))
                return false;

            var named = false;
            for (int i = 0; i < parameters.Count; i++)
            {
                var parameter = parameters[i];
                string name;
                if (parameter.Key.Equals("name", StringComparison.OrdinalIgnoreCase))
                    name = parameter.Value;
                else if (parameter.Key.Equals("name*", StringComparison.OrdinalIgnoreCase))
                    name = DecodeExtendedValue(parameter.Value);
                else
                    continue;

                named = true;
                if (IsSensitive(name, isSensitiveName))
                    isSensitive = true;
            }

            return named;
        }

        private static bool IsSensitive(string name, Func<string, bool> isSensitiveName)
        {
            if (isSensitiveName(name))
                return true;

            // RFC 7578 section 2 allows percent-encoding in field names.
            if (name.IndexOf('%') < 0)
                return false;

            var decoded = Uri.UnescapeDataString(name);
            return !string.Equals(decoded, name, StringComparison.Ordinal) && isSensitiveName(decoded);
        }

        // RFC 2231 / RFC 8187 ext-value: charset "'" [ language ] "'" value-chars (percent-encoded).
        private static string DecodeExtendedValue(string value)
        {
            var first = value.IndexOf('\'');
            var second = first >= 0 ? value.IndexOf('\'', first + 1) : -1;
            var encoded = second >= 0 ? value.Substring(second + 1) : value;
            return Uri.UnescapeDataString(encoded);
        }

        private static bool TryGetBoundary(string contentType, out string boundary)
        {
            boundary = null;
            if (string.IsNullOrEmpty(contentType))
                return false;

            var semicolon = contentType.IndexOf(';');
            if (semicolon < 0 || !IsFormDataMediaType(contentType.Substring(0, semicolon)))
                return false;

            var parameters = new List<KeyValuePair<string, string>>();
            if (!TryParseParameters(contentType, semicolon + 1, parameters))
                return false;

            for (int i = 0; i < parameters.Count; i++)
            {
                if (!parameters[i].Key.Equals("boundary", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (boundary != null)
                    return false; // two boundaries: ambiguous
                boundary = parameters[i].Value;
            }

            return IsValidBoundary(boundary);
        }

        // RFC 2046 section 5.1.1: 1*69bchars bcharsnospace.
        private static bool IsValidBoundary(string boundary)
        {
            if (string.IsNullOrEmpty(boundary) || boundary.Length > MaxBoundaryLength ||
                boundary[boundary.Length - 1] == ' ')
            {
                return false;
            }

            for (int i = 0; i < boundary.Length; i++)
            {
                var c = boundary[i];
                var valid = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                            c == '\'' || c == '(' || c == ')' || c == '+' || c == '_' || c == ',' ||
                            c == '-' || c == '.' || c == '/' || c == ':' || c == '=' || c == '?' || c == ' ';
                if (!valid)
                    return false;
            }

            return true;
        }

        // RFC 9110 section 5.6.6: *( OWS ";" OWS [ name "=" ( token / quoted-string ) ] ), starting after the
        // value's first ';'. Returns false for an unterminated quoted-string or text after one.
        private static bool TryParseParameters(string value, int start, List<KeyValuePair<string, string>> result)
        {
            var i = start;
            while (i < value.Length)
            {
                var c = value[i];
                if (c == ';' || c == ' ' || c == '\t')
                {
                    i++;
                    continue;
                }

                var nameStart = i;
                while (i < value.Length && value[i] != '=' && value[i] != ';')
                    i++;
                var name = value.Substring(nameStart, i - nameStart).Trim();
                if (i >= value.Length || value[i] == ';')
                {
                    if (name.Length > 0)
                        result.Add(new KeyValuePair<string, string>(name, string.Empty));
                    continue;
                }

                i++; // '='
                while (i < value.Length && (value[i] == ' ' || value[i] == '\t'))
                    i++;

                string parameterValue;
                if (i < value.Length && value[i] == '"')
                {
                    var builder = new StringBuilder();
                    i++;
                    var closed = false;
                    while (i < value.Length)
                    {
                        var q = value[i++];
                        if (q == '"')
                        {
                            closed = true;
                            break;
                        }

                        if (q == '\\' && i < value.Length)
                            q = value[i++]; // quoted-pair
                        builder.Append(q);
                    }

                    if (!closed)
                        return false;

                    while (i < value.Length && (value[i] == ' ' || value[i] == '\t'))
                        i++;
                    if (i < value.Length && value[i] != ';')
                        return false;

                    parameterValue = builder.ToString();
                }
                else
                {
                    var valueStart = i;
                    while (i < value.Length && value[i] != ';')
                        i++;
                    parameterValue = value.Substring(valueStart, i - valueStart).Trim();
                }

                result.Add(new KeyValuePair<string, string>(name, parameterValue));
            }

            return true;
        }

        private static byte[] Replace(ReadOnlySpan<byte> body, List<PartRange> ranges, byte[] placeholder)
        {
            var length = body.Length;
            for (int i = 0; i < ranges.Count; i++)
                length += placeholder.Length - (ranges[i].End - ranges[i].Start);

            var output = new byte[length];
            var source = 0;
            var target = 0;
            for (int i = 0; i < ranges.Count; i++)
            {
                var keep = body.Slice(source, ranges[i].Start - source);
                keep.CopyTo(output.AsSpan(target));
                target += keep.Length;
                placeholder.CopyTo(output, target);
                target += placeholder.Length;
                source = ranges[i].End;
            }

            body.Slice(source).CopyTo(output.AsSpan(target));
            return output;
        }

        private readonly struct PartRange
        {
            public readonly int Start;
            public readonly int End;

            public PartRange(int start, int end)
            {
                Start = start;
                End = end;
            }
        }
    }
}
