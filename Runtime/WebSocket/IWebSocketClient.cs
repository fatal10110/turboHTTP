using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Public WebSocket client surface.
    /// </summary>
    public interface IWebSocketClient : IDisposable, IAsyncDisposable
    {
        /// <summary> Event raised when the WebSocket connection is successfully established. </summary>
        event Action OnConnected;

        /// <summary> Event raised when a complete message is received. </summary>
        /// <remarks>
        /// <para>
        /// Each handler receives its own detached copy of the message (disposing it is optional).
        /// Handlers run on the receive path; a slow handler delays the following messages.
        /// </para>
        /// <para>
        /// While at least one handler is subscribed, receiving never waits for <see cref="ReceiveAsync"/>:
        /// every message is raised through this event, and the pull queue keeps only the most recent
        /// <see cref="WebSocketConnectionOptions.ReceiveQueueCapacity"/> messages for an optional
        /// <see cref="ReceiveAsync"/>/<see cref="ReceiveAllAsync"/> caller (older unread messages are
        /// discarded). Event-only consumers therefore never wait for <see cref="ReceiveAsync"/>. While a
        /// handler is still running, the next message waits in hand-off and reading from the socket
        /// (including ping/pong/close processing) pauses, so keep handlers short or post the work elsewhere.
        /// A smaller capacity reduces the memory these retained messages hold.
        /// </para>
        /// <para>
        /// With no handler subscribed, messages are queued losslessly and the puller drives backpressure:
        /// when the queue is full, reading from the socket pauses until <see cref="ReceiveAsync"/> drains it,
        /// and the keep-alive pong timeout is not charged while reading is paused.
        /// </para>
        /// </remarks>
        event Action<WebSocketMessage> OnMessage;

        /// <summary> Event raised when an error occurs during connection or message processing. </summary>
        event Action<WebSocketException> OnError;

        /// <summary> Event raised when the connection is closed. Provides the close code and reason. </summary>
        event Action<WebSocketCloseCode, string> OnClosed;

        /// <summary> Event raised when connection metrics change. </summary>
        /// <remarks>
        /// Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).
        /// The socket clients raise it on a background diagnostics worker, never on the receive loop, so a slow
        /// handler delays no frame read or Pong reply (#1480); one handler runs at a time, snapshots arrive in the
        /// order they were taken (newer ones replace those still pending while a handler runs), and none posted
        /// after close or still pending at close is raised (one the worker had already taken may still be raised
        /// once).
        /// </remarks>
        event Action<WebSocketMetrics> OnMetricsUpdated;

        /// <summary> Event raised when the physical connection quality changes (e.g. Good to Poor). </summary>
        /// <remarks>
        /// Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).
        /// Raised on the same diagnostics worker as <see cref="OnMetricsUpdated"/> (#1480); a change superseded
        /// while a handler runs is coalesced into the newest quality.
        /// </remarks>
        event Action<ConnectionQuality> OnConnectionQualityChanged;

        /// <summary> Gets the current state of the WebSocket connection. </summary>
        WebSocketState State { get; }

        /// <summary> Gets the negotiated subprotocol, or null if none. </summary>
        string SubProtocol { get; }

        /// <summary> Gets the current connection metrics. </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        WebSocketMetrics Metrics { get; }

        /// <summary> Gets a snapshot of the current connection health. </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        WebSocketHealthSnapshot Health { get; }

        /// <summary>
        /// Connects to the specified URI with the options bound by <see cref="WebSocketClient.Create"/>, or with
        /// default options for a client constructed directly.
        /// </summary>
        Task ConnectAsync(Uri uri, CancellationToken ct = default);

        /// <summary> Connects to the specified URI with custom options. </summary>
        Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default);

        /// <summary> Sends a text message. </summary>
        /// <exception cref="System.InvalidOperationException">The client has not connected yet (state None, or Connecting before the first connect completed).</exception>
        /// <exception cref="WebSocketException">With <see cref="WebSocketError.ConnectionClosed"/> and the close status when the connection is closing, closed, or being replaced by a reconnect.</exception>
        Task SendAsync(string message, CancellationToken ct = default);

        /// <summary> Sends a binary message. </summary>
        /// <exception cref="System.InvalidOperationException">The client has not connected yet (state None, or Connecting before the first connect completed).</exception>
        /// <exception cref="WebSocketException">With <see cref="WebSocketError.ConnectionClosed"/> and the close status when the connection is closing, closed, or being replaced by a reconnect.</exception>
        Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);

        /// <summary> Sends a binary message. </summary>
        /// <exception cref="System.InvalidOperationException">The client has not connected yet (state None, or Connecting before the first connect completed).</exception>
        /// <exception cref="WebSocketException">With <see cref="WebSocketError.ConnectionClosed"/> and the close status when the connection is closing, closed, or being replaced by a reconnect.</exception>
        Task SendAsync(byte[] data, CancellationToken ct = default);

        /// <summary> Receives the next message asynchronously. Throws if the connection closes. </summary>
        ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct = default);

        /// <summary> Returns an asynchronous enumerable that yields messages as they arrive. </summary>
        /// <remarks>
        /// One enumeration at a time: it holds the receive side from <c>GetAsyncEnumerator</c> until its enumerator
        /// is disposed, and <c>GetAsyncEnumerator</c> throws <see cref="System.InvalidOperationException"/> while
        /// another enumeration or a <see cref="ReceiveAsync"/> is active. Creating the sequence takes nothing.
        /// Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        IAsyncEnumerable<WebSocketMessage> ReceiveAllAsync(CancellationToken ct = default);

        /// <summary> Initiates a clean closure handshake with the server. </summary>
        Task CloseAsync(
            WebSocketCloseCode code = WebSocketCloseCode.NormalClosure,
            string reason = null,
            CancellationToken ct = default);

        /// <summary> Forcefully aborts the connection without a proper closure handshake. </summary>
        void Abort();
    }
}
