#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using TurboHTTP.JSON.Lite;
using UnityEngine;
using UnityEngine.Scripting;

namespace TurboHTTP.JSON
{
    /// <summary>
    /// <see cref="IJsonSerializer"/> backed by Unity's <see cref="JsonUtility"/>, so
    /// <c>AsJson&lt;T&gt;()</c>, <c>WithJsonBody(...)</c>, <c>GetJsonAsync&lt;T&gt;</c> and WebSocket
    /// JSON messages work with plain <c>[Serializable]</c> classes. TurboHTTP's startup bootstrap
    /// (TurboHTTP.Complete) installs it as <see cref="JsonSerializer.Default"/> unless a serializer
    /// was registered with <see cref="JsonSerializer.SetDefault"/> before; a later
    /// <see cref="JsonSerializer.SetDefault"/> replaces it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Supported shapes.</b> Custom types follow <see cref="JsonUtility"/> rules: public fields (or
    /// <c>[SerializeField]</c> private fields) of <c>[Serializable]</c> classes and structs, nested
    /// <c>[Serializable]</c> types, arrays and <c>List&lt;T&gt;</c> fields. Properties, dictionary
    /// fields, polymorphic fields and anonymous types are not serialized by <see cref="JsonUtility"/>.
    /// Anonymous types and types without a serializable field (for example DTOs with only
    /// auto-properties) throw <see cref="JsonSerializationException"/> in both directions instead of
    /// producing <c>{}</c> or an all-defaults instance (with a <see cref="NotSupportedException"/> as
    /// <see cref="Exception.InnerException"/>, like every unsupported target type); properties of a type that also has
    /// serializable fields are skipped without an error.
    /// For those, use <c>Dictionary&lt;string, object&gt;</c> or register a full serializer (for
    /// example a Newtonsoft adapter) with <see cref="JsonSerializer.SetDefault"/>.
    /// </para>
    /// <para>
    /// <b>Built-in shapes.</b> <c>object</c>, <c>Dictionary&lt;string, object&gt;</c>,
    /// <c>List&lt;object&gt;</c>, strings, numbers, booleans, enums, <see cref="DateTime"/>,
    /// <see cref="DateTimeOffset"/> and <see cref="Guid"/> go through
    /// <see cref="LiteJsonSerializer"/>, which <see cref="JsonUtility"/> cannot parse at the top
    /// level. A top-level JSON array is read into <c>T[]</c> element by element: one pass checks the
    /// document and finds the elements, then each element's own text is parsed once; a top-level
    /// <c>List&lt;T&gt;</c> or <c>Dictionary&lt;string, T&gt;</c> of a custom <c>T</c> is not
    /// supported (no runtime generic instantiation under IL2CPP): use <c>T[]</c> or a
    /// <c>[Serializable]</c> wrapper class.
    /// </para>
    /// <para>
    /// <b>Repeated names.</b> When an object of a custom type repeats a member name,
    /// <see cref="JsonUtility"/> decides which value is kept. This holds for a single object and for an
    /// element of a top-level array alike: both reach the engine with their original text, and
    /// repeated names are not detected. RFC 8259 section 4 leaves the result open, so do not depend on it.
    /// The built-in shapes are read by <see cref="LiteJsonSerializer"/>, which keeps the last value.
    /// </para>
    /// <para>
    /// <b>Limits.</b> Before <see cref="JsonUtility.FromJson(string, Type)"/> one leading byte-order mark
    /// (U+FEFF) is removed (RFC 8259 section 8.1) and the text is scanned for its nesting depth: more than 64
    /// levels of objects and arrays (the limit of <see cref="LiteJsonSerializer"/>, RFC 8259 section 9) throws
    /// <see cref="JsonSerializationException"/> "Maximum nesting depth (64) exceeded" before the text reaches
    /// the engine's parser. The output of <see cref="JsonUtility.ToJson(object)"/> is checked the same way,
    /// and a value whose float or double field is NaN or infinite throws
    /// <see cref="JsonSerializationException"/> instead of sending a body that is not JSON (RFC 8259
    /// section 6 has no NaN or Infinity). A top-level array is held to the grammar and all limits of
    /// <see cref="LiteJsonSerializer.Instance"/> as one document (nesting depth, size, number of values)
    /// before its first element is read. <c>[SerializeReference]</c> fields let the JSON choose the
    /// concrete type to create: do not use them in DTOs read from untrusted servers.
    /// </para>
    /// <para>
    /// <b>IL2CPP stripping.</b> <see cref="JsonUtility"/> reads fields through Unity's serializer;
    /// a DTO that the code only creates through JSON keeps its fields as long as the type is
    /// referenced from code (it is, through <c>AsJson&lt;T&gt;</c>). Mark DTOs <c>[Preserve]</c>
    /// when they are reached only by name.
    /// </para>
    /// <para>
    /// <b>Threading.</b> <see cref="JsonUtility.ToJson(object)"/> and
    /// <see cref="JsonUtility.FromJson(string, Type)"/> may be called from background threads (Unity
    /// scripting reference); the instance is stateless, so any thread may use it. Types derived
    /// from <see cref="UnityEngine.Object"/> are not supported by
    /// <see cref="JsonUtility.FromJson(string, Type)"/>.
    /// </para>
    /// </remarks>
    [Preserve]
    public sealed class JsonUtilitySerializer : IJsonSerializer
    {
        private const int MaxDepth = 64;

