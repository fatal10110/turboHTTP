#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.JSON.Lite
{
    /// <summary>
    /// Built-in JSON serializer using LiteJson reader/writer.
    /// AOT-safe, zero dependencies, works on all platforms.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Limitations:</b> This serializer works with primitives, strings, enums, <see cref="DateTime"/>,
    /// <see cref="DateTimeOffset"/>, <see cref="Guid"/>, <see cref="Uri"/>, dictionaries and lists.
    /// It does not map custom types (POCOs, typed collections such as <c>List&lt;int&gt;</c>): asking
    /// for one throws <see cref="NotSupportedException"/> in both directions. Convert to/from
    /// Dictionary&lt;string, object&gt; manually, or use another serializer: TurboHTTP.Complete
    /// installs the <c>JsonUtility</c>-backed <c>JsonUtilitySerializer</c> at startup (which
    /// delegates these built-in shapes to this class), or register a full serializer with
    /// <see cref="JsonSerializer.SetDefault"/>: the opt-in <c>SystemTextJsonSerializer</c>
    /// (assembly TurboHTTP.JSON.SystemTextJson, compiled with <c>TURBOHTTP_USE_SYSTEM_TEXT_JSON</c>)
    /// or your own Newtonsoft adapter.
    /// </para>
    /// <para>
    /// <b>Input:</b> strict RFC 8259 (see <see cref="JsonReader"/>); one leading UTF-8 byte-order mark
    /// is ignored; input larger than <see cref="MaxInputBytes"/> (default
    /// <see cref="DefaultMaxInputBytes"/>, 16 MiB) is rejected before it is decoded or parsed, and a
    /// document with more than <see cref="MaxNodes"/> values (default <see cref="DefaultMaxNodes"/>)
    /// is rejected while it is parsed. Fractions and exponents are read as <see cref="double"/>, or as
    /// <see cref="decimal"/> for a <see cref="decimal"/> target and when <see cref="ReadFractionsAsDecimal"/>
    /// is set.
    /// Timestamps keep their kind: <c>"...Z"</c> deserializes to a <see cref="DateTime"/> with
    /// <see cref="DateTimeKind.Utc"/>. Integers are exact across the whole
    /// <see cref="long"/>/<see cref="ulong"/> range; an integer target (<c>int</c>, <c>long</c>,
    /// <c>byte</c>, ...) accepts a number only when its value is integral (<c>2</c>, <c>2.0</c>,
    /// <c>2e0</c>) and in range, never truncating a fraction.
    /// </para>
    /// <para>
    /// <b>Round trip:</b> an enum is written as its underlying number and read from a JSON number (any
    /// value of its underlying type, names are not parsed); a <see cref="char"/> is written as and read
    /// from a one-character string; a <see cref="Uri"/> is written as its
    /// <see cref="Uri.OriginalString"/> and read from an absolute URI string.
    /// </para>
    /// </remarks>
    public sealed class LiteJsonSerializer : IJsonSerializer
    {
        /// <summary>
        /// Default for <see cref="MaxInputBytes"/>: 16 MiB (16,777,216 bytes) of UTF-8 input.
        /// </summary>
        public const int DefaultMaxInputBytes = 16 * 1024 * 1024;

        /// <summary>
        /// Default for <see cref="MaxNodes"/>: 1,000,000 values per document
        /// (<see cref="JsonReader.DefaultMaxNodes"/>).
        /// </summary>
        public const int DefaultMaxNodes = JsonReader.DefaultMaxNodes;

        private const string UnsupportedTypeAdvice =
            "LiteJsonSerializer maps JSON only to object, Dictionary<string, object>, List<object>, " +
            "strings, numbers, bool, char, enums, DateTime, DateTimeOffset, Guid and Uri (no reflection, IL2CPP-safe). " +
            "For custom types use TurboHTTP.Complete (it installs the JsonUtility-backed JsonUtilitySerializer " +
            "for [Serializable] types), register a System.Text.Json or Newtonsoft adapter with " +
            "JsonSerializer.SetDefault, or convert to/from Dictionary<string, object>.";

        /// <summary>
        /// Singleton instance for convenience, with <see cref="DefaultMaxInputBytes"/> and <see cref="DefaultMaxNodes"/>.
        /// </summary>
        public static readonly LiteJsonSerializer Instance = new LiteJsonSerializer();

        /// <summary>
        /// Creates a serializer that accepts at most <see cref="DefaultMaxInputBytes"/> of input and
        /// <see cref="DefaultMaxNodes"/> values.
        /// </summary>
        public LiteJsonSerializer()
            : this(DefaultMaxInputBytes, DefaultMaxNodes)
        {
        }

        /// <summary>
        /// Creates a serializer with an input-size cap. Register it with
        /// <see cref="JsonSerializer.SetDefault"/> to change the limit used by <c>AsJson</c>.
        /// </summary>
        /// <param name="maxInputBytes">Largest accepted JSON input in UTF-8 bytes (BOM included).</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxInputBytes"/> is not positive.</exception>
        public LiteJsonSerializer(int maxInputBytes)
            : this(maxInputBytes, DefaultMaxNodes)
        {
        }

        /// <summary>
        /// Creates a serializer with an input-size cap and a node budget. Register it with
        /// <see cref="JsonSerializer.SetDefault"/> to change the limits used by <c>AsJson</c>.
        /// </summary>
        /// <param name="maxInputBytes">Largest accepted JSON input in UTF-8 bytes (BOM included).</param>
        /// <param name="maxNodes">Largest number of values (containers and scalars) one document may hold.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxInputBytes"/> or <paramref name="maxNodes"/> is not positive.</exception>
        public LiteJsonSerializer(int maxInputBytes, int maxNodes)
            : this(maxInputBytes, maxNodes, readFractionsAsDecimal: false)
        {
        }

        /// <summary>
        /// Creates a serializer with an input-size cap, a node budget and the number type used for
        /// fractions. Register it with <see cref="JsonSerializer.SetDefault"/> to change what <c>AsJson</c>
        /// uses.
        /// </summary>
        /// <param name="maxInputBytes">Largest accepted JSON input in UTF-8 bytes (BOM included).</param>
        /// <param name="maxNodes">Largest number of values (containers and scalars) one document may hold.</param>
        /// <param name="readFractionsAsDecimal">
        /// <c>true</c> to read JSON numbers with a fraction or exponent as <see cref="decimal"/> (see
        /// <see cref="ReadFractionsAsDecimal"/>); <c>false</c> (the default of the other constructors) to read
        /// them as <see cref="double"/>.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxInputBytes"/> or <paramref name="maxNodes"/> is not positive.</exception>
        public LiteJsonSerializer(int maxInputBytes, int maxNodes, bool readFractionsAsDecimal)
        {
            if (maxInputBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxInputBytes), maxInputBytes, "Must be positive.");
            if (maxNodes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxNodes), maxNodes, "Must be positive.");
            MaxInputBytes = maxInputBytes;
            MaxNodes = maxNodes;
            ReadFractionsAsDecimal = readFractionsAsDecimal;
        }

        /// <summary>
        /// When <c>true</c>, a JSON number with a fraction or an exponent (<c>12345678901234567.89</c>,
        /// <c>1.5e3</c>) is read as <see cref="decimal"/>, exactly up to decimal's 28-29 significant digits,
        /// instead of as <see cref="double"/>. A number decimal cannot hold (magnitude above
        /// <see cref="decimal.MaxValue"/>, or non-zero but below decimal's smallest step 1e-28) is still read
        /// as <see cref="double"/>. Integers without fraction or exponent stay <see cref="long"/> or
        /// <see cref="ulong"/>; an integer outside that range becomes <see cref="decimal"/> too when decimal
        /// holds it. This changes the CLR types inside <c>object</c>,
        /// <c>Dictionary&lt;string, object&gt;</c> and <c>List&lt;object&gt;</c> results (fractions arrive
        /// as <see cref="decimal"/>); typed targets convert from it with the usual range and integrality
        /// rules. A <see cref="decimal"/> or <c>decimal?</c> target always reads its number this way,
        /// whatever this setting. Default <c>false</c>. Immutable after construction.
        /// </summary>
        public bool ReadFractionsAsDecimal { get; }

        /// <summary>
        /// Largest JSON input this instance deserializes, in UTF-8 bytes. Larger input throws
        /// <see cref="JsonSerializationException"/> before it is decoded or parsed. Default
        /// <see cref="DefaultMaxInputBytes"/> (16 MiB). Immutable after construction.
        /// </summary>
        public int MaxInputBytes { get; }

        /// <summary>
        /// Largest number of values (objects, arrays, strings, numbers, <c>true</c>/<c>false</c>/<c>null</c>;
        /// object keys are not counted) one deserialized document may hold. A document with more throws
        /// <see cref="JsonSerializationException"/> while it is parsed, so the reader never builds more
        /// than this many nodes. Default <see cref="DefaultMaxNodes"/>. Immutable after construction.
        /// </summary>
        public int MaxNodes { get; }

        /// <summary>
        /// Serialize an object to JSON.
        /// </summary>
        /// <remarks>
        /// Supported types: primitives, strings, DateTime, Guid, enums,
        /// arrays, lists, and dictionaries. Custom types (also nested in a collection) throw
        /// <see cref="NotSupportedException"/> naming the alternatives (JsonUtility, System.Text.Json).
        /// </remarks>
        /// <exception cref="NotSupportedException">The value contains a custom (POCO) type.</exception>
        public string Serialize<T>(T value)
        {
            return Serialize((object)value, typeof(T));
        }

        /// <summary>
        /// Serialize an object to JSON (non-generic).
        /// </summary>
        public string Serialize(object value, Type type)
        {
            try
            {
                var writer = new JsonWriter();
                return writer.Write(value);
            }
            catch (Exception ex) when (ex is not JsonSerializationException && ex is not NotSupportedException)
            {
                throw new JsonSerializationException(
                    $"Failed to serialize type '{type?.Name ?? "unknown"}'", ex);
            }
        }

        /// <summary>
        /// Deserialize JSON to type T.
        /// </summary>
        /// <remarks>
        /// <para>
        /// For primitive types (int, string, bool, etc.), returns the parsed value.
        /// For complex types, returns Dictionary&lt;string, object&gt; or List&lt;object&gt;.
        /// </para>
        /// <para>
        /// To deserialize to custom types, either:
        /// <list type="bullet">
        /// <item>Manually convert the returned dictionary</item>
        /// <item>Use another serializer (<c>JsonUtilitySerializer</c>, or your own via <see cref="JsonSerializer.SetDefault"/>)</item>
        /// </list>
        /// </para>
        /// </remarks>
        /// <exception cref="NotSupportedException"><typeparamref name="T"/> is a custom (POCO) or typed collection type.</exception>
        /// <exception cref="JsonSerializationException">Invalid JSON, input over <see cref="MaxInputBytes"/>, more than <see cref="MaxNodes"/> values, or a type mismatch.</exception>
        public T Deserialize<T>(string json)
        {
            var result = Deserialize(json, typeof(T));
            return ConvertTo<T>(result);
        }

        /// <summary>
        /// Deserialize JSON to object (non-generic).
        /// </summary>
        /// <exception cref="NotSupportedException"><paramref name="type"/> is a custom (POCO) or typed collection type.</exception>
        /// <exception cref="JsonSerializationException">Invalid JSON, input over <see cref="MaxInputBytes"/>, more than <see cref="MaxNodes"/> values, or a type mismatch.</exception>
        public object Deserialize(string json, Type type)
        {
            EnsureSupportedTarget(type);
            if (string.IsNullOrEmpty(json))
            {
                throw new JsonSerializationException("JSON string is null or empty");
            }

            // UTF-8 needs at most 3 bytes per UTF-16 char, so only count when that bound exceeds the cap.
            if ((long)json.Length * 3 > MaxInputBytes)
            {
                int byteCount = json.Length > MaxInputBytes ? json.Length : Encoding.UTF8.GetByteCount(json);
                if (byteCount > MaxInputBytes)
                    throw InputTooLarge(byteCount);
            }

            return ParseAndConvert(json, type);
        }

        private object ParseAndConvert(string json, Type type)
        {
            try
            {
                // A decimal target reads its fraction exactly instead of through double (#394).
                bool readDecimal = ReadFractionsAsDecimal || type == typeof(decimal) || type == typeof(decimal?);
                var reader = new JsonReader(json, MaxNodes, readDecimal);
                var result = reader.Parse();

                // If target type is object, return directly
                if (type == typeof(object))
                {
                    return result;
                }

                // Validate container type match (P2 fix)
                if (type == typeof(Dictionary<string, object>))
                {
                    if (result is Dictionary<string, object>)
                        return result;
                    throw new JsonSerializationException(
                        $"Expected JSON object but got {(result is List<object> ? "array" : result?.GetType().Name ?? "null")}. " +
                        "Cannot deserialize to Dictionary<string, object>.");
                }
                if (type == typeof(List<object>))
                {
                    if (result is List<object>)
                        return result;
                    throw new JsonSerializationException(
                        $"Expected JSON array but got {(result is Dictionary<string, object> ? "object" : result?.GetType().Name ?? "null")}. " +
                        "Cannot deserialize to List<object>.");
                }

                // Try to convert primitive types
                return ConvertPrimitive(result, type);
            }
            catch (Exception ex) when (ex is not JsonSerializationException)
            {
                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one (#320).
                if (ex is JsonParseException parseError)
                    throw new JsonSerializationException($"JSON parse error: {parseError.Message}", parseError);

                throw new JsonSerializationException(
                    $"Failed to deserialize to type '{type?.Name ?? "unknown"}'", ex);
            }
        }

        // ── IJsonSerializer buffer-writer bridge ─────────────────────────────────

        /// <summary>
        /// Serializes <paramref name="value"/> as UTF-8 JSON directly into
        /// <paramref name="output"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// LiteJson does not have a native <see cref="IBufferWriter{T}"/> writer, so this
        /// implementation bridges via the string path and encodes the resulting JSON string
        /// into the writer. There are two temporary allocations:
        /// <list type="number">
        /// <item>The intermediate JSON string (unavoidable until LiteJson gains a streaming writer).</item>
        /// <item>A temporary <c>byte[]</c> from <c>Encoding.UTF8.GetBytes(string)</c> — required
        ///   because <c>Encoding.UTF8.GetBytes(ReadOnlySpan&lt;char&gt;, Span&lt;byte&gt;)</c>
        ///   is .NET Core 2.1+ only and not available on .NET Standard 2.1 / Unity IL2CPP.</item>
        /// </list>
        /// Both allocations are known limitations of this bridge. The allocation reduction from
        /// the buffer-writer path is realized in the caller (no intermediate <c>byte[]</c> copy
        /// needed between the serializer and the request builder). The serializer's internal
        /// allocations can be eliminated in a future version by adding a span-based writer to
        /// LiteJson.
        /// </para>
        /// </remarks>
        public void Serialize<T>(T value, IBufferWriter<byte> output)
        {
            if (output == null) throw new ArgumentNullException(nameof(output));

            var json = Serialize(value);

            // GetByteCount for exact sizing, then GetBytes into a temporary array, copy to writer.
            // Array-based path required for .NET Standard 2.1 / Unity IL2CPP compatibility —
            // Encoding.UTF8.GetBytes(ReadOnlySpan<char>, Span<byte>) is .NET Core 2.1+ only.
            int byteCount = Encoding.UTF8.GetByteCount(json);
            var span = output.GetSpan(byteCount);
            var bytes = Encoding.UTF8.GetBytes(json);
            bytes.CopyTo(span);
            output.Advance(byteCount);
        }

        /// <summary>
        /// Deserializes <typeparamref name="T"/> from a UTF-8 JSON byte sequence.
        /// Single-segment sequences are decoded directly. Multi-segment sequences are
        /// flattened into a temporary string before parsing (LiteJson requires contiguous input).
        /// </summary>
        /// <exception cref="NotSupportedException"><typeparamref name="T"/> is a custom (POCO) or typed collection type.</exception>
        /// <exception cref="JsonSerializationException">Invalid JSON, input over <see cref="MaxInputBytes"/>, more than <see cref="MaxNodes"/> values, or a type mismatch.</exception>
        public T Deserialize<T>(ReadOnlySequence<byte> input)
        {
            EnsureSupportedTarget(typeof(T));

            // Checked on the raw byte count, before anything is copied, decoded or parsed.
            if (input.Length > MaxInputBytes)
                throw InputTooLarge(input.Length);

            string json;

            if (input.IsSingleSegment)
            {
                json = Encoding.UTF8.GetString(input.First.Span.ToArray(), 0, (int)input.Length);
            }
            else
            {
                // Multi-segment: copy to a pooled array, then decode.
                var length = (int)input.Length;
                var buffer = ByteArrayPool.Rent(length);
                try
                {
                    input.CopyTo(buffer);
                    json = Encoding.UTF8.GetString(buffer, 0, length);
                }
                finally
                {
                    ByteArrayPool.Return(buffer);
                }
            }

            if (json.Length == 0)
                throw new JsonSerializationException("JSON string is null or empty");

            return ConvertTo<T>(ParseAndConvert(json, typeof(T)));
        }

        private JsonSerializationException InputTooLarge(long byteCount)
        {
            return new JsonSerializationException(
                $"JSON input of {byteCount} bytes exceeds MaxInputBytes ({MaxInputBytes}).");
        }

        /// <summary>
        /// Throws <see cref="NotSupportedException"/> for targets this serializer can never produce
        /// (custom classes/structs, typed collections). Type metadata checks only: no reflection over
        /// members, nothing IL2CPP strips.
        /// </summary>
        private static void EnsureSupportedTarget(Type type)
        {
            if (type == null || IsSupportedTarget(Nullable.GetUnderlyingType(type) ?? type))
                return;

            throw new NotSupportedException($"Cannot deserialize JSON to '{type.Name}'. {UnsupportedTypeAdvice}");
        }

        private static bool IsSupportedTarget(Type type)
        {
            return type.IsPrimitive
                || type.IsEnum
                || type == typeof(string)
                || type == typeof(decimal)
                || type == typeof(DateTime)
                || type == typeof(DateTimeOffset)
                || type == typeof(Guid)
                || type == typeof(Uri)
                || type.IsAssignableFrom(typeof(Dictionary<string, object>))
                || type.IsAssignableFrom(typeof(List<object>));
        }

        internal static string UnsupportedSerializeMessage(Type type)
        {
            return $"Cannot serialize type '{type.Name}' to JSON. {UnsupportedTypeAdvice}";
        }

        private T ConvertTo<T>(object value)
        {
            var targetType = typeof(T);
            var underlying = Nullable.GetUnderlyingType(targetType);

            // Handle nullable types (P1 fix)
            if (underlying != null)
            {
                if (value == null)
                    return default; // null for Nullable<T>

                // Convert to underlying type and box back
                var converted = ConvertPrimitive(value, underlying);
                return (T)converted;
            }

            if (value == null)
            {
                // Type metadata, not default(T) == null: an enum or other value type never takes null.
                if (!targetType.IsValueType && !targetType.IsEnum)
                    return default;
                throw new JsonSerializationException(
                    $"Cannot convert null to value type '{typeof(T).Name}'");
            }

            if (value is T typedValue)
                return typedValue;

            var number = ConvertNumber(value, targetType);
            if (number != null)
                return (T)number;

            // Handle dictionary to Dictionary<string, object>
            if (value is Dictionary<string, object> dict && typeof(T) == typeof(Dictionary<string, object>))
            {
                return (T)(object)dict;
            }

            // Handle list to List<object>
            if (value is List<object> list && typeof(T) == typeof(List<object>))
            {
                return (T)(object)list;
            }

            throw new JsonSerializationException(
                $"Cannot convert '{value.GetType().Name}' to '{typeof(T).Name}'. " +
                "Use Dictionary<string, object> or register a custom serializer.");
        }

        // Numeric conversions. Integer targets are range-checked with explicit comparisons against the
        // target's limits and only then cast (unchecked), instead of relying on `checked` casts inside
        // catch (OverflowException): the outcome is the same on every scripting backend, and a value
        // outside the target's range can never be truncated into it (#1515). Each returns null when the
        // target is not numeric.

        private static object ConvertNumber(object value, Type targetType)
        {
            return value switch
            {
                long l => ConvertInt64(l, targetType),
                ulong ul => ConvertUInt64(ul, targetType),
                double d => ConvertDouble(d, targetType),
                decimal m => ConvertDecimal(m, targetType),
                _ => null
            };
        }

        private static object ConvertInt64(long value, Type targetType)
        {
            unchecked
            {
                if (targetType == typeof(long)) return value;
                if (targetType == typeof(int)) return (int)InRange(value, int.MinValue, int.MaxValue, targetType);
                if (targetType == typeof(short)) return (short)InRange(value, short.MinValue, short.MaxValue, targetType);
                if (targetType == typeof(sbyte)) return (sbyte)InRange(value, sbyte.MinValue, sbyte.MaxValue, targetType);
                if (targetType == typeof(byte)) return (byte)InRange(value, 0, byte.MaxValue, targetType);
                if (targetType == typeof(ushort)) return (ushort)InRange(value, 0, ushort.MaxValue, targetType);
                if (targetType == typeof(uint)) return (uint)InRange(value, 0, uint.MaxValue, targetType);
                if (targetType == typeof(ulong)) return (ulong)InRange(value, 0, long.MaxValue, targetType);
                if (targetType == typeof(double)) return (double)value;
                if (targetType == typeof(float)) return (float)value;
                if (targetType == typeof(decimal)) return (decimal)value;
            }

            return null;
        }

        private static object ConvertUInt64(ulong value, Type targetType)
        {
            unchecked
            {
                if (targetType == typeof(ulong)) return value;
                if (targetType == typeof(long)) return (long)InRange(value, long.MaxValue, targetType);
                if (targetType == typeof(uint)) return (uint)InRange(value, uint.MaxValue, targetType);
                if (targetType == typeof(int)) return (int)InRange(value, int.MaxValue, targetType);
                if (targetType == typeof(ushort)) return (ushort)InRange(value, ushort.MaxValue, targetType);
                if (targetType == typeof(short)) return (short)InRange(value, (ulong)short.MaxValue, targetType);
                if (targetType == typeof(byte)) return (byte)InRange(value, byte.MaxValue, targetType);
                if (targetType == typeof(sbyte)) return (sbyte)InRange(value, (ulong)sbyte.MaxValue, targetType);
                if (targetType == typeof(double)) return (double)value;
                if (targetType == typeof(float)) return (float)value;
                if (targetType == typeof(decimal)) return (decimal)value;
            }

            return null;
        }

        // 2^63 and 2^64 as doubles: both exact, so [-2^63, 2^63) and [0, 2^64) are the long and ulong ranges.
        private const double TwoPow63 = 9223372036854775808.0;
        private const double TwoPow64 = 18446744073709551616.0;

        private static object ConvertDouble(double d, Type targetType)
        {
            if (targetType == typeof(double)) return d;
            if (targetType == typeof(float)) return (float)d;
            if (targetType == typeof(decimal))
            {
                try
                {
                    return (decimal)d;
                }
                catch (OverflowException)
                {
                    throw Overflow(d, targetType);
                }
            }

            if (!IsIntegerType(targetType))
                return null;

            // A fraction never truncates into an integer target (#1045): 1.9 is not 1. Integral values
            // written with a fraction or exponent (2.0, 1e2) are the same number (RFC 8259 section 6).
            if (Math.Truncate(d) != d)
                throw NotAnInteger(d.ToString("R", CultureInfo.InvariantCulture), targetType);

            // The reader never produces NaN or infinity, so d is a finite integral value here.
            if (targetType == typeof(ulong))
            {
                if (d >= 0 && d < TwoPow64)
                    return unchecked((ulong)d);
                throw Overflow(d, targetType);
            }

            if (d >= -TwoPow63 && d < TwoPow63)
                return ConvertInt64(unchecked((long)d), targetType);
            throw Overflow(d, targetType);
        }

        // Only produced when decimal reading is on (ReadFractionsAsDecimal or a decimal target).
        private static object ConvertDecimal(decimal m, Type targetType)
        {
            if (targetType == typeof(decimal)) return m;
            if (targetType == typeof(double)) return (double)m;
            if (targetType == typeof(float)) return (float)m;

            if (!IsIntegerType(targetType))
                return null;

            if (decimal.Truncate(m) != m)
                throw NotAnInteger(m.ToString(CultureInfo.InvariantCulture), targetType);

            if (targetType == typeof(ulong))
            {
                if (m >= 0m && m <= ulong.MaxValue)
                    return (ulong)m;
                throw Overflow(m, targetType);
            }

            if (m >= long.MinValue && m <= long.MaxValue)
                return ConvertInt64((long)m, targetType);
            throw Overflow(m, targetType);
        }

        private static long InRange(long value, long min, long max, Type targetType)
        {
            if (value < min || value > max)
                throw Overflow(value, targetType);
            return value;
        }

        private static ulong InRange(ulong value, ulong max, Type targetType)
        {
            if (value > max)
                throw Overflow(value, targetType);
            return value;
        }

        private static JsonSerializationException Overflow(IFormattable value, Type targetType)
        {
            return new JsonSerializationException(
                $"Value {value.ToString(null, CultureInfo.InvariantCulture)} overflows target type '{targetType.Name}'");
        }

        private static JsonSerializationException NotAnInteger(string value, Type targetType)
        {
            return new JsonSerializationException(
                $"Value {value} is not an integer and cannot be converted to '{targetType.Name}' without losing its fraction.");
        }

        private static bool IsIntegerType(Type type)
        {
            return type == typeof(int) || type == typeof(long) || type == typeof(byte) || type == typeof(sbyte)
                || type == typeof(short) || type == typeof(ushort) || type == typeof(uint) || type == typeof(ulong);
        }

        // An enum is read from a JSON number, the form JsonWriter writes. The number is converted to the
        // underlying type with the same explicit range and integrality checks as a plain integer target, then
        // boxed as the enum from its 64-bit pattern through Enum.ToObject(Type, long), so a value outside the
        // underlying range is rejected instead of being truncated into the enum (#1515). Anything that is not
        // a JSON number (string, bool, null, container) is rejected. Values without a named member are kept
        // (C# enums allow them). No reflection over members: nothing a High stripping level removes.
        private static object ConvertEnum(object value, Type enumType)
        {
            var underlying = Enum.GetUnderlyingType(enumType);
            object number = IsIntegerType(underlying) ? ConvertNumber(value, underlying) : null;

            long bits;
            switch (number)
            {
                case int i: bits = i; break;
                case long l: bits = l; break;
                case short s: bits = s; break;
                case sbyte sb: bits = sb; break;
                case byte b: bits = b; break;
                case ushort us: bits = us; break;
                case uint ui: bits = ui; break;
                case ulong ul: bits = unchecked((long)ul); break;
                default:
                    throw new JsonSerializationException(
                        $"Cannot convert '{value?.GetType().Name ?? "null"}' to enum '{enumType.Name}': " +
                        "LiteJsonSerializer reads enums from their numeric value.");
            }

            return Enum.ToObject(enumType, bits);
        }

        private object ConvertPrimitive(object value, Type targetType)
        {
            // Null handling: only reference types and Nullable<T> take null (an enum is a value type).
            if (value == null)
            {
                if (Nullable.GetUnderlyingType(targetType) != null || (!targetType.IsValueType && !targetType.IsEnum))
                    return null;
                throw new JsonSerializationException(
                    $"Cannot convert null to value type '{targetType.Name}'");
            }

            var underlying = Nullable.GetUnderlyingType(targetType);
            if (underlying != null)
                return ConvertPrimitive(value, underlying);

            // Enums before IsAssignableFrom, so only ConvertEnum's checks decide (#1515). The reader never
            // produces an enum; an exact match is a value ConvertEnum already made (the Nullable<enum> path).
            if (targetType.IsEnum)
                return value.GetType() == targetType ? value : ConvertEnum(value, targetType);

            // Direct type match
            if (targetType.IsAssignableFrom(value.GetType()))
                return value;

            var number = ConvertNumber(value, targetType);
            if (number != null)
                return number;

            // String to special types
            if (value is string s)
            {
                // RoundtripKind: "Z" stays DateTimeKind.Utc (and no zone stays Unspecified) instead of
                // being shifted to local time.
                if (targetType == typeof(DateTime))
                    return DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                if (targetType == typeof(DateTimeOffset))
                    return DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
                if (targetType == typeof(Guid))
                    return Guid.Parse(s);
                if (targetType == typeof(Uri))
                    return new Uri(s);
                if (targetType == typeof(char))
                {
                    if (s.Length == 1)
                        return s[0];
                    throw new JsonSerializationException(
                        $"Cannot convert a string of {s.Length} characters to 'Char': expected exactly one.");
                }
            }

            throw new JsonSerializationException(
                $"Cannot convert '{value.GetType().Name}' to '{targetType.Name}'. " +
                "Use Dictionary<string, object> or register a custom serializer.");
        }
    }
}
