using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace TurboHTTP.Testing
{
    public sealed partial class RecordReplayTransport
    {
        /// <summary>
        /// Replaces the values of sensitive fields in a JSON body, working on its UTF-8 bytes (#1791): beside the body
        /// it holds only the redacted array, allocated once at its exact size.
        /// </summary>
        /// <remarks>
        /// The match key of a recording is computed from these bytes, so they are the ones TurboHTTP.JSON's document
        /// model gives when it parses the body and writes the changed tree: the accepted grammar and limits are
        /// JsonReader's, the compact output is JsonWriter's, a repeated name keeps its last value at the place of the
        /// first (RFC 8259 section 4 leaves that open), and invalid UTF-8 becomes U+FFFD as the runtime decodes it.
        /// RecordReplayRedactionParityTests compares the two. An instance serves one body on one thread.
        /// </remarks>
        private sealed class JsonBodyRedactor
        {
            // JsonReader's nesting limit, and LiteJson's input limit for a body that is not larger itself. Its limit
            // on the number of values is never below the body's length, so no body reaches it.
            private const int MaxDepth = 64;
            private const int MinInputLimit = 16 * 1024 * 1024;

            // An integer of that many digits fits a long, so its text is already the text a long gives.
            private const int MaxVerbatimDigits = 18;

            // No number without an exponent reaches double.MaxValue (309 digits) with fewer characters.
            private const int AlwaysInRangeChars = 300;

            // Characters of one escape (a surrogate pair at most) or of four bytes that are not ASCII.
            private const int MaxUnitChars = 4;

            private const int StackChars = 128;

            // In _supersededBy: the member is written at the place of an earlier one with the same name.
            private const int WrittenEarlier = -1;

            private readonly RedactionSnapshot _policy;
            private readonly byte[] _placeholder;
            private readonly byte[] _body;
            private readonly int _start;
            private readonly int _end;
            private int _position;

            private int _depth;
            private long _decodedBytes;
            private int[] _names; // where the names of the open objects start, innermost object last
            private int _nameCount;
            private Dictionary<int, int> _supersededBy; // first of repeated names -> last one; the others -> WrittenEarlier

            private byte[] _output; // null while the length is measured
            private int _length;
            private bool _changed;

            private JsonBodyRedactor(ReadOnlyMemory<byte> body, RedactionSnapshot policy, byte[] placeholder)
            {
                if (!MemoryMarshal.TryGetArray(body, out var segment))
                    segment = new ArraySegment<byte>(body.ToArray());

                _body = segment.Array;
                _start = segment.Offset;
                _end = segment.Offset + segment.Count;
                _policy = policy;
                _placeholder = placeholder;
            }

            /// <summary>
            /// Returns <c>false</c> when <paramref name="body"/> is not a JSON text within the limits; otherwise
            /// <paramref name="redacted"/> is the new body, or <c>null</c> when no field is sensitive, the replaced
            /// ones of a repeated name included.
            /// </summary>
            /// <param name="body">The body.</param>
            /// <param name="policy">Decides which names are sensitive.</param>
            /// <param name="placeholder">The JSON string that replaces a sensitive value, quotes included.</param>
            /// <param name="redacted">The redacted body.</param>
            internal static bool TryRedact(
                ReadOnlyMemory<byte> body,
                RedactionSnapshot policy,
                byte[] placeholder,
                out byte[] redacted)
            {
                redacted = null;
                var redactor = new JsonBodyRedactor(body, policy, placeholder);
                if (!redactor.Validate())
                    return false;

                redactor.Write();
                if (!redactor._changed && !redactor.HasReplacedSensitiveMember())
                    return true;

                var output = new byte[redactor._length];
                redactor._output = output;
                redactor.Write();
                redacted = output;
                return true;
            }

            // Reads the whole text once: everything below relies on it being valid.
            private bool Validate()
            {
                _names = ArrayPool<int>.Shared.Rent(64);
                try
                {
                    _decodedBytes = _end - _start;
                    MoveToStart();
                    SkipWhitespace();
                    if (!ValidateValue())
                        return false;

                    SkipWhitespace();
                    return _position == _end && _decodedBytes <= Math.Max(_end - _start, MinInputLimit);
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(_names);
                    _names = null;
                }
            }

            private void Write()
            {
                _length = 0;
                MoveToStart();
                SkipWhitespace();
                WriteValue();
            }

            // Whether a member that a later one of the same name replaces is, or holds, a sensitive field: keeping the
            // received bytes would keep its value (#1845). Only after a Write that found no sensitive field: then
            // every sensitive name of the text is in such a member, and one pass over all names finds it.
            private bool HasReplacedSensitiveMember()
            {
                if (_supersededBy == null)
                    return false;

                MoveToStart();
                while (_position < _end)
                {
                    if (_body[_position] != '"')
                    {
                        _position++;
                        continue;
                    }

                    int text = _position;
                    SkipValue();
                    SkipWhitespace();
                    if (Peek() == ':' && IsSensitiveName(text))
                        return true;
                }

                return false;
            }

            // RFC 8259 section 8.1: one leading byte-order mark is ignored.
            private void MoveToStart()
            {
                _position = _start;
                if (_end - _start >= 3 && _body[_start] == 0xEF && _body[_start + 1] == 0xBB && _body[_start + 2] == 0xBF)
                    _position += 3;
            }

            private bool ValidateValue()
            {
                switch (Peek())
                {
                    case '{':
                        return ValidateObject();
                    case '[':
                        return ValidateArray();
                    case '"':
                        return ValidateString();
                    case 't':
                        return ValidateLiteral("true");
                    case 'f':
                        return ValidateLiteral("false");
                    case 'n':
                        return ValidateLiteral("null");
                    default:
                        return ValidateNumber();
                }
            }

            private bool ValidateObject()
            {
                if (++_depth > MaxDepth)
                    return false;

                int firstName = _nameCount;
                _position++;
                SkipWhitespace();
                if (Peek() != '}')
                {
                    while (true)
                    {
                        AddName(_position);
                        if (!ValidateString())
                            return false;

                        SkipWhitespace();
                        if (Peek() != ':')
                            return false;

                        _position++;
                        SkipWhitespace();
                        if (!ValidateValue())
                            return false;

                        SkipWhitespace();
                        if (Peek() == '}')
                            break;
                        if (Peek() != ',')
                            return false;

                        _position++;
                        SkipWhitespace();
                    }
                }

                _position++;
                _depth--;
                FindRepeatedNames(firstName);
                _nameCount = firstName;
                return true;
            }

            private bool ValidateArray()
            {
                if (++_depth > MaxDepth)
                    return false;

                _position++;
                SkipWhitespace();
                if (Peek() != ']')
                {
                    while (true)
                    {
                        if (!ValidateValue())
                            return false;

                        SkipWhitespace();
                        if (Peek() == ']')
                            break;
                        if (Peek() != ',')
                            return false;

                        _position++;
                        SkipWhitespace();
                    }
                }

                _position++;
                _depth--;
                return true;
            }

            private bool ValidateLiteral(string literal)
            {
                if (_end - _position < literal.Length)
                    return false;

                for (int i = 0; i < literal.Length; i++)
                {
                    if (_body[_position + i] != literal[i])
                        return false;
                }

                _position += literal.Length;
                return true;
            }

            private bool ValidateString()
            {
                if (Peek() != '"')
                    return false;

                _position++;
                while (_position < _end)
                {
                    byte b = _body[_position];
                    if (b == '"')
                    {
                        _position++;
                        return true;
                    }

                    if (b < 0x20)
                        return false;

                    if (b == '\\')
                    {
                        if (!ValidateEscape())
                            return false;
                    }
                    else if (b < 0x80)
                    {
                        _position++;
                    }
                    else
                    {
                        int length = Utf8SequenceLength(_position);
                        if (length > 0)
                            _position += length;
                        else
                            CountReplacedBytes();
                    }
                }

                return false;
            }

            // The parser's limit is on the decoded text, where a bad byte can take the three of U+FFFD.
            private void CountReplacedBytes()
            {
                Span<char> unit = stackalloc char[MaxUnitChars];
                int start = _position;
                int chars = ReadUnit(unit);
                _decodedBytes += Utf8.GetByteCount(unit.Slice(0, chars)) - (_position - start);
            }

            private bool ValidateEscape()
            {
                if (_end - _position < 2)
                    return false;

                byte escaped = _body[_position + 1];
                if (escaped != 'u')
                {
                    _position += 2;
                    return escaped == '"' || escaped == '\\' || escaped == '/' || escaped == 'b' || escaped == 'f' ||
                           escaped == 'n' || escaped == 'r' || escaped == 't';
                }

                int unit = HexEscapeAt(_position);
                _position += 6;
                if (unit < 0 || (unit >= 0xDC00 && unit <= 0xDFFF))
                    return false;
                if (unit < 0xD800 || unit > 0xDBFF)
                    return true;

                int low = HexEscapeAt(_position);
                _position += 6;
                return low >= 0xDC00 && low <= 0xDFFF;
            }

            // The code unit of the \uXXXX at index, or -1.
            private int HexEscapeAt(int index)
            {
                if (_end - index < 6 || _body[index] != '\\' || _body[index + 1] != 'u')
                    return -1;

                int unit = 0;
                for (int i = index + 2; i < index + 6; i++)
                {
                    int digit = HexValue(_body[i]);
                    if (digit < 0)
                        return -1;
                    unit = (unit << 4) | digit;
                }

                return unit;
            }

            // RFC 8259 section 6: number = [ minus ] int [ frac ] [ exp ]; int = zero / ( digit1-9 *DIGIT )
            private bool ValidateNumber()
            {
                int start = _position;
                if (Peek() == '-')
                    _position++;

                bool leadingZero = Peek() == '0';
                int digits = SkipDigits();
                if (digits == 0 || (leadingZero && digits > 1))
                    return false;

                if (Peek() == '.')
                {
                    _position++;
                    if (SkipDigits() == 0)
                        return false;
                }

                bool hasExponent = Peek() == 'e' || Peek() == 'E';
                if (hasExponent)
                {
                    _position++;
                    if (Peek() == '+' || Peek() == '-')
                        _position++;
                    if (SkipDigits() == 0)
                        return false;
                }

                if (!hasExponent && _position - start <= AlwaysInRangeChars)
                    return true;

                Span<char> text = stackalloc char[32];
                return TryFormatNumber(start, _position, text, out _);
            }

            private int SkipDigits()
            {
                int start = _position;
                while (_position < _end && _body[_position] >= '0' && _body[_position] <= '9')
                    _position++;
                return _position - start;
            }

            private void AddName(int position)
            {
                if (_nameCount == _names.Length)
                {
                    var larger = ArrayPool<int>.Shared.Rent(_names.Length * 2);
                    Array.Copy(_names, larger, _nameCount);
                    ArrayPool<int>.Shared.Return(_names);
                    _names = larger;
                }

                _names[_nameCount++] = position;
            }

            // Sorts the names of one object, equal ones in body order. Heapsort: in place, and no choice of names
            // makes it quadratic.
            private void FindRepeatedNames(int first)
            {
                int count = _nameCount - first;
                for (int root = count / 2 - 1; root >= 0; root--)
                    SiftDown(first, root, count);
                for (int last = count - 1; last > 0; last--)
                {
                    (_names[first], _names[first + last]) = (_names[first + last], _names[first]);
                    SiftDown(first, 0, last);
                }

                for (int i = first; i < _nameCount - 1; i++)
                {
                    int group = i;
                    while (i < _nameCount - 1 && CompareNames(_names[i], _names[i + 1]) == 0)
                        i++;
                    if (i == group)
                        continue;

                    _supersededBy ??= new Dictionary<int, int>();
                    _supersededBy.Add(_names[group], _names[i]);
                    for (int later = group + 1; later <= i; later++)
                        _supersededBy.Add(_names[later], WrittenEarlier);
                }
            }

            private void SiftDown(int first, int root, int count)
            {
                while (true)
                {
                    int child = 2 * root + 1;
                    if (child >= count)
                        return;
                    if (child + 1 < count && ComesBefore(_names[first + child], _names[first + child + 1]))
                        child++;
                    if (!ComesBefore(_names[first + root], _names[first + child]))
                        return;

                    (_names[first + root], _names[first + child]) = (_names[first + child], _names[first + root]);
                    root = child;
                }
            }

            private bool ComesBefore(int left, int right)
            {
                int order = CompareNames(left, right);
                return order != 0 ? order < 0 : left < right;
            }

            // Ordinal order of the decoded names of the strings that start at the two positions.
            private int CompareNames(int left, int right)
            {
                Span<char> leftUnit = stackalloc char[MaxUnitChars];
                Span<char> rightUnit = stackalloc char[MaxUnitChars];
                int leftCount = 0, leftAt = 0, rightCount = 0, rightAt = 0;
                left++;
                right++;
                while (true)
                {
                    if (leftAt == leftCount)
                    {
                        leftCount = ReadUnit(ref left, leftUnit);
                        leftAt = 0;
                    }

                    if (rightAt == rightCount)
                    {
                        rightCount = ReadUnit(ref right, rightUnit);
                        rightAt = 0;
                    }

                    if (leftCount == 0 || rightCount == 0)
                        return leftCount - rightCount;

                    int order = leftUnit[leftAt++] - rightUnit[rightAt++];
                    if (order != 0)
                        return order;
                }
            }

            private int ReadUnit(Span<char> unit) => ReadUnit(ref _position, unit);

            // Decodes the next characters of a string: one byte, one escape (a surrogate pair whole), or up to four
            // bytes that are not ASCII. Returns their number, 0 at the closing quote.
            private int ReadUnit(ref int position, Span<char> unit)
            {
                byte b = _body[position];
                if (b == '"')
                    return 0;

                if (b >= 0x80)
                {
                    // A sequence has at most three continuation bytes and never takes in another lead byte, so the
                    // runtime decodes these bytes as it would inside the whole text.
                    int start = position++;
                    while (position < _end && position - start < 4 && (_body[position] & 0xC0) == 0x80)
                        position++;
                    return Utf8.GetChars(_body.AsSpan(start, position - start), unit);
                }

                if (b != '\\')
                {
                    unit[0] = (char)b;
                    position++;
                    return 1;
                }

                byte escaped = _body[position + 1];
                if (escaped != 'u')
                {
                    unit[0] = escaped switch
                    {
                        (byte)'b' => '\b',
                        (byte)'f' => '\f',
                        (byte)'n' => '\n',
                        (byte)'r' => '\r',
                        (byte)'t' => '\t',
                        _ => (char)escaped
                    };
                    position += 2;
                    return 1;
                }

                unit[0] = (char)HexEscapeAt(position);
                position += 6;
                if (!char.IsHighSurrogate(unit[0]))
                    return 1;

                unit[1] = (char)HexEscapeAt(position);
                position += 6;
                return 2;
            }

            // The length of the valid UTF-8 sequence (RFC 3629 section 4) of two to four bytes at index, or 0.
            private int Utf8SequenceLength(int index)
            {
                byte lead = _body[index];
                int length = lead < 0xC2 ? 0 : lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : lead < 0xF5 ? 4 : 0;
                if (length == 0 || _end - index < length)
                    return 0;

                byte second = _body[index + 1];
                int min = lead == 0xE0 ? 0xA0 : lead == 0xF0 ? 0x90 : 0x80;
                int max = lead == 0xED ? 0x9F : lead == 0xF4 ? 0x8F : 0xBF;
                if (second < min || second > max)
                    return 0;

                for (int i = index + 2; i < index + length; i++)
                {
                    if ((_body[i] & 0xC0) != 0x80)
                        return 0;
                }

                return length;
            }

            private void WriteValue()
            {
                switch (Peek())
                {
                    case '{':
                        WriteObject();
                        break;
                    case '[':
                        WriteArray();
                        break;
                    case '"':
                        WriteString();
                        break;
                    case 't':
                    case 'f':
                    case 'n':
                        int start = _position;
                        SkipValue();
                        Append(_body.AsSpan(start, _position - start));
                        break;
                    default:
                        WriteNumber();
                        break;
                }
            }

            private void WriteArray()
            {
                Append((byte)'[');
                _position++;
                bool first = true;
                while (NextInContainer() != ']')
                {
                    if (!first)
                        Append((byte)',');
                    first = false;
                    WriteValue();
                }

                _position++;
                Append((byte)']');
            }

            private void WriteObject()
            {
                Append((byte)'{');
                _position++;
                bool first = true;
                while (NextInContainer() != '}')
                {
                    int name = _position;
                    int last = WrittenEarlier;
                    bool repeated = _supersededBy != null && _supersededBy.TryGetValue(name, out last);
                    if (!repeated || last != WrittenEarlier)
                    {
                        if (!first)
                            Append((byte)',');
                        first = false;
                        WriteMember(name, repeated ? last : name);
                        if (!repeated)
                            continue;
                        _position = name;
                    }

                    SkipValue();
                    NextInContainer();
                    SkipValue();
                }

                _position++;
                Append((byte)'}');
            }

            // The name at one position with the value of the member whose name is at the other.
            private void WriteMember(int name, int valueOf)
            {
                bool sensitive = IsSensitiveName(name);
                _position = name;
                WriteString();
                Append((byte)':');

                if (valueOf != name)
                {
                    _position = valueOf;
                    SkipValue();
                }

                NextInContainer();
                if (!sensitive)
                {
                    WriteValue();
                    return;
                }

                _changed = true;
                Append(_placeholder);
                SkipValue();
            }

            private bool IsSensitiveName(int name)
            {
                _position = name;
                SkipValue();
                int maxChars = _position - name;
                char[] rented = maxChars > StackChars ? ArrayPool<char>.Shared.Rent(maxChars) : null;
                Span<char> decoded = rented ?? stackalloc char[StackChars];
                try
                {
                    int length = 0;
                    int position = name + 1;
                    int read;
                    while ((read = ReadUnit(ref position, decoded.Slice(length))) > 0)
                        length += read;
                    return _policy.ShouldRedactJsonField(decoded.Slice(0, length));
                }
                finally
                {
                    if (rented != null)
                        ArrayPool<char>.Shared.Return(rented);
                }
            }

            // As JsonWriter.WriteString: only the quote, the backslash and the control characters are escaped.
            private void WriteString()
            {
                Span<char> unit = stackalloc char[MaxUnitChars];
                Span<byte> encoded = stackalloc byte[MaxUnitChars * 3];
                Append((byte)'"');
                _position++;
                while (true)
                {
                    int start = _position;
                    while (true)
                    {
                        byte b = _body[_position];
                        int length = b == '"' || b == '\\' ? 0 : b < 0x80 ? 1 : Utf8SequenceLength(_position);
                        if (length == 0)
                            break;
                        _position += length;
                    }

                    Append(_body.AsSpan(start, _position - start));
                    int chars = ReadUnit(unit);
                    if (chars == 0)
                        break;
                    if (unit[0] < 0x80)
                        AppendEscaped((byte)unit[0]);
                    else
                        Append(encoded.Slice(0, Utf8.GetBytes(unit.Slice(0, chars), encoded)));
                }

                _position++;
                Append((byte)'"');
            }

            private void AppendEscaped(byte c)
            {
                int letter = c switch
                {
                    (byte)'"' => '"',
                    (byte)'\\' => '\\',
                    (byte)'\b' => 'b',
                    (byte)'\f' => 'f',
                    (byte)'\n' => 'n',
                    (byte)'\r' => 'r',
                    (byte)'\t' => 't',
                    _ => 0
                };
                if (letter != 0)
                {
                    Append((byte)'\\');
                    Append((byte)letter);
                }
                else if (c >= 0x20)
                {
                    Append(c);
                }
                else
                {
                    Append((byte)'\\');
                    Append((byte)'u');
                    Append((byte)'0');
                    Append((byte)'0');
                    Append((byte)(c < 0x10 ? '0' : '1'));
                    Append((byte)"0123456789ABCDEF"[c & 0xF]);
                }
            }

            private void WriteNumber()
            {
                int start = _position;
                SkipValue();
                Span<char> text = stackalloc char[32];
                if (!TryFormatNumber(start, _position, text, out int length))
                    throw new FormatException("A number changed its range.");

                if (length == 0)
                {
                    Append(_body.AsSpan(start, _position - start));
                    return;
                }

                for (int i = 0; i < length; i++)
                    Append((byte)text[i]);
            }

            // The text JsonWriter gives for the value JsonReader reads, by the same conversions: long, else ulong,
            // else double. Length 0: the number's own text. False when it exceeds the range of double.
            private bool TryFormatNumber(int start, int end, Span<char> text, out int length)
            {
                length = 0;
                bool negative = _body[start] == '-';
                bool isInteger = true;
                for (int i = start; i < end; i++)
                    isInteger &= _body[i] == '-' || (_body[i] >= '0' && _body[i] <= '9');
                if (isInteger && end - start - (negative ? 1 : 0) <= MaxVerbatimDigits &&
                    !(negative && _body[start + 1] == '0'))
                {
                    return true;
                }

                char[] rented = end - start > StackChars ? ArrayPool<char>.Shared.Rent(end - start) : null;
                Span<char> token = rented ?? stackalloc char[StackChars];
                token = token.Slice(0, end - start);
                try
                {
                    for (int i = 0; i < token.Length; i++)
                        token[i] = (char)_body[start + i];

                    var culture = CultureInfo.InvariantCulture;
                    if (isInteger)
                    {
                        if (long.TryParse(token, NumberStyles.Integer, culture, out long signed))
                            return signed.TryFormat(text, out length, default, culture);
                        if (!negative && ulong.TryParse(token, NumberStyles.Integer, culture, out ulong unsigned))
                            return unsigned.TryFormat(text, out length, default, culture);
                    }

                    // Mono fails the parse where .NET returns infinity.
                    return double.TryParse(token, NumberStyles.Float, culture, out double number) &&
                           !double.IsInfinity(number) &&
                           number.TryFormat(text, out length, "G17", culture);
                }
                finally
                {
                    if (rented != null)
                        ArrayPool<char>.Shared.Return(rented);
                }
            }

            // Moves over the value or name at the position.
            private void SkipValue()
            {
                int depth = 0;
                do
                {
                    byte b = _body[_position++];
                    if (b == '"')
                    {
                        while (_body[_position] != '"')
                            _position += _body[_position] == '\\' ? 2 : 1;
                        _position++;
                    }
                    else if (b == '{' || b == '[')
                    {
                        depth++;
                    }
                    else if (b == '}' || b == ']')
                    {
                        depth--;
                    }
                    else if (depth == 0)
                    {
                        while (_position < _end && !IsAfterScalar(_body[_position]))
                            _position++;
                    }
                }
                while (depth > 0);
            }

            private static bool IsAfterScalar(byte b) => b == ',' || b == ']' || b == '}' || IsWhitespace(b);

            // Moves over white space and separators to the next name or value, or the end of the container.
            private byte NextInContainer()
            {
                while (_body[_position] == ',' || _body[_position] == ':' || IsWhitespace(_body[_position]))
                    _position++;
                return _body[_position];
            }

            private void SkipWhitespace()
            {
                while (_position < _end && IsWhitespace(_body[_position]))
                    _position++;
            }

            // RFC 8259 section 2.
            private static bool IsWhitespace(byte b) => b == ' ' || b == '\t' || b == '\n' || b == '\r';

            // The byte at the position; NUL, which no valid text has here, at the end.
            private char Peek() => _position < _end ? (char)_body[_position] : '\0';

            private void Append(byte value)
            {
                if (_output != null)
                    _output[_length] = value;
                _length = checked(_length + 1);
            }

            private void Append(ReadOnlySpan<byte> bytes)
            {
                if (_output != null)
                    bytes.CopyTo(_output.AsSpan(_length));
                _length = checked(_length + bytes.Length);
            }
        }

        private static int HexValue(int c)
        {
            if (c >= '0' && c <= '9')
                return c - '0';
            if (c >= 'a' && c <= 'f')
                return c - 'a' + 10;
            return c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
        }
    }
}