        /// <summary>
        /// The shared, stateless instance.
        /// </summary>
        public static readonly JsonUtilitySerializer Instance = new JsonUtilitySerializer();

        private JsonUtilitySerializer()
        {
        }

        /// <summary>
        /// Installs <see cref="Instance"/> as <see cref="JsonSerializer.Default"/> when the default is
        /// still the built-in <see cref="LiteJsonSerializer"/>, so a serializer the project
        /// registered earlier is kept, and records it as the startup default so
        /// <see cref="JsonSerializer.HasCustomSerializer"/> keeps reporting false. Called by the startup
        /// bootstrap on the main thread.
        /// </summary>
        internal static void RegisterAsDefaultIfBuiltIn()
        {
            JsonSerializer.InstallStartupDefault(Instance);
        }

        /// <inheritdoc />
        public string Serialize<T>(T value)
        {
            return Serialize(value, typeof(T));
        }

        /// <inheritdoc />
        public string Serialize(object value, Type type)
        {
            try
            {
                return SerializeValue(value, 0);
            }
            catch (Exception ex) when (ex is not JsonSerializationException)
            {
                throw new JsonSerializationException(
                    $"Failed to serialize type '{(value?.GetType() ?? type)?.Name ?? "unknown"}'", ex);
            }
        }

        /// <inheritdoc />
        public T Deserialize<T>(string json)
        {
            if (IsBuiltInShape(typeof(T)))
                return LiteJsonSerializer.Instance.Deserialize<T>(json);

            object result = Deserialize(json, typeof(T));
            return result == null ? default : (T)result;
        }

        /// <inheritdoc />
        public object Deserialize(string json, Type type)
        {
            if (type == null)
                throw new ArgumentNullException(nameof(type));
            json = StripByteOrderMark(json);
            if (string.IsNullOrEmpty(json))
                throw new JsonSerializationException("JSON string is null or empty");

            try
            {
                return DeserializeValue(json, type, scanned: false);
            }
            catch (Exception ex) when (ex is not JsonSerializationException)
            {
                throw new JsonSerializationException(
                    $"Failed to deserialize to type '{type.Name}'", ex);
            }
        }

        /// <summary>
        /// Serializes <paramref name="value"/> as UTF-8 JSON into <paramref name="output"/> (bridges
        /// through the string path, like <see cref="LiteJsonSerializer"/>).
        /// </summary>
        public void Serialize<T>(T value, IBufferWriter<byte> output)
        {
            if (output == null)
                throw new ArgumentNullException(nameof(output));

            string json = Serialize(value);
            int byteCount = Encoding.UTF8.GetByteCount(json);
            output.Advance(Encoding.UTF8.GetBytes(json.AsSpan(), output.GetSpan(byteCount)));
        }

