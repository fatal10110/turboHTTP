using System;
using System.Buffers;
using Stj = System.Text.Json;

namespace TurboHTTP.JSON.SystemTextJson
{
    /// <summary>
    /// <see cref="IJsonSerializer"/> backed by <c>System.Text.Json</c>. Opt-in: the assembly
    /// <c>TurboHTTP.JSON.SystemTextJson</c> compiles only when the project defines
    /// <c>TURBOHTTP_USE_SYSTEM_TEXT_JSON</c> (set it in Player Settings after adding
    /// <c>System.Text.Json.dll</c> and its dependencies to the project) or installs the UPM package
    /// <c>org.nuget.system.text.json</c> 8.0.0 or newer, whose versionDefines entry sets the define for
    /// this assembly. Nothing registers it: install it with
    /// <c>JsonSerializer.SetDefault(new SystemTextJsonSerializer(options))</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Errors.</b> Every serializer failure (invalid JSON, a value that does not convert to the
    /// target type, an unsupported type, missing type metadata, trailing data after the JSON value)
    /// throws <see cref="JsonSerializationException"/> with the <c>System.Text.Json</c> exception as
    /// <see cref="Exception.InnerException"/>. The message names the type only, never the payload.
    /// A <see langword="null"/> argument the caller passes where a value is required throws
    /// <see cref="ArgumentNullException"/>.
    /// </para>
    /// <para>
    /// <b>Input.</b> One leading UTF-8 byte-order mark (U+FEFF) is ignored (RFC 8259 section 8.1),
    /// like <c>LiteJsonSerializer</c>. Nesting is bounded by
    /// <see cref="Stj.JsonSerializerOptions.MaxDepth"/> (64 when left at 0). The adapter adds no size limit of
    /// its own: a buffered response body is capped by <c>UHttpClientOptions.MaxBufferedResponseBodySize</c>
    /// (100 MB by default) before it reaches the serializer.
    /// </para>
    /// <para>
    /// <b>IL2CPP / AOT.</b> Without a <see cref="Stj.JsonSerializerOptions.TypeInfoResolver"/>,
    /// <c>System.Text.Json</c> reads and writes types through reflection, which a High managed
    /// stripping level can strip and which needs generic instantiations IL2CPP may not have generated.
    /// For IL2CPP players pass options whose <c>TypeInfoResolver</c> is a source-generated
    /// <c>JsonSerializerContext</c> covering every type you send or receive. This adapter adds no
    /// reflection of its own.
    /// </para>
    /// <para>
    /// <b>Threading.</b> Instances are immutable and safe to share across threads. The options are
    /// used as given; <c>System.Text.Json</c> makes them read-only on first use.
    /// </para>
    /// </remarks>
    public sealed class SystemTextJsonSerializer : IJsonSerializer
    {
        private readonly Stj.JsonSerializerOptions _options;

        /// <summary>Creates an adapter with default <see cref="Stj.JsonSerializerOptions"/>.</summary>
        public SystemTextJsonSerializer()
            : this(null)
        {
        }

        /// <summary>Creates an adapter that serializes with <paramref name="options"/>.</summary>
        /// <param name="options">
        /// Serializer options, or <see langword="null"/> for defaults. Under IL2CPP set
        /// <see cref="Stj.JsonSerializerOptions.TypeInfoResolver"/> to a source-generated context.
        /// </param>
        public SystemTextJsonSerializer(Stj.JsonSerializerOptions options)
        {
            _options = options ?? new Stj.JsonSerializerOptions();
        }

        /// <summary>The options every call passes to <c>System.Text.Json</c>.</summary>
        public Stj.JsonSerializerOptions Options => _options;

        /// <inheritdoc />
        public string Serialize<T>(T value)
        {
            try
            {
                return Stj.JsonSerializer.Serialize(value, _options);
            }
            catch (Exception ex) when (IsSerializerFailure(ex))
            {
                throw SerializeFailed(typeof(T), ex);
            }
        }

        /// <inheritdoc />
        public string Serialize(object value, Type type)
        {
            if (type == null)
                throw new ArgumentNullException(nameof(type));
            try
            {
                return Stj.JsonSerializer.Serialize(value, type, _options);
            }
            catch (Exception ex) when (IsSerializerFailure(ex))
            {
                throw SerializeFailed(type, ex);
            }
        }

