using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Sends a text message from its UTF-8 bytes, without a string in between (#1114). Internal: a new member on
    /// <see cref="IWebSocketClient"/> would break its implementers.
    /// </summary>
    internal interface IUtf8TextSender
    {
        /// <summary>
        /// Sends <paramref name="utf8Text"/> as one text message. The caller has checked that it is valid UTF-8
        /// (RFC 6455 section 5.6). The bytes are copied before the call returns, so the caller may reuse its buffer
        /// while the send is pending. Failures are those of
        /// <see cref="IWebSocketClient.SendAsync(string, CancellationToken)"/>.
        /// </summary>
        Task SendUtf8TextAsync(ReadOnlyMemory<byte> utf8Text, CancellationToken ct);
    }

    internal static class Utf8TextSender
    {
        /// <summary>
        /// Sends valid UTF-8 through <paramref name="client"/>'s <see cref="IUtf8TextSender"/>, or as a string when the
        /// client is an <see cref="IWebSocketClient"/> of the application that has none.
        /// </summary>
        public static Task SendAsync(IWebSocketClient client, ReadOnlyMemory<byte> utf8Text, CancellationToken ct)
        {
            return client is IUtf8TextSender sender
                ? sender.SendUtf8TextAsync(utf8Text, ct)
                : client.SendAsync(WebSocketConstants.StrictUtf8.GetString(utf8Text.Span), ct);
        }
    }
}