        /// <summary>
        /// Deserializes <typeparamref name="T"/> from a UTF-8 JSON byte sequence (decoded to a
        /// string first; <see cref="JsonUtility"/> needs contiguous text). A single segment is decoded in
        /// place; several are first copied to one pooled buffer.
        /// </summary>
        public T Deserialize<T>(ReadOnlySequence<byte> input)
        {
            if (input.IsSingleSegment)
                return Deserialize<T>(Encoding.UTF8.GetString(input.First.Span));

            int length = checked((int)input.Length);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
            string json;
            try
            {
                input.CopyTo(buffer);
                json = Encoding.UTF8.GetString(buffer, 0, length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return Deserialize<T>(json);
        }

        private static string SerializeValue(object value, int depth)
        {
            if (value == null)
                return "null";
            if (depth > MaxDepth)
                throw new JsonSerializationException($"Maximum nesting depth ({MaxDepth}) exceeded");

            Type type = value.GetType();
            if (IsScalar(type))
                return LiteJsonSerializer.Instance.Serialize(value, type);

            if (value is IDictionary dictionary)
                return SerializeDictionary(dictionary, depth);

            if (value is IEnumerable sequence)
                return SerializeSequence(sequence, depth);

            if (IsAnonymousType(type))
            {
                throw UnsupportedType(
                    $"Anonymous type '{type.Name}' is not supported by JsonUtility. Use a [Serializable] class "
                    + "with public fields, a Dictionary<string, object>, or register a serializer with "
                    + "JsonSerializer.SetDefault.");
            }

            EnsureHasSerializableFields(type);
            string json = JsonUtility.ToJson(value);
            ScanJsonText(json, rejectNonJsonWords: true);
            return json;
        }

        private static string SerializeDictionary(IDictionary dictionary, int depth)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in dictionary)
            {
                if (!first)
                    sb.Append(',');
                first = false;

                string key = entry.Key as string
                    ?? Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                sb.Append(LiteJsonSerializer.Instance.Serialize(key, typeof(string)));
                sb.Append(':');
                sb.Append(SerializeValue(entry.Value, depth + 1));
            }

            sb.Append('}');
            return sb.ToString();
        }

        private static string SerializeSequence(IEnumerable sequence, int depth)
        {
            var sb = new StringBuilder();
            sb.Append('[');
            bool first = true;
            foreach (object item in sequence)
            {
                if (!first)
                    sb.Append(',');
                first = false;
                sb.Append(SerializeValue(item, depth + 1));
            }

            sb.Append(']');
            return sb.ToString();
        }

        // scanned: json is an array element that ArrayScanner already checked, depth included.
        private static object DeserializeValue(string json, Type type, bool scanned)
        {
            if (IsBuiltInShape(type))
                return LiteJsonSerializer.Instance.Deserialize(json, type);

            if (IsVector(type))
                return DeserializeArray(json, type.GetElementType());

            if (typeof(IEnumerable).IsAssignableFrom(type) || type.IsInterface || type.IsAbstract)
            {
                throw UnsupportedType(
                    $"Type '{type.Name}' is not supported by JsonUtilitySerializer. Use T[] for a top-level "
                    + "JSON array, a [Serializable] wrapper class, Dictionary<string, object>, or register a "
                    + "serializer with JsonSerializer.SetDefault.");
            }

            Type nullableUnderlying = Nullable.GetUnderlyingType(type);
            if (IsJsonNull(json))
            {
                if (!type.IsValueType || nullableUnderlying != null)
                    return null;
                throw new JsonSerializationException($"Cannot convert null to value type '{type.Name}'");
            }

            // The engine parser gets no text deeper than LiteJson accepts (#941).
            if (!scanned)
                ScanJsonText(json, rejectNonJsonWords: false);

            Type target = nullableUnderlying ?? type;
            EnsureHasSerializableFields(target);
            return JsonUtility.FromJson(json, target);
        }

