using System;
using System.Buffers;

namespace TurboHTTP.JSON
{
    /// <summary>
    /// Abstraction over JSON serialization implementation.
    /// Allows switching between LiteJson, Newtonsoft, System.Text.Json,
    /// or any custom JSON library without changing calling code.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implementations should write directly to the provided <see cref="IBufferWriter{T}"/>
    /// without intermediate byte-array allocations wherever possible.
    /// </para>
    /// <para>
    /// The request and response helpers call the buffer-writer and sequence overloads, which let an
    /// implementation work on UTF-8 bytes without an intermediate copy. The built-in serializers
    /// (LiteJson and the <c>JsonUtility</c>-backed one) work on text, so they still allocate the JSON
    /// string in both directions. The string-based overloads remain for convenience and for code
    /// that already has a JSON string in hand.
    /// </para>
    /// </remarks>
    public interface IJsonSerializer
    {
        // ── String-based API (convenience path) ─────────────────────────────────

        /// <summary>
        /// Serialize an object to a JSON string.
        /// </summary>
        /// <exception cref="JsonSerializationException">
        /// Serialization failed due to unsupported type or circular reference.
        /// </exception>
        string Serialize<T>(T value);

        /// <summary>
        /// Serialize an object to a JSON string (non-generic).
        /// </summary>
        string Serialize(object value, Type type);

        /// <summary>
        /// Deserialize a JSON string to type <typeparamref name="T"/>.
        /// </summary>
        /// <exception cref="JsonSerializationException">
        /// Deserialization failed due to invalid JSON or type mismatch.
        /// </exception>
        T Deserialize<T>(string json);

        /// <summary>
        /// Deserialize a JSON string to an object (non-generic).
        /// </summary>
        object Deserialize(string json, Type type);

        // ── UTF-8 buffer API (used by the request and response helpers) ──────────

        /// <summary>
        /// Serialize <paramref name="value"/> as UTF-8 JSON bytes into <paramref name="output"/>.
        /// </summary>
        /// <remarks>
        /// Implementations that do not natively support <see cref="IBufferWriter{T}"/>
        /// may build the JSON string and encode it into the span the writer returns, as the
        /// built-in serializers do; writing UTF-8 directly also avoids allocating that string.
        /// </remarks>
        /// <exception cref="JsonSerializationException">
        /// Serialization failed due to unsupported type or circular reference.
        /// </exception>
        void Serialize<T>(T value, IBufferWriter<byte> output);

        /// <summary>
        /// Deserialize <typeparamref name="T"/> from a <see cref="ReadOnlySequence{T}"/>
        /// of UTF-8 encoded JSON bytes.
        /// </summary>
        /// <remarks>
        /// The sequence may span multiple segments; implementations must handle both
        /// single-segment and multi-segment inputs correctly without flattening unless
        /// the underlying parser requires a contiguous span.
        /// </remarks>
        /// <exception cref="JsonSerializationException">
        /// Deserialization failed due to invalid JSON or type mismatch.
        /// </exception>
        T Deserialize<T>(ReadOnlySequence<byte> input);
    }

    /// <summary>
    /// Exception thrown when JSON serialization or deserialization fails.
    /// </summary>
    public class JsonSerializationException : Exception
    {
        public JsonSerializationException(string message)
            : base(message) { }

        public JsonSerializationException(string message, Exception innerException)
            : base(message, innerException) { }
    }
}