        /// <inheritdoc />
        public T Deserialize<T>(string json)
        {
            json = RequireText(json);
            try
            {
                return Stj.JsonSerializer.Deserialize<T>(json, _options);
            }
            catch (Exception ex) when (IsSerializerFailure(ex))
            {
                throw DeserializeFailed(typeof(T), ex);
            }
        }

        /// <inheritdoc />
        public object Deserialize(string json, Type type)
        {
            if (type == null)
                throw new ArgumentNullException(nameof(type));
            json = RequireText(json);
            try
            {
                return Stj.JsonSerializer.Deserialize(json, type, _options);
            }
            catch (Exception ex) when (IsSerializerFailure(ex))
            {
                throw DeserializeFailed(type, ex);
            }
        }

        /// <inheritdoc />
        /// <remarks>
        /// Writes through a <see cref="Stj.Utf8JsonWriter"/> straight into <paramref name="output"/>
        /// (encoder, indentation and depth from <see cref="Options"/>). When it throws,
        /// <paramref name="output"/> may hold a partial document: discard it.
        /// </remarks>
        public void Serialize<T>(T value, IBufferWriter<byte> output)
        {
            if (output == null)
                throw new ArgumentNullException(nameof(output));
            try
            {
                using (var writer = new Stj.Utf8JsonWriter(output, WriterOptions()))
                {
                    Stj.JsonSerializer.Serialize(writer, value, _options);
                    writer.Flush();
                }
            }
            catch (Exception ex) when (IsSerializerFailure(ex))
            {
                throw SerializeFailed(typeof(T), ex);
            }
        }

        /// <inheritdoc />
        /// <remarks>
        /// Reads the segments in place with a <see cref="Stj.Utf8JsonReader"/> (no flattening) and
        /// rejects anything but whitespace after the JSON value.
        /// </remarks>
        public T Deserialize<T>(ReadOnlySequence<byte> input)
        {
            input = SkipUtf8Bom(input);
            if (input.IsEmpty)
                throw new JsonSerializationException("JSON input is empty");
            try
            {
                var reader = new Stj.Utf8JsonReader(input, ReaderOptions());
                var result = Stj.JsonSerializer.Deserialize<T>(ref reader, _options);
                // Deserialize(ref reader) stops after the first value; the string overloads reject
                // trailing data, so this path does too (Read throws on anything but whitespace).
                if (reader.Read())
                    throw new JsonSerializationException(
                        "System.Text.Json could not deserialize " + TypeName(typeof(T)) + ": trailing data after the JSON value");
                return result;
            }
            catch (Exception ex) when (IsSerializerFailure(ex))
            {
                throw DeserializeFailed(typeof(T), ex);
            }
        }

        private Stj.JsonWriterOptions WriterOptions() => new Stj.JsonWriterOptions
        {
            Encoder = _options.Encoder,
            Indented = _options.WriteIndented,
            MaxDepth = _options.MaxDepth,
        };

        private Stj.JsonReaderOptions ReaderOptions() => new Stj.JsonReaderOptions
        {
            AllowTrailingCommas = _options.AllowTrailingCommas,
            CommentHandling = _options.ReadCommentHandling,
            MaxDepth = _options.MaxDepth,
        };

        private static string RequireText(string json)
        {
            if (string.IsNullOrEmpty(json))
                throw new JsonSerializationException("JSON string is null or empty");
            if (json[0] == '\uFEFF')
                json = json.Substring(1);
            return json;
        }

        private static ReadOnlySequence<byte> SkipUtf8Bom(ReadOnlySequence<byte> input)
        {
            if (input.Length < 3)
                return input;
            Span<byte> head = stackalloc byte[3];
            input.Slice(0, 3).CopyTo(head);
            return head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? input.Slice(3) : input;
        }

        // The exceptions System.Text.Json documents for bad input, unsupported types and missing
        // metadata. Anything else (OutOfMemoryException, a caller's own exception) propagates as is.
        private static bool IsSerializerFailure(Exception ex) =>
            ex is Stj.JsonException
            || ex is NotSupportedException
            || ex is InvalidOperationException
            || ex is ArgumentException;

        private static JsonSerializationException SerializeFailed(Type type, Exception inner) =>
            new JsonSerializationException("System.Text.Json could not serialize " + TypeName(type), inner);

        private static JsonSerializationException DeserializeFailed(Type type, Exception inner) =>
            new JsonSerializationException("System.Text.Json could not deserialize " + TypeName(type), inner);

        private static string TypeName(Type type) => type.FullName ?? type.Name;
    }
}