        /// <summary>
        /// Removes one leading byte-order mark (U+FEFF), which a UTF-8 body may start with and LiteJson
        /// ignores too (RFC 8259 section 8.1).
        /// </summary>
        internal static string StripByteOrderMark(string json)
        {
            return json != null && json.Length > 0 && json[0] == '\uFEFF' ? json.Substring(1) : json;
        }

        /// <summary>
        /// One allocation-free pass over JSON text, outside string literals: throws
        /// <see cref="JsonSerializationException"/> when objects and arrays nest deeper than
        /// <see cref="MaxDepth"/> (the limit of LiteJson's reader) and, with
        /// <paramref name="rejectNonJsonWords"/>, when a bare word other than <c>true</c>, <c>false</c> or
        /// <c>null</c> appears (JsonUtility writes non-finite floats as words such as <c>NaN</c> and
        /// <c>Infinity</c>, which are not JSON numbers). Syntax errors are left to the parser.
        /// </summary>
        internal static void ScanJsonText(string json, bool rejectNonJsonWords)
        {
            int depth = 0;
            int i = 0;
            int length = json.Length;
            while (i < length)
            {
                char c = json[i];
                if (c == '"')
                {
                    // Skip the string literal, escapes included; an unterminated one ends the scan.
                    i++;
                    while (i < length && json[i] != '"')
                        i += json[i] == '\\' ? 2 : 1;
                    i++;
                }
                else if (c == '{' || c == '[')
                {
                    if (++depth > MaxDepth)
                        throw new JsonSerializationException($"Maximum nesting depth ({MaxDepth}) exceeded");
                    i++;
                }
                else if (c == '}' || c == ']')
                {
                    // Clamped: stray closers must not buy extra levels for the nesting that follows.
                    if (depth > 0)
                        depth--;
                    i++;
                }
                else if (c == '-' || IsAsciiDigit(c))
                {
                    // A number token, exponent included, so its 'e' is not read as a word.
                    i++;
                    while (i < length && IsNumberChar(json[i]))
                        i++;
                }
                else if (rejectNonJsonWords && IsAsciiLetter(c))
                {
                    int start = i;
                    while (i < length && (IsAsciiLetter(json[i]) || IsAsciiDigit(json[i])))
                        i++;
                    if (!IsJsonLiteral(json, start, i - start))
                        throw NonJsonWord(json, start, i - start);
                }
                else
                {
                    i++;
                }
            }
        }

        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

        private static bool IsNumberChar(char c) =>
            IsAsciiDigit(c) || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-';

        private static bool IsJsonLiteral(string json, int start, int length)
        {
            return (length == 4 && (string.CompareOrdinal(json, start, "true", 0, 4) == 0
                    || string.CompareOrdinal(json, start, "null", 0, 4) == 0))
                || (length == 5 && string.CompareOrdinal(json, start, "false", 0, 5) == 0);
        }

        private static JsonSerializationException NonJsonWord(string json, int start, int length)
        {
            // Bounded quote: the word is engine output, but its length is not ours to trust.
            string word = length <= 32 ? json.Substring(start, length) : json.Substring(start, 32) + "...";
            return new JsonSerializationException(
                $"JsonUtility wrote '{word}' at position {start}, which is not JSON: NaN and Infinity are not JSON "
                + "numbers (RFC 8259 section 6). Use finite values, or a nullable or string field for missing values.");
        }

        private static bool IsVector(Type type) => type.IsArray && type.GetArrayRank() == 1;

        /// <summary>
        /// Reads a JSON array document: one scan checks it and records where the elements are, nested arrays
        /// of a jagged target included, then each element's text is parsed once (#942).
        /// </summary>
        private static Array DeserializeArray(string json, Type elementType)
        {
            int arrayLevels = 1;
            for (Type type = elementType; IsVector(type); type = type.GetElementType())
                arrayLevels++;

            var values = new List<ScannedValue>();
            if (!IsWithinInputLimit(json) || !new ArrayScanner(json, values).TryScan(arrayLevels))
                throw RejectedByLiteJson(json);

            int next = 0;
            return BuildArray(json, values, ref next, elementType);
        }

