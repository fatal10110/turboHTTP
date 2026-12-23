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
        /// <remarks>
        /// <para>
        /// Raised before the task of the <c>ConnectAsync</c> call completes, and possibly on the stack of that call.
        /// </para>
        /// <para>
        /// <see cref="WebSocketClient"/> raises the first <see cref="OnMessage"/> of the connection, and the
        /// <see cref="OnClosed"/> of a connection that the server closes or that fails, however early, only after
        /// the handlers of this event returned. <see cref="OnClosed"/> can come earlier only when the application
        /// itself ends the connection (<see cref="CloseAsync"/>, <see cref="Abort"/> or a new <c>ConnectAsync</c>)
        /// before they returned. <see cref="OnError"/> is not ordered against this event. No message is delivered
        /// while a handler runs, so a handler must not block on <see cref="ReceiveAsync"/>; awaiting it is fine.
        /// </para>
        /// <para>
        /// <see cref="ResilientWebSocketClient"/> never raises <see cref="OnClosed"/> while a handler of this event
        /// runs, nor this event after <see cref="OnClosed"/>: a session that ends before this event could be raised
        /// raises <see cref="OnClosed"/> alone. Its <see cref="OnMessage"/> is not ordered against this event.
        /// </para>
        /// </remarks>
        event Action OnConnected;

        /// <summary> Event raised when a complete message is received. </summary>
        /// <remarks>
        /// <para>
        /// The handlers receive a detached copy of the message, one for all of them, which they may keep (disposing it
        /// is optional). Handlers run on the receive path; a slow handler delays the following messages.
        /// </para>
        /// <para>
        /// With <see cref="WebSocketConnectionOptions.DeliverPooledMessages"/> set there is no copy: the handlers
        /// receive the pooled message itself, and its <see cref="WebSocketMessage.Data"/> is valid only until they
        /// return. A handler that needs the payload longer, or after an <c>await</c>, must copy it
        /// (<see cref="WebSocketMessage.CreateDetachedCopy"/>). In this mode a message received while a handler is
        /// subscribed does not enter the pull queue described below before the first <see cref="ReceiveAsync"/> or
        /// <see cref="ReceiveAllAsync"/> read, so no receive returns it. Messages received before the first
        /// subscription are queued and stay there until a receive takes them: subscribe before <c>ConnectAsync</c> so
        /// that none are.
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
        /// <para>
        /// Never raised on the stack of the <c>ConnectAsync</c> call. See <see cref="OnConnected"/> for the order of
        /// the two events.
        /// </para>
        /// </remarks>
        event Action<WebSocketMessage> OnMessage;

        /// <summary> Event raised when an error occurs during connection or message processing. </summary>
        /// <remarks>
        /// <see cref="WebSocketClient"/> raises it for a failed connect as it does <see cref="OnClosed"/>: never on
        /// the stack of the <c>ConnectAsync</c> call, and before that call's task completes.
        /// </remarks>
        event Action<WebSocketException> OnError;

        /// <summary> Event raised when the connection is closed. Provides the close code and reason. </summary>
        /// <remarks>
        /// <para>
        /// Raised after the last <see cref="OnMessage"/> of the connection when a message handler is subscribed. A
        /// connection that the server closes right after the opening handshake raises it after the handlers of
        /// <see cref="OnConnected"/> returned, never on the stack of the <c>ConnectAsync</c> call; that call
        /// succeeds, and its task may complete before or after this event.
        /// </para>
        /// <para>
        /// <see cref="WebSocketClient"/> also raises it, once, for a connect attempt that fails or is canceled: on a
        /// thread-pool thread, never on the stack of the <c>ConnectAsync</c> call, and before that call's task
        /// completes. (<see cref="Abort"/> raises it itself, before it returns, also for a connect in progress.) A
        /// call rejected for its arguments, its options or the client's state starts no attempt and raises nothing.
        /// </para>
        /// <para>
        /// An attempt may raise none when another <c>ConnectAsync</c> replaces it before this event is raised, such as
        /// one made from an <see cref="OnError"/> handler, or when the client is disposed during the attempt.
        /// Reconnect from this event, not from <see cref="OnError"/>.
        /// </para>
        /// <para>
        /// A handler may call <c>ConnectAsync</c> to reconnect: this event of the new attempt never nests inside the
        /// handler that started it, however fast it fails or closes. It should not block on the returned task, it
        /// should limit or delay its attempts, and the events of the new attempt may be raised on another thread
        /// before the handler returns.
        /// </para>
        /// <para>
        /// <see cref="ResilientWebSocketClient"/> raises it only when the session ends for good, not for each lost
        /// connection or failed reconnect attempt; a failed initial connect is reported by the
        /// <c>ConnectAsync</c> task alone.
        /// </para>
        /// </remarks>
        event Action<WebSocketCloseCode, string> OnClosed;

        /// <summary> Event raised when connection metrics change. </summary>
        /// <remarks>
        /// Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).
        /// The socket clients raise it on a background diagnostics worker, never on the receive loop, so a slow
        /// handler delays no frame read or Pong reply (#1480); one handler runs at a time, snapshots arrive in the
        /// order they were taken (newer ones replace those still pending while a handler runs), and none posted
        /// after close or still pending at close is raised (one the worker had already taken may still be raised
        /// once). Never raised when <see cref="WebSocketConnectionOptions.EnableMetrics"/> is off.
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
        /// <remarks>
        /// Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).
        /// Returns <c>default</c> (every counter and duration zero) when
        /// <see cref="WebSocketConnectionOptions.EnableMetrics"/> is off.
        /// </remarks>
        WebSocketMetrics Metrics { get; }

        /// <summary> Gets a snapshot of the current connection health. </summary>
        /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
        WebSocketHealthSnapshot Health { get; }

        /// <summary>
        /// Connects to the specified URI with the options bound by <see cref="WebSocketClient.Create"/>, or with
        /// default options for a client constructed directly.
        /// </summary>
        /// <remarks>
        /// A failure is reported by the returned task. <see cref="WebSocketClient"/> raises <see cref="OnError"/> and
        /// <see cref="OnClosed"/> for a failed attempt before the task completes, never on the stack of this call;
        /// see <see cref="OnClosed"/> for reconnecting from its handler.
        /// </remarks>
        Task ConnectAsync(Uri uri, CancellationToken ct = default);

        /// <summary> Connects to the specified URI with custom options. </summary>
        /// <remarks> Reports a failure as <see cref="ConnectAsync(Uri, CancellationToken)"/> does. </remarks>
        Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default);

        /// <summary> Sends a text message. </summary>
        /// <remarks>
        /// The work of a send is not moved to another thread: UTF-8 encoding, compression (with permessage-deflate
        /// negotiated) and masking run on the calling thread until the send first has to wait, for another send or for a
        /// stream write, and all of it does when nothing waits. The time grows with the message, so do not send large
        /// messages from the Unity main thread; call this from a thread-pool thread instead.
        /// </remarks>
        /// <exception cref="System.InvalidOperationException">The client has not connected yet (state None, or Connecting before the first connect completed).</exception>
        /// <exception cref="WebSocketException">With <see cref="WebSocketError.ConnectionClosed"/> and the close status when the connection is closing, closed, or being replaced by a reconnect.</exception>
        Task SendAsync(string message, CancellationToken ct = default);

        /// <summary> Sends a binary message. </summary>
        /// <remarks>
        /// The work of a send is not moved to another thread: compression (with permessage-deflate negotiated) and
        /// masking run on the calling thread until the send first has to wait, for another send or for a stream write,
        /// and all of it does when nothing waits. The time grows with the message, so do not send large messages from the
        /// Unity main thread; call this from a thread-pool thread instead.
        /// </remarks>
        /// <exception cref="System.InvalidOperationException">The client has not connected yet (state None, or Connecting before the first connect completed).</exception>
        /// <exception cref="WebSocketException">With <see cref="WebSocketError.ConnectionClosed"/> and the close status when the connection is closing, closed, or being replaced by a reconnect.</exception>
        Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);

        /// <summary> Sends a binary message. </summary>
        /// <remarks>
        /// The work of a send is not moved to another thread: compression (with permessage-deflate negotiated) and
        /// masking run on the calling thread until the send first has to wait, for another send or for a stream write,
        /// and all of it does when nothing waits. The time grows with the message, so do not send large messages from the
        /// Unity main thread; call this from a thread-pool thread instead.
        /// </remarks>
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
