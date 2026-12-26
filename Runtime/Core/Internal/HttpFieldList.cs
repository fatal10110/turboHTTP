using System;
using System.Collections.Generic;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// Allocation-free iterator over the members of a comma-separated field list (RFC 9110
    /// Section 5.6.1) formed by every field line of one name, in order (RFC 9110 Section 5.3
    /// combines them into one list). Each member has its optional whitespace (SP and HTAB only,
    /// <see cref="HttpFieldSyntax.TrimOws"/>, RFC 9110 Section 5.6.3) removed; empty members are
    /// skipped, as the list rule requires, and recorded in <see cref="SkippedEmptyMember"/> for the
    /// fields whose grammar is not a list. A comma inside a quoted-string (RFC 9110 Section 5.6.4)
    /// does not end a member. The one list scanner of the HTTP/1.1 parser, the CONNECT reply
    /// reader, the Expect handling, the WebSocket handshake and the decompression handler (#654).
    /// </summary>
    internal ref struct HttpFieldListTokenizer
    {
        private readonly IReadOnlyList<string> _lines;
        private int _nextLine;
        private ReadOnlySpan<char> _rest;
        private bool _inLine;
        private ReadOnlySpan<char> _current;
        private bool _skippedEmpty;

        /// <summary>Iterates the members of every value in <paramref name="lines"/> (null is no line).</summary>
        public HttpFieldListTokenizer(IReadOnlyList<string> lines)
        {
            _lines = lines;
            _nextLine = 0;
            _rest = default;
            _inLine = false;
            _current = default;
            _skippedEmpty = false;
        }

        /// <summary>
        /// Iterates the members of every value of one header, as <see cref="HttpHeaders.GetFieldValues"/>
        /// returns them (<c>default</c> is no line). The collection must not change meanwhile.
        /// </summary>
        public HttpFieldListTokenizer(HttpHeaders.FieldValues values)
        {
            values.Read(out var single, out _lines);
            _nextLine = 0;
            _rest = single.AsSpan();
            _inLine = single != null;
            _current = default;
            _skippedEmpty = false;
        }

        /// <summary>Iterates the members of one field value.</summary>
        public HttpFieldListTokenizer(ReadOnlySpan<char> value)
        {
            _lines = null;
            _nextLine = 0;
            _rest = value;
            _inLine = true;
            _current = default;
            _skippedEmpty = false;
        }

        /// <summary>The member <see cref="MoveNext"/> found: non-empty, OWS-trimmed.</summary>
        public ReadOnlySpan<char> Current => _current;

        /// <summary>
        /// True once <see cref="MoveNext"/> skipped an empty member (<c>"a,,b"</c>, <c>"a,"</c>, or a
        /// blank field line).
        /// </summary>
        public bool SkippedEmptyMember => _skippedEmpty;

        /// <summary>Advances to the next non-empty member; false at the end of the last line.</summary>
        public bool MoveNext()
        {
            while (true)
            {
                if (!_inLine)
                {
                    if (_lines == null || _nextLine >= _lines.Count)
                    {
                        _current = default;
                        return false;
                    }

                    _rest = (_lines[_nextLine++] ?? string.Empty).AsSpan();
                    _inLine = true;
                }

                ReadOnlySpan<char> member;
                int end = IndexOfDelimiter(_rest);
                if (end < 0)
                {
                    member = _rest;
                    _rest = default;
                    _inLine = false;
                }
                else
                {
                    member = _rest.Slice(0, end);
                    _rest = _rest.Slice(end + 1);
                }

                member = HttpFieldSyntax.TrimOws(member);
                if (!member.IsEmpty)
                {
                    _current = member;
                    return true;
                }

                _skippedEmpty = true;
            }
        }

        // The first comma outside a quoted-string; a quoted-pair ("\" + octet) never closes one.
        // A quote that never closes is not a quoted-string: the first comma after it ends the
        // member, so malformed input cannot hide later members (a "close" option, for example).
        private static int IndexOfDelimiter(ReadOnlySpan<char> value)
        {
            if (value.IndexOf('"') < 0)
                return value.IndexOf(',');

            bool quoted = false;
            int commaInQuote = -1;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (quoted)
                {
                    if (c == '\\')
                    {
                        i++;
                    }
                    else if (c == '"')
                    {
                        quoted = false;
                        commaInQuote = -1;
                    }
                    else if (c == ',' && commaInQuote < 0)
                    {
                        commaInQuote = i;
                    }
                }
                else if (c == '"')
                {
                    quoted = true;
                }
                else if (c == ',')
                {
                    return i;
                }
            }

            return quoted ? commaInQuote : -1;
        }
    }

    /// <summary>Outcome of <see cref="HttpFieldList.ParseContentLength(IReadOnlyList{string}, out long)"/>.</summary>
    internal enum ContentLengthParseResult
    {
        /// <summary>No Content-Length field line.</summary>
        Absent,

        /// <summary>One length: a single value, or several identical ones.</summary>
        Valid,

        /// <summary>A value that is not a decimal length, or a field without a value.</summary>
        Invalid,

        /// <summary>Valid lengths that differ.</summary>
        Conflicting
    }

    /// <summary>
    /// Field-list questions answered with <see cref="HttpFieldListTokenizer"/>, so every caller reads
    /// a list the same way: every field line, OWS-only trimming, empty members ignored (#654).
    /// </summary>
    internal static class HttpFieldList
    {
        /// <summary>
        /// True when a member of any line equals <paramref name="token"/>, ASCII case-insensitively
        /// (connection options, expectations, upgrade protocols and codings are case-insensitive:
        /// RFC 9110 Sections 7.6.1, 7.8, 10.1.1, RFC 9112 Section 7).
        /// </summary>
        internal static bool ContainsToken(IReadOnlyList<string> lines, string token)
        {
            return ContainsToken(new HttpFieldListTokenizer(lines), token);
        }

        /// <summary>The <see cref="ContainsToken(IReadOnlyList{string}, string)"/> rule for one header's values.</summary>
        internal static bool ContainsToken(HttpHeaders.FieldValues values, string token)
        {
            return ContainsToken(new HttpFieldListTokenizer(values), token);
        }

        /// <summary>The <see cref="ContainsToken(IReadOnlyList{string}, string)"/> rule for one field value.</summary>
        internal static bool ContainsToken(string value, string token)
        {
            return ContainsToken(new HttpFieldListTokenizer(value.AsSpan()), token);
        }

        private static bool ContainsToken(HttpFieldListTokenizer tokenizer, string token)
        {
            if (string.IsNullOrEmpty(token))
                return false;

            while (tokenizer.MoveNext())
            {
                if (tokenizer.Current.Equals(token.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>True when the list has at least one non-empty member.</summary>
        internal static bool HasMembers(IReadOnlyList<string> lines)
        {
            var tokenizer = new HttpFieldListTokenizer(lines);
            return tokenizer.MoveNext();
        }

        /// <summary>
        /// True when the last member of the combined list equals <paramref name="token"/>,
        /// ASCII case-insensitively: for Transfer-Encoding, whether the final coding is
        /// <c>chunked</c> (RFC 9112 Section 6.3 rule 4).
        /// </summary>
        internal static bool LastMemberIs(IReadOnlyList<string> lines, string token)
        {
            var tokenizer = new HttpFieldListTokenizer(lines);
            ReadOnlySpan<char> last = default;
            bool any = false;
            while (tokenizer.MoveNext())
            {
                last = tokenizer.Current;
                any = true;
            }

            return any && last.Equals(token.AsSpan(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The one Content-Length rule of HTTP/1.1 and HTTP/2 responses, the CONNECT reply reader and the
        /// WebSocket handshake error body (#1376): every member of every field line is a decimal
        /// length (<c>1*DIGIT</c>, RFC 9110 Section 8.6) that fits in <see cref="long"/>, and they are
        /// all equal (a list of identical values is one length, RFC 9110 Section 8.6; different
        /// values are an unrecoverable framing error, RFC 9112 Section 6.3 rule 5). An empty member
        /// or a field line without a value is <see cref="ContentLengthParseResult.Invalid"/>: the
        /// field is not a list, so the list rule's tolerance of empty members does not apply.
        /// </summary>
        internal static ContentLengthParseResult ParseContentLength(IReadOnlyList<string> lines, out long length)
        {
            if (lines == null || lines.Count == 0)
            {
                length = -1;
                return ContentLengthParseResult.Absent;
            }

            return ParseContentLength(new HttpFieldListTokenizer(lines), out length);
        }

        /// <summary>The <see cref="ParseContentLength(IReadOnlyList{string}, out long)"/> rule for one header's values.</summary>
        internal static ContentLengthParseResult ParseContentLength(HttpHeaders.FieldValues values, out long length)
        {
            if (values.Count == 0)
            {
                length = -1;
                return ContentLengthParseResult.Absent;
            }

            return ParseContentLength(new HttpFieldListTokenizer(values), out length);
        }

        // At least one field line.
        private static ContentLengthParseResult ParseContentLength(HttpFieldListTokenizer tokenizer, out long length)
        {
            length = -1;
            bool conflicting = false;
            while (tokenizer.MoveNext())
            {
                if (!TryParseDecimal(tokenizer.Current, out var parsed))
                {
                    length = -1;
                    return ContentLengthParseResult.Invalid;
                }

                if (length >= 0 && parsed != length)
                    conflicting = true;
                length = parsed;
            }

            if (length < 0 || tokenizer.SkippedEmptyMember)
            {
                length = -1;
                return ContentLengthParseResult.Invalid;
            }

            if (conflicting)
            {
                length = -1;
                return ContentLengthParseResult.Conflicting;
            }

            return ContentLengthParseResult.Valid;
        }

        private static bool TryParseDecimal(ReadOnlySpan<char> value, out long result)
        {
            result = 0;
            if (value.IsEmpty)
                return false;

            for (int i = 0; i < value.Length; i++)
            {
                int digit = value[i] - '0';
                if (digit < 0 || digit > 9)
                    return false;
                if (result > (long.MaxValue - digit) / 10)
                    return false;
                result = (result * 10) + digit;
            }

            return true;
        }
    }
}
