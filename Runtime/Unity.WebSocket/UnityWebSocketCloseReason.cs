using TurboHTTP.WebSocket;

namespace TurboHTTP.Unity.WebSocket
{
    /// <summary>
    /// Why a <see cref="UnityWebSocketClient"/> connection ended: the close code and its description. It says
    /// nothing about the component state that led to the close (disconnect, pause, disable).
    /// </summary>
    public readonly struct UnityWebSocketCloseReason
    {
        private readonly string _description;

        internal UnityWebSocketCloseReason(WebSocketCloseCode code, string description)
        {
            Code = code;
            _description = description;
        }

        /// <summary>
        /// The close code; <see cref="WebSocketCloseCode.AbnormalClosure"/> when the connection ended without a
        /// closing handshake.
        /// </summary>
        public WebSocketCloseCode Code { get; }

        /// <summary>
        /// The close description, or an empty string when there is none; never null. It can be text the server
        /// sent, so treat it as untrusted input and do not show it to end users (RFC 6455 section 5.5.1); it is
        /// meant for debugging.
        /// </summary>
        public string Description => _description ?? string.Empty;
    }
}
