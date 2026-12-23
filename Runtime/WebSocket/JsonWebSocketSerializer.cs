using System;
using TurboHTTP.Core;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Sends and receives <typeparamref name="T"/> as JSON text messages through the project's
    /// registered JSON serializer (TurboHTTP.JSON's <c>JsonSerializer.Default</c>, reached through
    /// the JSON bridge that TurboHTTP's startup bootstrap registers), or through a serializer of its
    /// own given to the constructor.
    /// </summary>
    /// <typeparam name="T">Message type.</typeparam>
    /// <remarks>
    /// <para>
    /// There is no reflection fallback: the shape of <typeparamref name="T"/> is whatever the
    /// registered serializer supports. With the default <c>JsonUtilitySerializer</c> that is a
    /// <c>[Serializable]</c> class with public fields (nested <c>[Serializable]</c> types, arrays and
    /// <c>List&lt;T&gt;</c> fields; no properties or dictionary fields) or
    /// <c>Dictionary&lt;string, object&gt;</c>. Types the serializer rejects fail with
    /// <see cref="WebSocketError.SerializationFailed"/>: with <c>JsonUtilitySerializer</c> that is an
    /// anonymous type or a type without any serializable field (a DTO with only auto-properties).
    /// Properties of a type that also has public fields are skipped without an error (not sent, left
    /// at their defaults on receive). The reflection mapper this type used before read and wrote
    /// properties; property DTOs need public fields now, or a full serializer registered with
    /// <c>JsonSerializer.SetDefault</c>.
    /// </para>
    /// <para>
    /// Failures of either direction are thrown as <see cref="WebSocketException"/> with
    /// <see cref="WebSocketError.SerializationFailed"/>, the serializer's exception as the inner
    /// exception. A JSON <c>null</c> payload deserializes to <c>null</c>. The instance is stateless
    /// and may be shared between connections and threads; with a serializer of its own, when that
    /// serializer may be.
    /// </para>
    /// <para>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</para>
    /// </remarks>
    public sealed class JsonWebSocketSerializer<T> : IWebSocketMessageSerializer<T>
        where T : class
    {
        // Both set or both null (the registered serializer).
        private readonly Func<T, string> _serialize;
        private readonly Func<string, T> _deserialize;

        /// <summary>Uses the project's registered JSON serializer.</summary>
        public JsonWebSocketSerializer()
        {
        }

        /// <summary>
        /// Uses the given serializer instead of the project's registered one, so the socket protocol can
        /// have its own JSON settings. No JSON serializer needs to be registered.
        /// </summary>
        /// <param name="serialize">Returns the JSON text of a message.</param>
        /// <param name="deserialize">Returns the message for a JSON text.</param>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        /// <example>
        /// With a TurboHTTP.JSON serializer instance (<c>IJsonSerializer</c>):
        /// <code>
        /// var chat = new JsonWebSocketSerializer&lt;ChatMessage&gt;(
        ///     message => json.Serialize(message),
        ///     text => json.Deserialize&lt;ChatMessage&gt;(text));
        /// </code>
        /// </example>
        public JsonWebSocketSerializer(Func<T, string> serialize, Func<string, T> deserialize)
        {
            _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
            _deserialize = deserialize ?? throw new ArgumentNullException(nameof(deserialize));
        }

        /// <summary>
        /// JSON is sent as text messages.
        /// </summary>
        public WebSocketOpcode MessageType => WebSocketOpcode.Text;

        /// <summary>
        /// Serializes <paramref name="message"/> to UTF-8 JSON.
        /// </summary>
        /// <exception cref="WebSocketException">
        /// <see cref="WebSocketError.SerializationFailed"/> when the serializer fails, or when none was
        /// given to the constructor and no JSON serializer is registered.
        /// </exception>
        public ReadOnlyMemory<byte> Serialize(T message)
        {
            try
            {
                string json = _serialize != null
                    ? _serialize(message)
                    : ProjectJsonBridge.Serialize(
                        message,
                        typeof(T),
                        requiredBy: "WebSocket JSON serialization");

                return WebSocketConstants.StrictUtf8.GetBytes(json ?? string.Empty);
            }
            catch (Exception ex)
            {
                throw new WebSocketException(
                    WebSocketError.SerializationFailed,
                    "Failed to serialize WebSocket payload to JSON.",
                    ex);
            }
        }

        /// <summary>
        /// Deserializes a received message to <typeparamref name="T"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="raw"/> is null.</exception>
        /// <exception cref="WebSocketException">
        /// <see cref="WebSocketError.SerializationFailed"/> when the payload is not valid UTF-8 or
        /// JSON, the serializer cannot map it to <typeparamref name="T"/>, or none was given to the
        /// constructor and no JSON serializer is registered.
        /// </exception>
        public T Deserialize(WebSocketMessage raw)
        {
            if (raw == null)
                throw new ArgumentNullException(nameof(raw));

            try
            {
                string json = ExtractJson(raw);
                if (_deserialize != null)
                    return _deserialize(json);

                object result = ProjectJsonBridge.Deserialize(
                    json,
                    typeof(T),
                    requiredBy: "WebSocket JSON deserialization");

                if (result == null)
                    return null;
                if (result is T typed)
                    return typed;

                throw new InvalidOperationException(
                    "The registered JSON serializer returned '" + result.GetType().Name
                    + "' for '" + typeof(T).Name + "'.");
            }
            catch (Exception ex)
            {
                throw new WebSocketException(
                    WebSocketError.SerializationFailed,
                    "Failed to deserialize WebSocket JSON payload.",
                    ex);
            }
        }

        private static string ExtractJson(WebSocketMessage raw)
        {
            if (raw.IsText && raw.Text != null)
                return raw.Text;

            if (raw.Length == 0)
                return string.Empty;

            return WebSocketConstants.StrictUtf8.GetString(raw.Data.Span);
        }
    }
}