        // Consumes the values of one array, itself included, from the scan's document-order list.
        private static Array BuildArray(string json, List<ScannedValue> values, ref int next, Type elementType)
        {
            ScannedValue root = values[next++];
            if (json[root.Start] == 'n')
                return null;
            if (json[root.Start] != '[')
            {
                throw new JsonSerializationException(
                    $"Expected a JSON array for '{elementType.Name}[]' but got a JSON object.");
            }

            bool nested = IsVector(elementType);
            Array array = Array.CreateInstance(elementType, root.Count);
            IList target = array;
            for (int i = 0; i < root.Count; i++)
            {
                if (nested)
                {
                    target[i] = BuildArray(json, values, ref next, elementType.GetElementType());
                    continue;
                }

                ScannedValue item = values[next++];
                if (json[item.Start] == 'n')
                {
                    if (elementType.IsValueType && Nullable.GetUnderlyingType(elementType) == null)
                    {
                        throw new JsonSerializationException(
                            $"Cannot convert null to value type '{elementType.Name}'");
                    }

                    continue;
                }

                target[i] = DeserializeValue(json.Substring(item.Start, item.Length), elementType, scanned: true);
            }

            return array;
        }

        private static bool IsWithinInputLimit(string json)
        {
            // UTF-8 needs at most 3 bytes per UTF-16 char, so only count when that bound exceeds the limit.
            int limit = LiteJsonSerializer.Instance.MaxInputBytes;
            return (long)json.Length * 3 <= limit
                || (json.Length <= limit && Encoding.UTF8.GetByteCount(json) <= limit);
        }

        // LiteJson words the error, with its position in the document. ArrayScanner rejects exactly what
        // LiteJson rejects, so the last line only guards against the two drifting apart.
        private static JsonSerializationException RejectedByLiteJson(string json)
        {
            try
            {
                LiteJsonSerializer.Instance.Deserialize(json, typeof(object));
            }
            catch (JsonSerializationException ex)
            {
                return ex;
            }

            return new JsonSerializationException("JSON parse error: invalid JSON array");
        }

        /// <summary>Where a value is in the document, and how many elements it has when it is an array.</summary>
        private readonly struct ScannedValue
        {
            internal readonly int Start;
            internal readonly int Length;
            internal readonly int Count;

            internal ScannedValue(int start, int length, int count)
            {
                Start = start;
                Length = length;
                Count = count;
            }
        }

        /// <summary>
        /// One pass over a JSON document that accepts what LiteJson's <see cref="JsonReader"/> accepts
        /// (strict RFC 8259 grammar, 64 levels, the value budget, numbers a double holds) without building
        /// anything but the positions of the values an array target needs.
        /// </summary>
        private struct ArrayScanner
        {
            // A token without an exponent and no longer than this is below 1e308, so a double holds it.
            private const int MaxDigitsInDoubleRange = 308;

            private readonly string _json;
            private readonly List<ScannedValue> _values;
            private readonly int _maxNodes;
            private int _position;
            private int _depth;
            private int _nodeCount;

            internal ArrayScanner(string json, List<ScannedValue> values)
            {
                _json = json;
                _values = values;
                _maxNodes = LiteJsonSerializer.Instance.MaxNodes;
                _position = 0;
                _depth = 0;
                _nodeCount = 0;
            }

            /// <summary>
            /// Records, in document order, the root value and the elements of the arrays down to
            /// <paramref name="arrayLevels"/> levels. False when LiteJson rejects the document.
            /// </summary>
            internal bool TryScan(int arrayLevels)
            {
                // LiteJson ignores one byte-order mark of its own.
                if (_json.Length > 0 && _json[0] == '\uFEFF')
                    _position = 1;

                if (!ScanValue(arrayLevels))
                    return false;
                SkipWhitespace();
                return _position == _json.Length;
            }

