using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.WebSocket
{
    /// <summary>Typed send and receive helpers for <see cref="IWebSocketClient"/> built on an <see cref="IWebSocketMessageSerializer{T}"/>.</summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public static class WebSocketClientExtensions
    {
        /// <summary>Serializes <paramref name="message"/> and sends it as a text or binary message per the serializer's <see cref="IWebSocketMessageSerializer{T}.MessageType"/>. A text serializer that produces invalid UTF-8 fails with <see cref="WebSocketError.SerializationFailed"/>.</summary>
        public static async Task SendAsync<T>(
            this IWebSocketClient client,
            T message,
            IWebSocketMessageSerializer<T> serializer,
            CancellationToken ct = default)
        {
            if (client == null)
                throw new ArgumentNullException(nameof(client));
            if (serializer == null)
                throw new ArgumentNullException(nameof(serializer));

            var payload = serializer.Serialize(message);

            if (serializer.MessageType == WebSocketOpcode.Text)
            {
                try
                {
                    // Throws on invalid UTF-8 without decoding to a string (#1114): such bytes must not reach the wire.
                    _ = WebSocketConstants.StrictUtf8.GetCharCount(payload.Span);
                }
                catch (Exception ex)
                {
                    throw new WebSocketException(
                        WebSocketError.SerializationFailed,
                        "Typed WebSocket serializer produced invalid UTF-8 text bytes.",
                        ex);
                }

                await Utf8TextSender.SendAsync(client, payload, ct).ConfigureAwait(false);
                return;
            }

            if (serializer.MessageType == WebSocketOpcode.Binary)
            {
                await client.SendAsync(payload, ct).ConfigureAwait(false);
                return;
            }

            throw new ArgumentException(
                "Serializer MessageType must be Text or Binary.",
                nameof(serializer));
        }

        /// <summary>Receives the next message, checks that its type matches the serializer, deserializes it and disposes the raw message.</summary>
        public static async Task<T> ReceiveAsync<T>(
            this IWebSocketClient client,
            IWebSocketMessageSerializer<T> serializer,
            CancellationToken ct = default)
        {
            if (client == null)
                throw new ArgumentNullException(nameof(client));
            if (serializer == null)
                throw new ArgumentNullException(nameof(serializer));

            using var raw = await client.ReceiveAsync(ct).ConfigureAwait(false);
            ValidateMessageType(raw, serializer.MessageType);
            return serializer.Deserialize(raw);
        }

        /// <summary>Streams received messages deserialized with <paramref name="serializer"/>; each raw message is disposed after deserialization.</summary>
        public static async IAsyncEnumerable<T> ReceiveAllAsync<T>(
            this IWebSocketClient client,
            IWebSocketMessageSerializer<T> serializer,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (client == null)
                throw new ArgumentNullException(nameof(client));
            if (serializer == null)
                throw new ArgumentNullException(nameof(serializer));

            // The token goes in once (the [EnumeratorCancellation] ct already carries WithCancellation's token), and no
            // continuation is posted to the caller's SynchronizationContext (#1115).
            await foreach (var raw in client.ReceiveAllAsync(ct).ConfigureAwait(false))
            {
                using (raw)
                {
                    ValidateMessageType(raw, serializer.MessageType);
                    yield return serializer.Deserialize(raw);
                }
            }
        }

        private static void ValidateMessageType(WebSocketMessage message, WebSocketOpcode serializerType)
        {
            if (serializerType == WebSocketOpcode.Text && !message.IsText)
            {
                throw new WebSocketException(
                    WebSocketError.SerializationFailed,
                    "Expected a text WebSocket message for the configured serializer.");
            }

            if (serializerType == WebSocketOpcode.Binary && !message.IsBinary)
            {
                throw new WebSocketException(
                    WebSocketError.SerializationFailed,
                    "Expected a binary WebSocket message for the configured serializer.");
            }
        }
    }
}
