using System;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Reconnect notifications of a WebSocket client that can re-establish its connection. It is separate from
    /// <see cref="IWebSocketClient"/>, so probe a client for it:
    /// <c>if (client is IWebSocketReconnectEvents reconnect) reconnect.OnReconnected += ...;</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="ResilientWebSocketClient"/> implements it, so the client
    /// <see cref="WebSocketClient.Create(WebSocketConnectionOptions, IWebSocketTransport)"/> returns for an enabled
    /// <see cref="WebSocketConnectionOptions.ReconnectPolicy"/> does too. A wrapper around an
    /// <see cref="IWebSocketClient"/> implements it to forward the events of the client it wraps; such a wrapper
    /// may implement it whatever it wraps, so a successful probe does not promise that the client reconnects.
    /// </remarks>
    public interface IWebSocketReconnectEvents
    {
        /// <summary>Raised before each reconnect attempt with the 1-based attempt number and the delay before it.</summary>
        event Action<int, TimeSpan> OnReconnecting;

        /// <summary>Raised when a reconnect attempt has opened a new connection.</summary>
        event Action OnReconnected;
    }
}
