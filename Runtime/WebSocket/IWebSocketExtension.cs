using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Message-level extension transform contract for the WebSocket pipeline.
    /// </summary>
    /// <remarks>
    /// <para>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</para>
    /// <para>Lifetime: the connection calls the registered factory once per connection attempt, so each instance
    /// serves one connection and starts with no state from an earlier one. While connecting, on the connecting
    /// thread and before either transform runs: <see cref="IWebSocketLimitAwareExtension.ApplyMessageLimit"/> (when
    /// implemented), <see cref="BuildOffers"/>, then <see cref="AcceptNegotiation"/>. An instance the server did not
    /// select, or that a failed negotiation discarded, is disposed without <see cref="Reset"/>.</para>
    /// <para>Threading: <see cref="TransformOutbound"/> runs on the sending caller's thread under the connection's
    /// message lock (one outbound message at a time); <see cref="TransformInbound"/> runs on the receive loop (one
    /// inbound message at a time). The two can run concurrently on the same instance, so state used by both
    /// directions needs its own synchronization; state used by one direction only does not. <see cref="Reset"/>
    /// and <see cref="IDisposable.Dispose"/> run once neither transform is running and none will start.</para>
    /// <para>Exceptions: an exception from <see cref="TransformInbound"/> fails the connection; throw a
    /// <see cref="WebSocketException"/> with <see cref="WebSocketError.DecompressedMessageTooLarge"/> (close code
    /// 1009) or <see cref="WebSocketError.DecompressionFailed"/> (close code 1007) for a message the extension cannot
    /// process. An exception from <see cref="TransformOutbound"/> fails that send; a
    /// <see cref="WebSocketError.CompressionFailed"/> or <see cref="WebSocketError.ProtocolViolation"/> error, or an
    /// exception other than <see cref="WebSocketException"/>, <see cref="ArgumentException"/> or
    /// <see cref="OperationCanceledException"/>, also aborts the connection. An <see cref="ArgumentException"/>, an
    /// <see cref="OperationCanceledException"/> or a <see cref="WebSocketException"/> with any other error fails
    /// only that send and leaves the connection open.</para>
    /// </remarks>
    public interface IWebSocketExtension : IDisposable
    {
        /// <summary>Extension name, matching the token it negotiates (for example <c>permessage-deflate</c>). Read on any thread; must not change.</summary>
        string Name { get; }

        /// <summary>RSV bits this extension may set (0x40 RSV1, 0x20 RSV2, 0x10 RSV3). Negotiation fails for bits outside 0x70 or bits another negotiated extension already claims. Read on any thread; must not change.</summary>
        byte RsvBitMask { get; }

        /// <summary>Offers to send in the <c>Sec-WebSocket-Extensions</c> request header, in preference order; null or empty offers nothing. Called once while connecting.</summary>
        IReadOnlyList<WebSocketExtensionOffer> BuildOffers();

        /// <summary>Called with the parameters the server accepted for this extension; return <see langword="false"/> to reject them, which fails the negotiation. Called at most once while connecting, before either transform.</summary>
        bool AcceptNegotiation(WebSocketExtensionParameters serverParams);

        /// <summary>
        /// Transforms an outbound data message payload before framing. Runs on the sending caller's thread under
        /// the connection's message lock, possibly concurrently with <see cref="TransformInbound"/>.
        /// </summary>
        /// <param name="payload">The message payload (or the previous extension's output); valid only during the call: do not keep it.</param>
        /// <param name="opcode">The message opcode (<see cref="WebSocketOpcode.Text"/> or <see cref="WebSocketOpcode.Binary"/>).</param>
        /// <param name="rsvBits">Set to the RSV bits for the message, within <see cref="RsvBitMask"/> (0 for none).</param>
        /// <returns>
        /// <see langword="null"/> to send <paramref name="payload"/> unchanged; otherwise a buffer whose
        /// <see cref="IMemoryOwner{T}.Memory"/> is the transformed payload. Ownership passes to the connection, which
        /// disposes it exactly once after the message is written or fails; the extension must not use it afterwards.
        /// </returns>
        IMemoryOwner<byte> TransformOutbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, out byte rsvBits);

        /// <summary>
        /// Transforms an inbound assembled data message whose RSV bits include this extension's mask. Runs on the
        /// receive loop, possibly concurrently with <see cref="TransformOutbound"/>.
        /// </summary>
        /// <param name="payload">The assembled payload (or the next extension's output); valid only during the call: do not keep it.</param>
        /// <param name="opcode">The message opcode (<see cref="WebSocketOpcode.Text"/> or <see cref="WebSocketOpcode.Binary"/>).</param>
        /// <param name="rsvBits">The message's RSV bits not yet consumed by an extension applied before this one.</param>
        /// <returns>
        /// <see langword="null"/> to keep <paramref name="payload"/>; otherwise a buffer whose
        /// <see cref="IMemoryOwner{T}.Memory"/> is the transformed payload. Ownership passes to the connection, which
        /// disposes it exactly once; the extension must not use it afterwards. A result over the connection's
        /// MaxMessageSize fails the connection with <see cref="WebSocketError.DecompressedMessageTooLarge"/>, but
        /// only after the transform produced it: bound the output while producing it (see
        /// <see cref="IWebSocketLimitAwareExtension"/>). Only TurboHTTP's internal pooled owner is handed to the
        /// application without a copy; any other owner is copied into a pooled buffer and then disposed.
        /// </returns>
        IMemoryOwner<byte> TransformInbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, byte rsvBits);

        /// <summary>
        /// Clears any state the extension keeps between messages. The connection calls it once, when it releases
        /// its negotiated extensions after the connection closed, failed or was disposed: after the last transform
        /// returned and immediately before <see cref="IDisposable.Dispose"/>. It is not called between messages (an
        /// extension that drops per-message state does so inside its transforms) and not for instances that were
        /// never negotiated. An exception it throws is ignored and <see cref="IDisposable.Dispose"/> still runs.
        /// </summary>
        void Reset();
    }

    /// <summary>
    /// Optional companion to <see cref="IWebSocketExtension"/> that receives the connection's message size limit
    /// before negotiation, so a size-changing extension (for example a decompressor) can bound its output while it
    /// produces it instead of relying on the connection's check after the transform returned.
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public interface IWebSocketLimitAwareExtension : IWebSocketExtension
    {
        /// <summary>
        /// Called once by the connection right after the factory created the extension, on the connecting thread,
        /// before <see cref="IWebSocketExtension.BuildOffers"/> and before either transform can run (the receive loop
        /// has not started, so a plain field write is visible to it). An exception thrown here fails the connect:
        /// the connection disposes this instance and every extension already created for it, without
        /// <see cref="IWebSocketExtension.Reset"/>.
        /// </summary>
        /// <param name="maxMessageSize">The connection's effective MaxMessageSize in bytes (positive): the largest
        /// message the connection accepts, so an inbound transform result larger than this fails the connection.</param>
        void ApplyMessageLimit(int maxMessageSize);
    }

    /// <summary>
    /// Structured extension offer used to build Sec-WebSocket-Extensions header values.
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public readonly struct WebSocketExtensionOffer
    {
        private readonly IReadOnlyDictionary<string, string> _parameters;

        /// <summary>Creates an offer for <paramref name="extensionToken"/> with optional parameters (a null value sends the parameter name alone). Throws <see cref="ArgumentException"/> when the token is not a valid HTTP token.</summary>
        public WebSocketExtensionOffer(string extensionToken, IReadOnlyDictionary<string, string> parameters = null)
        {
            if (!IsValidToken(extensionToken))
            {
                throw new ArgumentException(
                    "Extension token must be a valid HTTP token.",
                    nameof(extensionToken));
            }

            ExtensionToken = extensionToken;
            _parameters = parameters ?? new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The extension token.</summary>
        public string ExtensionToken { get; }

        /// <summary>Extension parameters; a null value is a parameter without a value.</summary>
        public IReadOnlyDictionary<string, string> Parameters => _parameters;

        /// <summary>Formats the offer as one <c>Sec-WebSocket-Extensions</c> element: the token followed by <c>; name[=value]</c> parameters, quoting values that are not tokens.</summary>
        public string ToHeaderValue()
        {
            var builder = new StringBuilder(64);
            builder.Append(ExtensionToken);

            foreach (var parameter in _parameters)
            {
                if (!IsValidToken(parameter.Key))
                {
                    throw new FormatException("Extension parameter name is not a valid token: " + parameter.Key);
                }

                builder.Append("; ");
                builder.Append(parameter.Key);

                if (parameter.Value == null)
                    continue;

                builder.Append('=');
                AppendParameterValue(builder, parameter.Value);
            }

            return builder.ToString();
        }

        /// <summary>Returns <see cref="ToHeaderValue"/>.</summary>
        public override string ToString()
        {
            return ToHeaderValue();
        }

        private static void AppendParameterValue(StringBuilder builder, string value)
        {
            if (value.Length == 0)
            {
                builder.Append("\"\"");
                return;
            }

            bool needsQuotes = false;
            for (int i = 0; i < value.Length; i++)
            {
                if (!IsTokenChar(value[i]))
                {
                    needsQuotes = true;
                    break;
                }
            }

            if (!needsQuotes)
            {
                builder.Append(value);
                return;
            }

            builder.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '"' || c == '\\')
                    builder.Append('\\');

                builder.Append(c);
            }

            builder.Append('"');
        }

        internal static bool IsValidToken(string token)
        {
            if (string.IsNullOrEmpty(token))
                return false;

            for (int i = 0; i < token.Length; i++)
            {
                if (!IsTokenChar(token[i]))
                    return false;
            }

            return true;
        }

        // RFC 9110 section 5.6.2 tchar: the one table shared by the HTTP stack and the WebSocket token checks
        // (extension offers, sub-protocols in the handshake and the options, #1134).
        internal static bool IsTokenChar(char c) => HttpFieldSyntax.IsTokenChar(c);
    }

    /// <summary>
    /// Parsed extension entry from Sec-WebSocket-Extensions negotiation.
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public sealed class WebSocketExtensionParameters
    {
        private readonly IReadOnlyDictionary<string, string> _parameters;

        /// <summary>Creates the parameters a server accepted for <paramref name="extensionToken"/>.</summary>
        public WebSocketExtensionParameters(string extensionToken, IReadOnlyDictionary<string, string> parameters)
        {
            if (!WebSocketExtensionOffer.IsValidToken(extensionToken))
            {
                throw new ArgumentException(
                    "Extension token must be a valid HTTP token.",
                    nameof(extensionToken));
            }

            ExtensionToken = extensionToken;
            _parameters = parameters ?? new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The extension token.</summary>
        public string ExtensionToken { get; }

        /// <summary>Extension parameters; a null value is a parameter without a value.</summary>
        public IReadOnlyDictionary<string, string> Parameters => _parameters;

        /// <summary>Parses one <c>Sec-WebSocket-Extensions</c> element. Throws <see cref="FormatException"/> for malformed input.</summary>
        public static WebSocketExtensionParameters Parse(string headerValue)
        {
            if (string.IsNullOrWhiteSpace(headerValue))
                throw new FormatException("Extension header value is empty.");

            int index = 0;
            SkipOws(headerValue, ref index);
            string extensionToken = ReadToken(headerValue, ref index, "extension token");
            SkipOws(headerValue, ref index);

            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            while (index < headerValue.Length)
            {
                if (headerValue[index] != ';')
                    throw new FormatException("Expected ';' before extension parameter list.");

                index++;
                SkipOws(headerValue, ref index);

                string name = ReadToken(headerValue, ref index, "parameter name");
                SkipOws(headerValue, ref index);

                string value = null;
                if (index < headerValue.Length && headerValue[index] == '=')
                {
                    index++;
                    SkipOws(headerValue, ref index);
                    value = ReadParameterValue(headerValue, ref index);
                    SkipOws(headerValue, ref index);
                }

                if (parameters.ContainsKey(name))
                    throw new FormatException("Duplicate extension parameter: " + name);

                parameters[name] = value;
            }

            return new WebSocketExtensionParameters(extensionToken, parameters);
        }

        private static void SkipOws(string value, ref int index)
        {
            while (index < value.Length)
            {
                char c = value[index];
                if (c != ' ' && c != '\t')
                    break;

                index++;
            }
        }

        private static string ReadToken(string value, ref int index, string tokenName)
        {
            int start = index;
            while (index < value.Length && WebSocketExtensionOffer.IsTokenChar(value[index]))
                index++;

            if (index == start)
                throw new FormatException("Expected " + tokenName + ".");

            return value.Substring(start, index - start);
        }

        private static string ReadParameterValue(string value, ref int index)
        {
            if (index >= value.Length)
                throw new FormatException("Expected extension parameter value.");

            if (value[index] == '"')
                return ReadQuotedValue(value, ref index);

            return ReadToken(value, ref index, "parameter value");
        }

        private static string ReadQuotedValue(string value, ref int index)
        {
            if (value[index] != '"')
                throw new FormatException("Expected quoted-string value.");

            index++; // opening DQUOTE
            var builder = new StringBuilder();

            while (index < value.Length)
            {
                char c = value[index++];

                if (c == '"')
                    return builder.ToString();

                if (c == '\\')
                {
                    if (index >= value.Length)
                        throw new FormatException("Invalid quoted-string escape sequence.");

                    builder.Append(value[index++]);
                    continue;
                }

                if (c < 0x20 && c != '\t')
                    throw new FormatException("Quoted-string contains an invalid control character.");

                builder.Append(c);
            }

            throw new FormatException("Unterminated quoted-string value.");
        }
    }
}
