using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TurboHTTP.JSON.Lite
{
    /// <summary>
    /// Minimal JSON reader. Parses JSON strings into Dictionary/List/primitive types.
    /// AOT-safe: no reflection, no Activator.CreateInstance.
    /// </summary>
    /// <remarks>
    /// The grammar is strict RFC 8259: whitespace is only space, tab, LF and CR (section 2); numbers
    /// follow <c>[-] int [frac] [exp]</c> with ASCII digits, no leading zeros and at least one digit
    /// in each part (section 6); string contents below U+0020 must be escaped and <c>\uXXXX</c>
    /// takes exactly four hex digits (section 7). One leading byte-order mark (U+FEFF) is ignored
    /// (section 8.1). Integers are returned as <see cref="long"/>, or <see cref="ulong"/> above
    /// <see cref="long.MaxValue"/>, so 64-bit values are exact; integers outside the 64-bit range,
    /// fractions and exponents become <see cref="double"/> (section 6 lets implementations limit
    /// range and precision; IEEE 754 binary64 is the interoperable choice, so integers above
    /// 2^53 lose precision exactly as they would in other JSON implementations).
    /// <para>A number whose magnitude exceeds <see cref="double.MaxValue"/> (for example <c>1e400</c>
    /// or an integer of more than 309 digits) is rejected with a <see cref="JsonParseException"/>
    /// that names its position, its length and at most a 32-character prefix: JSON cannot represent
    /// infinity, so the value could neither round-trip nor be told apart from a real number, and the
    /// outcome is the same on every runtime (Mono's <c>double.TryParse</c> fails on overflow where
    /// .NET Core returns infinity). Values below the smallest subnormal round to zero.</para>
    /// <para>Number error messages never embed more than 32 characters of the token, so a hostile
    /// document cannot inflate exception messages or logs.</para>
    /// <para>Nesting is limited to 64 levels and the number of values (objects, arrays, strings,
    /// numbers, literals; object keys are not counted) to <see cref="MaxNodes"/>, default
    /// <see cref="DefaultMaxNodes"/>, so a small document cannot allocate an unbounded number of
    /// containers (RFC 8259 section 9 lets parsers limit size and nesting).</para>
    /// <para>Returned objects are ordinary <see cref="Dictionary{TKey,TValue}"/> instances with
    /// ordinal name equality whose comparer hashes names with SipHash-2-4 under a random per-process
    /// key, so a document cannot be built in advance to make every name collide (hash flooding,
    /// #1037) and inserting members stays expected constant time each. Every member value counts
    /// toward <see cref="MaxNodes"/>, which bounds the members of all objects together. Duplicate
    /// names keep the last value (RFC 8259 section 4 lets names repeat; their behavior is
    /// implementation-defined), and enumeration order stays insertion order.</para>
    /// </remarks>
    public sealed class JsonReader
    {
        /// <summary>
        /// Default for <see cref="MaxNodes"/>: 1,000,000 values per document.
        /// </summary>
        public const int DefaultMaxNodes = 1_000_000;

        private const int MaxDepth = 64;

        // Upper bound on the characters of a number token quoted in an error message (#1041).
        private const int MaxQuotedNumberChars = 32;

        private readonly string _json;
        private readonly StringBuilder _stringBuffer;
        private readonly bool _readFractionsAsDecimal;
        private int _position;
        private int _depth;
        private int _nodeCount;

        /// <summary>
        /// Creates a reader for <paramref name="json"/> with the <see cref="DefaultMaxNodes"/> budget.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
        public JsonReader(string json)
            : this(json, DefaultMaxNodes)
        {
        }

        /// <summary>
        /// Creates a reader for <paramref name="json"/> that accepts at most
        /// <paramref name="maxNodes"/> values.
        /// </summary>
        /// <param name="json">The JSON text.</param>
        /// <param name="maxNodes">Largest number of values (containers and scalars) the document may hold.</param>
        /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxNodes"/> is not positive.</exception>
        public JsonReader(string json, int maxNodes)
            : this(json, maxNodes, readFractionsAsDecimal: false)
        {
        }

        // readFractionsAsDecimal: numbers with a fraction or exponent (and integers outside the 64-bit
        // range) become decimal when decimal holds them, else double (LiteJsonSerializer.ReadFractionsAsDecimal, #394).
        internal JsonReader(string json, int maxNodes, bool readFractionsAsDecimal)
        {
            _json = json ?? throw new ArgumentNullException(nameof(json));
            _readFractionsAsDecimal = readFractionsAsDecimal;
            if (maxNodes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxNodes), maxNodes, "Must be positive.");
            MaxNodes = maxNodes;
            _stringBuffer = new StringBuilder(256);
            _position = 0;
            _depth = 0;
            _nodeCount = 0;
        }

        /// <summary>
        /// Largest number of values (objects, arrays, strings, numbers, <c>true</c>/<c>false</c>/<c>null</c>;
        /// object keys are not counted) one document may contain. One more throws
        /// <see cref="JsonParseException"/>. Default <see cref="DefaultMaxNodes"/>.
        /// </summary>
        public int MaxNodes { get; }

        /// <summary>
        /// Parse the JSON string and return the root value.
        /// </summary>
        /// <returns>
        /// Parsed value: null, bool, long/ulong/double, string,
        /// List&lt;object&gt;, or Dictionary&lt;string, object&gt;
        /// </returns>
        /// <exception cref="JsonParseException">Invalid JSON syntax, nesting too deep, or more than <see cref="MaxNodes"/> values</exception>
        public object Parse()
        {
            // RFC 8259 section 8.1: a parser MAY ignore a leading byte-order mark.
            if (_position == 0 && _json.Length > 0 && _json[0] == '\uFEFF')
                _position = 1;

            SkipWhitespace();
            var result = ReadValue();
            SkipWhitespace();

            if (_position < _json.Length)
                throw new JsonParseException($"Unexpected character at position {_position}");

            return result;
        }

        private object ReadValue()
        {
            SkipWhitespace();

            if (_position >= _json.Length)
                throw new JsonParseException("Unexpected end of JSON");

            // Every value counts once, containers included, before it is read or allocated (#1038).
            if (++_nodeCount > MaxNodes)
                throw new JsonParseException($"Maximum node count ({MaxNodes}) exceeded at position {_position}");

            char c = _json[_position];

            if (c == '{')
                return ReadObjectWithDepthCheck();
            if (c == '[')
                return ReadArrayWithDepthCheck();
            if (c == '"')
                return ReadString();
            if (c == 't' || c == 'f')
                return ReadBoolean();
            if (c == 'n')
                return ReadNull();
            if (c == '-' || IsAsciiDigit(c))
                return ReadNumber();

            throw new JsonParseException($"Unexpected character '{c}' at position {_position}");
        }

        private void EnterNesting()
        {
            if (++_depth > MaxDepth)
                throw new JsonParseException($"Maximum nesting depth ({MaxDepth}) exceeded");
        }

        private void ExitNesting() => _depth--;

        private Dictionary<string, object> ReadObjectWithDepthCheck()
        {
            EnterNesting();
            try
            {
                return ReadObject();
            }
            finally
            {
                ExitNesting();
            }
        }

        private List<object> ReadArrayWithDepthCheck()
        {
            EnterNesting();
            try
            {
                return ReadArray();
            }
            finally
            {
                ExitNesting();
            }
        }

        private Dictionary<string, object> ReadObject()
        {
            Expect('{');
            var dict = new Dictionary<string, object>(KeyComparer.Instance);
            SkipWhitespace();

            if (Peek() == '}')
            {
                Advance();
                return dict;
            }

            while (true)
            {
                SkipWhitespace();
                string key = ReadString();
                SkipWhitespace();
                Expect(':');
                object value = ReadValue();
                dict[key] = value;
                SkipWhitespace();

                char c = Peek();
                if (c == '}')
                {
                    Advance();
                    return dict;
                }
                if (c == ',')
                {
                    Advance();
                    continue;
                }
                throw new JsonParseException($"Expected ',' or '}}' at position {_position}");
            }
        }

        private List<object> ReadArray()
        {
            Expect('[');
            var list = new List<object>();
            SkipWhitespace();

            if (Peek() == ']')
            {
                Advance();
                return list;
            }

            while (true)
            {
                object value = ReadValue();
                list.Add(value);
                SkipWhitespace();

                char c = Peek();
                if (c == ']')
                {
                    Advance();
                    return list;
                }
                if (c == ',')
                {
                    Advance();
                    continue;
                }
                throw new JsonParseException($"Expected ',' or ']' at position {_position}");
            }
        }

        private string ReadString()
        {
            Expect('"');

            // Text is copied in runs: a string without escapes is one Substring, and the builder is used
            // only from the first backslash on (#1039).
            int runStart = _position;
            bool hasEscape = false;

            while (_position < _json.Length)
            {
                char c = _json[_position++];

                if (c == '"')
                {
                    int runLength = _position - 1 - runStart;
                    return hasEscape
                        ? _stringBuffer.Append(_json, runStart, runLength).ToString()
                        : _json.Substring(runStart, runLength);
                }

                if (c == '\\')
                {
                    if (!hasEscape)
                    {
                        _stringBuffer.Clear();
                        hasEscape = true;
                    }

                    _stringBuffer.Append(_json, runStart, _position - 1 - runStart);

                    if (_position >= _json.Length)
                        throw new JsonParseException("Unterminated string escape");

                    char escaped = _json[_position++];
                    switch (escaped)
                    {
                        case '"': _stringBuffer.Append('"'); break;
                        case '\\': _stringBuffer.Append('\\'); break;
                        case '/': _stringBuffer.Append('/'); break;
                        case 'b': _stringBuffer.Append('\b'); break;
                        case 'f': _stringBuffer.Append('\f'); break;
                        case 'n': _stringBuffer.Append('\n'); break;
                        case 'r': _stringBuffer.Append('\r'); break;
                        case 't': _stringBuffer.Append('\t'); break;
                        case 'u': AppendUnicodeEscape(); break;
                        default:
                            throw new JsonParseException($"Invalid escape sequence '\\{escaped}'");
                    }

                    runStart = _position;
                }
                else if (c < '\u0020')
                {
                    // RFC 8259 section 7: control characters must be escaped.
                    throw new JsonParseException(
                        $"Unescaped control character U+{(int)c:X4} in string at position {_position - 1}");
                }
            }

            throw new JsonParseException("Unterminated string");
        }

        /// <summary>
        /// Parses \uXXXX escape and appends to buffer.
        /// Handles surrogate pairs for non-BMP characters (e.g., emoji).
        /// </summary>
        private void AppendUnicodeEscape()
        {
            int codePoint = ReadHexCodeUnit();

            // Check for high surrogate (U+D800 to U+DBFF)
            if (codePoint >= 0xD800 && codePoint <= 0xDBFF)
            {
                // Expect low surrogate: \uXXXX
                if (_position + 6 <= _json.Length &&
                    _json[_position] == '\\' &&
                    _json[_position + 1] == 'u')
                {
                    _position += 2; // Skip \u
                    int lowSurrogate = ReadHexCodeUnit();

                    // Check for low surrogate (U+DC00 to U+DFFF)
                    if (lowSurrogate >= 0xDC00 && lowSurrogate <= 0xDFFF)
                    {
                        // Combine surrogates into code point
                        _stringBuffer.Append((char)codePoint);
                        _stringBuffer.Append((char)lowSurrogate);
                        return;
                    }
                }
                throw new JsonParseException("Invalid surrogate pair: missing low surrogate");
            }

            // Check for lone low surrogate (invalid)
            if (codePoint >= 0xDC00 && codePoint <= 0xDFFF)
            {
                throw new JsonParseException("Invalid surrogate pair: unexpected low surrogate");
            }

            _stringBuffer.Append((char)codePoint);
        }

        private int ReadHexCodeUnit()
        {
            if (_position + 4 > _json.Length)
                throw new JsonParseException("Invalid unicode escape sequence");

            // Exactly four hex digits (int.TryParse(HexNumber) would also accept surrounding white space).
            int codePoint = 0;
            for (int i = 0; i < 4; i++)
            {
                int digit = HexValue(_json[_position + i]);
                if (digit < 0)
                {
                    throw new JsonParseException(
                        $"Invalid unicode escape sequence '\\u{_json.Substring(_position, 4)}'");
                }

                codePoint = (codePoint << 4) | digit;
            }

            _position += 4;
            return codePoint;
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

        private void ReadDigits(string part)
        {
            int start = _position;
            while (_position < _json.Length && IsAsciiDigit(_json[_position]))
                _position++;

            if (_position == start)
                throw new JsonParseException($"Expected a digit in the {part} of a number at position {_position}");
        }

        private object ReadNumber()
        {
            int start = _position;
            bool hasFraction = false;
            bool hasExponent = false;

            // RFC 8259 section 6: number = [ minus ] int [ frac ] [ exp ]; int = zero / ( digit1-9 *DIGIT )
            if (Peek() == '-')
                Advance();

            if (_position < _json.Length && _json[_position] == '0')
            {
                Advance();
                if (_position < _json.Length && IsAsciiDigit(_json[_position]))
                    throw new JsonParseException($"Leading zero in number at position {start}");
            }
            else
            {
                ReadDigits("integer part");
            }

            if (_position < _json.Length && _json[_position] == '.')
            {
                hasFraction = true;
                Advance();
                ReadDigits("fraction");
            }

            if (_position < _json.Length && (_json[_position] == 'e' || _json[_position] == 'E'))
            {
                hasExponent = true;
                Advance();
                if (_position < _json.Length && (_json[_position] == '+' || _json[_position] == '-'))
                    Advance();
                ReadDigits("exponent");
            }

            ReadOnlySpan<char> token = _json.AsSpan(start, _position - start);

            if (!hasFraction && !hasExponent)
            {
                if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    return l;

                if (token[0] != '-' &&
                    ulong.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ul))
                    return ul;

                // Outside the 64-bit range: fall through to double like other JSON implementations (#1040).
            }

            if (_readFractionsAsDecimal && TryParseDecimal(token, out decimal m))
                return m;

            // The grammar above already validated the token, so a failed parse (Mono, IL2CPP) or an
            // infinite result (.NET Core 3.0+) both mean the magnitude exceeds double.MaxValue.
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) &&
                !double.IsInfinity(result))
                return result;

            throw NumberOutOfRange(start, token.Length);
        }

        // Decimal reading (#394): the token is already grammar-checked. A magnitude above decimal.MaxValue
        // fails the parse, and a non-zero value below decimal's smallest step (1e-28) would round to zero:
        // both fall back to double, which holds them.
        private static bool TryParseDecimal(ReadOnlySpan<char> token, out decimal value)
        {
            if (!decimal.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return false;
            if (value != 0m)
                return true;

            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (c == 'e' || c == 'E')
                    break;
                if (c >= '1' && c <= '9')
                    return false;
            }

            return true;
        }

        private JsonParseException NumberOutOfRange(int start, int length)
        {
            // Bounded quote (#1041): position, length and at most MaxQuotedNumberChars of the token.
            string quoted = length <= MaxQuotedNumberChars
                ? _json.Substring(start, length)
                : _json.Substring(start, MaxQuotedNumberChars) + "...";
            return new JsonParseException(
                $"Number out of double range at position {start} (length {length}): '{quoted}'");
        }

        private bool ReadBoolean()
        {
            if (Match("true")) return true;
            if (Match("false")) return false;
            throw new JsonParseException($"Expected 'true' or 'false' at position {_position}");
        }

        private object ReadNull()
        {
            if (Match("null")) return null;
            throw new JsonParseException($"Expected 'null' at position {_position}");
        }

        private bool Match(string expected)
        {
            if (_position + expected.Length > _json.Length)
                return false;

            for (int i = 0; i < expected.Length; i++)
            {
                if (_json[_position + i] != expected[i])
                    return false;
            }

            _position += expected.Length;
            return true;
        }

        private void SkipWhitespace()
        {
            // RFC 8259 section 2: ws = space / horizontal tab / line feed / carriage return.
            while (_position < _json.Length)
            {
                char c = _json[_position];
                if (c != ' ' && c != '\t' && c != '\n' && c != '\r')
                    return;
                _position++;
            }
        }

        private char Peek()
        {
            if (_position >= _json.Length)
                throw new JsonParseException("Unexpected end of JSON");
            return _json[_position];
        }

        private void Advance() => _position++;

        private void Expect(char expected)
        {
            if (_position >= _json.Length || _json[_position] != expected)
                throw new JsonParseException($"Expected '{expected}' at position {_position}");
            _position++;
        }

        /// <summary>
        /// Ordinal string comparer whose hash is SipHash-2-4 (Aumasson and Bernstein) over the UTF-16LE
        /// code units under a 128-bit key drawn once per process, so object names cannot be chosen in
        /// advance to collide (#1037). Mono and IL2CPP do not randomize <see cref="string.GetHashCode()"/>.
        /// Immutable after the type initializer, so it is shared by every reader on every thread.
        /// </summary>
        private sealed class KeyComparer : IEqualityComparer<string>
        {
            internal static readonly KeyComparer Instance = CreateWithRandomKey();

            private readonly ulong _k0;
            private readonly ulong _k1;

            private KeyComparer(ulong k0, ulong k1)
            {
                _k0 = k0;
                _k1 = k1;
            }

            public bool Equals(string x, string y) => string.Equals(x, y, StringComparison.Ordinal);

            public int GetHashCode(string obj)
            {
                if (obj == null)
                    throw new ArgumentNullException(nameof(obj));

                ulong v0 = _k0 ^ 0x736f6d6570736575UL;
                ulong v1 = _k1 ^ 0x646f72616e646f6dUL;
                ulong v2 = _k0 ^ 0x6c7967656e657261UL;
                ulong v3 = _k1 ^ 0x7465646279746573UL;

                int length = obj.Length;
                int blockEnd = length & ~3;
                int i = 0;
                for (; i < blockEnd; i += 4)
                {
                    // Four UTF-16 code units are one little-endian 64-bit message word.
                    ulong m = obj[i]
                        | ((ulong)obj[i + 1] << 16)
                        | ((ulong)obj[i + 2] << 32)
                        | ((ulong)obj[i + 3] << 48);
                    v3 ^= m;
                    SipRound(ref v0, ref v1, ref v2, ref v3);
                    SipRound(ref v0, ref v1, ref v2, ref v3);
                    v0 ^= m;
                }

                // Last word: the remaining code units and the message length in bytes, mod 256, in the top byte.
                ulong last = (ulong)(byte)(length * 2) << 56;
                for (int shift = 0; i < length; i++, shift += 16)
                    last |= (ulong)obj[i] << shift;

                v3 ^= last;
                SipRound(ref v0, ref v1, ref v2, ref v3);
                SipRound(ref v0, ref v1, ref v2, ref v3);
                v0 ^= last;

                v2 ^= 0xff;
                SipRound(ref v0, ref v1, ref v2, ref v3);
                SipRound(ref v0, ref v1, ref v2, ref v3);
                SipRound(ref v0, ref v1, ref v2, ref v3);
                SipRound(ref v0, ref v1, ref v2, ref v3);

                ulong h = v0 ^ v1 ^ v2 ^ v3;
                return (int)h ^ (int)(h >> 32);
            }

            private static void SipRound(ref ulong v0, ref ulong v1, ref ulong v2, ref ulong v3)
            {
                v0 += v1;
                v1 = RotateLeft(v1, 13);
                v1 ^= v0;
                v0 = RotateLeft(v0, 32);
                v2 += v3;
                v3 = RotateLeft(v3, 16);
                v3 ^= v2;
                v0 += v3;
                v3 = RotateLeft(v3, 21);
                v3 ^= v0;
                v2 += v1;
                v1 = RotateLeft(v1, 17);
                v1 ^= v2;
                v2 = RotateLeft(v2, 32);
            }

            private static ulong RotateLeft(ulong value, int bits) => (value << bits) | (value >> (64 - bits));

            private static KeyComparer CreateWithRandomKey()
            {
                var key = new byte[16];
                try
                {
                    using (var rng = RandomNumberGenerator.Create())
                    {
                        rng.GetBytes(key);
                    }
                }
                catch (Exception)
                {
                    // The module also builds for players without a system RNG (WebGL); a failing type
                    // initializer would break every object parse, so fall back to a clock-derived key
                    // that a remote peer still cannot know in advance.
                    return new KeyComparer(
                        (ulong)System.Diagnostics.Stopwatch.GetTimestamp() ^ (ulong)DateTime.UtcNow.Ticks,
                        ((ulong)(uint)Environment.TickCount << 32) ^ (ulong)(uint)new object().GetHashCode());
                }

                return new KeyComparer(BitConverter.ToUInt64(key, 0), BitConverter.ToUInt64(key, 8));
            }
        }
    }

    /// <summary>
    /// Exception thrown when JSON parsing fails.
    /// </summary>
    public class JsonParseException : Exception
    {
        public JsonParseException(string message) : base(message) { }
    }
}