            // recordLevels: negative = record nothing, 0 = this value, n = also n levels of array elements in it.
            private bool ScanValue(int recordLevels)
            {
                SkipWhitespace();
                if (_position >= _json.Length || ++_nodeCount > _maxNodes)
                    return false;

                int start = _position;
                int index = _values.Count;
                if (recordLevels >= 0)
                    _values.Add(default);

                int count = 0;
                bool valid;
                switch (_json[start])
                {
                    case '{': valid = ScanObject(); break;
                    case '[': valid = ScanArray(recordLevels - 1, out count); break;
                    case '"': valid = ScanString(); break;
                    case 't': valid = Match("true"); break;
                    case 'f': valid = Match("false"); break;
                    case 'n': valid = Match("null"); break;
                    default: valid = ScanNumber(); break;
                }

                if (valid && recordLevels >= 0)
                    _values[index] = new ScannedValue(start, _position - start, count);
                return valid;
            }

            private bool ScanObject()
            {
                if (++_depth > MaxDepth)
                    return false;
                _position++;
                SkipWhitespace();
                if (!TryTake('}'))
                {
                    do
                    {
                        SkipWhitespace();
                        if (!ScanString())
                            return false;
                        SkipWhitespace();
                        if (!TryTake(':') || !ScanValue(-1))
                            return false;
                        SkipWhitespace();
                    }
                    while (TryTake(','));

                    if (!TryTake('}'))
                        return false;
                }

                _depth--;
                return true;
            }

            private bool ScanArray(int recordLevels, out int count)
            {
                count = 0;
                if (++_depth > MaxDepth)
                    return false;
                _position++;
                SkipWhitespace();
                if (!TryTake(']'))
                {
                    do
                    {
                        if (!ScanValue(recordLevels))
                            return false;
                        count++;
                        SkipWhitespace();
                    }
                    while (TryTake(','));

                    if (!TryTake(']'))
                        return false;
                }

                _depth--;
                return true;
            }

            private bool ScanString()
            {
                if (!TryTake('"'))
                    return false;
                while (_position < _json.Length)
                {
                    char c = _json[_position++];
                    if (c == '"')
                        return true;
                    if (c < '\u0020' || (c == '\\' && !ScanEscape()))
                        return false;
                }

                return false;
            }

            private bool ScanEscape()
            {
                if (_position >= _json.Length)
                    return false;
                switch (_json[_position++])
                {
                    case '"':
                    case '\\':
                    case '/':
                    case 'b':
                    case 'f':
                    case 'n':
                    case 'r':
                    case 't':
                        return true;
                    case 'u':
                        return ScanUnicodeEscape();
                    default:
                        return false;
                }
            }

            // LiteJson takes an escaped surrogate only as a high and low pair of escapes.
            private bool ScanUnicodeEscape()
            {
                int unit = ReadHexCodeUnit();
                if (unit < 0)
                    return false;
                if (!char.IsSurrogate((char)unit))
                    return true;
                if (!char.IsHighSurrogate((char)unit) || !TryTake('\\') || !TryTake('u'))
                    return false;
                int low = ReadHexCodeUnit();
                return low >= 0 && char.IsLowSurrogate((char)low);
            }

            // The code unit of four hex digits, or -1.
            private int ReadHexCodeUnit()
            {
                if (_position + 4 > _json.Length)
                    return -1;
                int unit = 0;
                for (int i = 0; i < 4; i++)
                {
                    char c = _json[_position++];
                    int digit = IsAsciiDigit(c) ? c - '0'
                        : c >= 'a' && c <= 'f' ? c - 'a' + 10
                        : c >= 'A' && c <= 'F' ? c - 'A' + 10
                        : -1;
                    if (digit < 0)
                        return -1;
                    unit = (unit << 4) | digit;
                }

                return unit;
            }

            private bool ScanNumber()
            {
                int start = _position;
                TryTake('-');
                if (!TryTake('0'))
                {
                    if (!ScanDigits())
                        return false;
                }
                else if (_position < _json.Length && IsAsciiDigit(_json[_position]))
                {
                    return false;
                }

                if (TryTake('.') && !ScanDigits())
                    return false;

                bool hasExponent = TryTake('e') || TryTake('E');
                if (hasExponent)
                {
                    if (!TryTake('+'))
                        TryTake('-');
                    if (!ScanDigits())
                        return false;
                }

                int length = _position - start;
                if (!hasExponent && length <= MaxDigitsInDoubleRange)
                    return true;

                // Mono fails on overflow where .NET returns infinity (JsonReader has the same check).
                return double.TryParse(
                        _json.AsSpan(start, length), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    && !double.IsInfinity(value);
            }

            private bool ScanDigits()
            {
                int start = _position;
                while (_position < _json.Length && IsAsciiDigit(_json[_position]))
                    _position++;
                return _position > start;
            }

            private bool Match(string literal)
            {
                if (string.CompareOrdinal(_json, _position, literal, 0, literal.Length) != 0)
                    return false;
                _position += literal.Length;
                return true;
            }

            private bool TryTake(char expected)
            {
                if (_position >= _json.Length || _json[_position] != expected)
                    return false;
                _position++;
                return true;
            }

            private void SkipWhitespace()
            {
                while (_position < _json.Length)
                {
                    char c = _json[_position];
                    if (c != ' ' && c != '\t' && c != '\n' && c != '\r')
                        return;
                    _position++;
                }
            }
        }

        private static bool IsBuiltInShape(Type type)
        {
            if (type == typeof(object)
                || type == typeof(Dictionary<string, object>)
                || type == typeof(List<object>))
            {
                return true;
            }

            Type underlying = Nullable.GetUnderlyingType(type);
            return IsScalar(underlying ?? type);
        }

        private static bool IsScalar(Type type)
        {
            return type.IsPrimitive
                || type.IsEnum
                || type == typeof(string)
                || type == typeof(decimal)
                || type == typeof(DateTime)
                || type == typeof(DateTimeOffset)
                || type == typeof(Guid);
        }

        private static bool IsAnonymousType(Type type)
        {
            return type.Name.StartsWith("<>", StringComparison.Ordinal)
                && type.Name.Contains("AnonymousType");
        }

        /// <summary>
        /// <see cref="JsonUtility"/> writes a type without serializable fields as <c>{}</c> and reads
        /// it back as defaults, without an error. That is almost always a DTO with auto-properties,
        /// so such a type is rejected instead of losing data silently.
        /// </summary>
        private static void EnsureHasSerializableFields(Type type)
        {
            if (FieldCheckCache.GetOrAdd(type, HasSerializableFieldsFactory))
                return;

            throw UnsupportedType(
                $"Type '{type.Name}' has no field JsonUtility can serialize (properties are not serialized). "
                + "Use public fields (or [SerializeField] private fields), a Dictionary<string, object>, or "
                + "register a serializer with JsonSerializer.SetDefault.");
        }

        /// <summary>
        /// A target type this serializer can never handle, whatever the JSON: a
        /// <see cref="JsonSerializationException"/> (the <see cref="IJsonSerializer"/> contract) whose
        /// <see cref="Exception.InnerException"/> is a <see cref="NotSupportedException"/>, so callers can
        /// tell a configuration error from bad or mismatched data (#1072).
        /// </summary>
        private static JsonSerializationException UnsupportedType(string message)
        {
            return new JsonSerializationException(message, new NotSupportedException(message));
        }

        private static readonly ConcurrentDictionary<Type, bool> FieldCheckCache =
            new ConcurrentDictionary<Type, bool>();

        private static readonly Func<Type, bool> HasSerializableFieldsFactory = HasSerializableFields;

        private static bool HasSerializableFields(Type type)
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.DeclaredOnly;
            for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(Flags))
                {
                    if (field.IsInitOnly || field.IsNotSerialized)
                        continue;
                    if (field.IsPublic
                        || field.IsDefined(typeof(SerializeField), false)
                        || field.IsDefined(typeof(SerializeReference), false))
                        return true;
                }
            }

            return false;
        }

        private static bool IsJsonNull(string json)
        {
            int start = 0;
            int end = json.Length - 1;
            while (start <= end && char.IsWhiteSpace(json[start]))
                start++;
            while (end >= start && char.IsWhiteSpace(json[end]))
                end--;
            return end - start == 3 && string.CompareOrdinal(json, start, "null", 0, 4) == 0;
        }
    }
}
